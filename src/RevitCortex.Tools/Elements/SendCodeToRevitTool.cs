using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using RevitCortex.Core.Hosting;
using RevitCortex.Core.Results;
using RevitCortex.Core.Security;
using RevitCortex.Core.Session;
using RevitCortex.Core.Tools;
using RevitCortex.Tools.CodeExecution;
using System;
using System.IO;
using System.Text.RegularExpressions;

namespace RevitCortex.Tools.Elements;

/// <summary>
/// Executes custom C# code snippets in the Revit 2026 context.
/// This fork targets Revit 2026 / .NET 8 and uses the Roslyn executor.
/// HARD-GATED by CortexSettings.EnableCodeExecution — default false.
/// CortexRouter records every invocation in audit.jsonl with code snippet + SHA-256.
/// After successful compilation and confirmation, scripts are persisted to ~/.revitcortex/scripts/
/// and cleaned up at Revit shutdown
/// unless marked as reusable.
/// </summary>
[ToolSafety(false, true)]
public class SendCodeToRevitTool : ICortexTool
{
    public static string ScriptsFolder => CortexEnvironment.Current.ProcessScriptsFolder;

    public string Name => "send_code_to_revit";
    public string Category => "Code";
    public bool RequiresDocument => true;
    public bool IsDynamic => false;
    public string Description => "LAST RESORT ONLY — execute custom C# code in the Revit context. Prefer dedicated tools always; use ONLY when no dedicated tool covers the operation within the user-authorized task. No separate chat approval is required; the configured Revit confirmation still applies. Document.EditFamily is supported in a valid ExternalEvent API context; it is not inherently a modal UI command. For custom family-edit scripts use transactionMode=none, not auto/group/preview. For trial model edits use transactionMode=preview without strictWarnings or nested transactions. Call document.Regenerate() before inspecting geometry. Only the active document transaction rolls back. Avoid external effects. Never retry after unconfirmed rollback. Cortex rejects script entry while the active document has an open transaction. Direct Document.EditFamily calls are semantically checked during a single compilation before confirmation and persistence and routed through runtime document/family checks; auto/group, method-group capture and conditional EditFamily access are rejected. In an empty Revit, the MCP server first prepares a private empty metric service project. Preparation may create an RVT even if later compilation fails; the script itself has not run. Never use a service project instead of a user-named working model. Automatic execution defaults to ON at startup, without approval windows or countdowns. The user controls it on the ribbon or in General Settings for this Revit process only; OFF requires manual confirmation. Scripts cannot change Cortex host controls.  Scripts are persisted only after successful compilation and confirmation. Rejected scripts are not saved, even with reusable=true, and have no scriptPath. ScriptPreconditionFailed distinguishes scriptExecuted=false from earlier effects that may remain when a runtime call is blocked. This does not inspect calls hidden in precompiled libraries or replace native Revit validation. Before EditFamily check source IsValidObject, IsModifiable=false, IsReadOnly=false, family ownership, IsEditable=true and IsInPlace=false; never call during dynamic update. Use separate family-document transactions with failure handling configured before changes, check transaction status, and close the family document in finally after resolving its transactions. For the family workflow finish all transactions and groups (a Cortex workflow rule; LoadFamily itself requires the target not to be modifiable). Use familyDocument.LoadFamily(target, new RevitCortex.Tools.CodeExecution.FamilyLoadPolicy(overwriteParameterValues: chosenValue, useProjectSharedFamilies: chosenValue)); choose both booleans from the task. This IFamilyLoadOptions implementation continues reload conflicts with those choices and never opens UI. For auto mode use strictWarnings=true when the task requires rollback on warnings; its default false preserves warning-compatible behavior. strictWarnings=true is rejected in none/group: instead use ScriptFailureHandling.Configure(tx, rollbackOnWarnings: true) for each owned transaction; Configure(tx) retains warning-compatible behavior. In none/group include capture.Failures, capture.OmittedFailures and capture.DiagnosticReportPath in the returned plain data yourself; Cortex does not append them. SaveAs needs a literal path in an existing folder and OverwriteExistingFile=false unless overwrite was authorized; file/backup checks happen outside the sandbox. Check the bool returned by Close(false); false means cleanup failed. Never open UI dialogs or force-accept unresolved failures. Return only materialized plain data. none cannot roll back earlier commits, saved files or reloads; a timeout does not abort running Revit code. Verify state before any retry. For every script-owned mutation transaction in group/none, call RevitCortex.Tools.CodeExecution.ScriptFailureHandling.Configure(tx) after Start and before changes. Auto mode configures it automatically. By default errors roll back and warnings are captured/removed. Auto appends warning diagnostics; none/group scripts must return capture.Failures, OmittedFailures and DiagnosticReportPath themselves; inspect descriptions, severity and element IDs, verify commit status and retain the diagnostic report. Use a bounded dry-run before bulk replacement. Never force-accept errors or delete affected elements as recovery. Return plain data (scalars, anonymous objects, string-keyed dictionaries, arrays or LINQ), ElementId is converted to its 64-bit Value; other raw Revit objects are rejected. ResultSerializationFailed reports the result path and rollback state; do not blindly retry. Globals: document (Document), uiDocument (UIDocument), app (Application). REQUIRES EnableCodeExecution=true in ~/.revitcortex/settings.json.";

    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var settings = CortexSettings.Load();
        if (!settings.EnableCodeExecution)
        {
            return CortexResult<object>.Fail(
                CortexErrorCode.PermissionDenied,
                "send_code_to_revit is disabled in this installation. STOP: do NOT retry this tool. Ask the user to enable code execution via Settings > Tools (or \"EnableCodeExecution\": true in ~/.revitcortex/settings.json), or solve the task with dedicated tools instead.",
                suggestion: "Do not retry send_code_to_revit. Either ask the user to enable it in Settings, or use native tools (ai_element_filter, export_elements_data, bulk_modify_parameter_values, etc.) for the same task.");
        }

        var doc = session.Store.Get<object>("activeDocument") as Document;
        if (doc == null)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "No active document in session");

        var code = input["code"]?.Value<string>();
        var transactionMode = input["transactionMode"]?.Value<string>() ?? "auto";
        var strictWarnings = input["strictWarnings"]?.Value<bool>() ?? false;
        var modeError = ScriptTransactionMode.Validate(transactionMode, strictWarnings);
        if (modeError != null) return modeError;
        var reusable = input["reusable"]?.Value<bool>() ?? false;
        var scriptName = SanitizeName(input["scriptName"]?.Value<string>() ?? "script");

        if (string.IsNullOrEmpty(code))
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "code is required");

        var sandboxResult = CodeSandbox.Validate(code!);
        if (sandboxResult != null)
            return sandboxResult;

        var startError = ScriptFamilyEditGuard.CheckStart(doc, transactionMode);
        if (startError != null) return startError;

        var compileError = RoslynExecutor.TryPrepare(code!, transactionMode, out var prepared);
        if (compileError != null) return compileError;

        if (!session.RequestConfirmation("execute C# script", 1, critical: true))
            return CortexResult<object>.Fail(CortexErrorCode.Cancelled, "Script execution cancelled by user");

        // A modal confirmation can pump events; recheck before persistence/execution. The checked assembly is reused.
        startError = ScriptFamilyEditGuard.CheckStart(doc, transactionMode);
        if (startError != null) return startError;

        var scriptPath = PersistScript(code!, scriptName, reusable);

        var uiApp = session.Store.Get<object>("uiApplication") as Autodesk.Revit.UI.UIApplication;
        var uiDoc = uiApp?.ActiveUIDocument;

        if (uiDoc == null)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput,
                "UIApplication not available in session");

        var globals = new ScriptGlobals
        {
            document = doc,
            uiDocument = uiDoc,
            app = uiApp!.Application
        };

        return RoslynExecutor.ExecutePrepared(prepared!, globals, scriptPath,
            reusable ? "REUSABLE" : "TEMP (deleted at Revit close)", strictWarnings);
    }

    private static string PersistScript(string code, string scriptName, bool reusable)
    {
        try
        {
            var folder = reusable ? Path.Combine(CortexEnvironment.Current.ScriptsFolder, "reusable") : ScriptsFolder;
            Directory.CreateDirectory(folder);
            var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            var fileName = $"{stamp}_{scriptName}_{Guid.NewGuid():N}.cs";
            var filePath = Path.Combine(folder, fileName);

            var lifetime = reusable ? "REUSABLE" : "TEMP";
            var header =
                $"// {lifetime}\n" +
                $"// Generated: {DateTime.Now:yyyy-MM-dd HH:mm:ss}\n" +
                $"// Name: {scriptName}\n" +
                "// =============================================\n";

            File.WriteAllText(filePath, header + code);
            return filePath;
        }
        catch
        {
            return "(could not save script)";
        }
    }

    public static void CleanupTempScripts() => TemporaryScriptCleanup.Clean(ScriptsFolder);

    private static string SanitizeName(string name)
    {
        var safe = Regex.Replace(name, @"[^\w\-]", "-").Trim('-');
        return safe.Length == 0 ? "script" : safe.Substring(0, Math.Min(safe.Length, 40));
    }
}
