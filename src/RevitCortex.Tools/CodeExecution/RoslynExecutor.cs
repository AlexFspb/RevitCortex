using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using RevitCortex.Core.Results;

namespace RevitCortex.Tools.CodeExecution;

/// <summary>
/// Compiles and executes C# code snippets inside Autodesk Revit 2026 / .NET 8.
///
/// Roslyn isolation: Revit hosts add-ins in a shared AssemblyLoadContext, and sibling
/// add-ins may ship different System.Collections.Immutable / System.Reflection.Metadata
/// versions. The compilation step is therefore delegated to RoslynCompilerWorker loaded
/// into a dedicated RoslynLoadContext that resolves Roslyn and its dependencies from the
/// RevitCortex plugin folder.
/// </summary>
public static class RoslynExecutor
{
    internal const int PrefixLines = 9;

    private static MethodInfo? _compileMethod;
    private static readonly object _compileLock = new object();

    // Only the compiler creates these bytes. Keep them internal and tied to their checked mode.
    internal sealed class PreparedScript
    {
        internal byte[] AssemblyBytes { get; }
        internal string TransactionMode { get; }
        internal PreparedScript(byte[] bytes, string mode) { AssemblyBytes = bytes; TransactionMode = mode; }
    }

    internal static CortexResult<object>? TryPrepare(string code, string transactionMode, out PreparedScript? prepared)
    {
        prepared = null;
        var wrappedCode = WrapCode(code);

        byte[]? assemblyBytes;
        string[] compileErrors;
        try
        {
            var referencePaths = GatherReferencePaths();
            var compile = GetCompileMethod();
            var args = new object?[] { wrappedCode, referencePaths.ToArray(), PrefixLines, transactionMode, null };
            assemblyBytes = (byte[]?)compile.Invoke(null, args);
            compileErrors = (string[])args[4]! ?? Array.Empty<string>();
        }
        catch (TargetInvocationException ex) when (ex.InnerException != null)
        {
            return CortexResult<object>.Fail(
                CortexErrorCode.Unknown,
                $"Roslyn compilation failed: {ex.InnerException.Message}",
                suggestion: "This is an internal compiler/assembly-loading error, not a problem with your code.");
        }

        catch (Exception ex)
        {
            return CortexResult<object>.Fail(CortexErrorCode.Unknown,
                $"Roslyn compilation failed before script execution: {ex.Message}",
                suggestion: "Inspect compiler/assembly-loading diagnostics. No script was executed.");
        }

        if (assemblyBytes == null)
        {
            if (compileErrors.Any(e => e.StartsWith("CORTEX_TRANSACTION:", StringComparison.Ordinal)))
                return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, string.Join("\n", compileErrors),
                    suggestion: "Use transactionMode=preview without strictWarnings for a trial edit. No script was executed.",
                    context: new Dictionary<string, object> { ["scriptExecuted"] = false });
            if (compileErrors.Any(e => e.StartsWith("CORTEX_HOST_ACCESS:", StringComparison.Ordinal)))
                return CortexResult<object>.Fail(CortexErrorCode.PermissionDenied,
                    string.Join("\n", compileErrors),
                    suggestion: "Remove access to Cortex host controls. The script was not executed. Only documented family/failure helpers and result data types are available.",
                    context: new Dictionary<string, object> { ["scriptExecuted"] = false, ["reason"] = "HostControlAccess" });
            // Keep this literal independent of Roslyn types in the isolated ALC.
            if (compileErrors.Any(e => e.StartsWith("CORTEX_FAMILY_GUARD: ", StringComparison.Ordinal)))
                return new ScriptPreconditionException("FamilyEditCallRejected", "Document.EditFamily",
                string.Join("\n", compileErrors)).ToFailure(scriptExecuted: false);
            return CortexResult<object>.Fail(
                CortexErrorCode.InvalidInput,
                $"Compilation error:\n{string.Join("\n", compileErrors)}",
                suggestion: "Globals: document (Document), uiDocument (UIDocument), app (Application). Use explicit 'return'.");
        }

        prepared = new PreparedScript(assemblyBytes, transactionMode);
        return null;
    }

    // Retained public entry point for existing callers. MCP uses TryPrepare then ExecutePrepared
    // so compilation errors are returned before confirmation and persistence.
    public static CortexResult<object> Execute(
        string code, ScriptGlobals globals, string transactionMode = "auto",
        string? scriptPath = null, string? scriptLifetime = null, bool strictWarnings = false)
    {
        var modeError = ScriptTransactionMode.Validate(transactionMode, strictWarnings);
        if (modeError != null) return modeError;
        var startError = ScriptFamilyEditGuard.CheckStart(globals.document, transactionMode);
        if (startError != null) return startError;
        var compileError = TryPrepare(code, transactionMode, out var prepared);
        if (compileError != null) return compileError;
        return ExecutePrepared(prepared!, globals, scriptPath, scriptLifetime, strictWarnings);
    }

    internal static CortexResult<object> ExecutePrepared(
        PreparedScript script, ScriptGlobals globals,
        string? scriptPath = null, string? scriptLifetime = null, bool strictWarnings = false)
    {
        if (ScriptRecovery.Process.Blocked) return ScriptRecovery.Failure();
        var transactionMode = script.TransactionMode;
        var modeError = ScriptTransactionMode.Validate(transactionMode, strictWarnings);
        if (modeError != null) return modeError;
        try
        {
            var startError = ScriptFamilyEditGuard.CheckStart(globals.document, transactionMode);
            if (startError != null) return startError;
            var assembly = Assembly.Load(script.AssemblyBytes);
            var type = assembly.GetType("RevitCortex.DynamicScript.ScriptRunner")!;
            var method = type.GetMethod("Run", BindingFlags.Public | BindingFlags.Static)!;

            var runId = Guid.NewGuid().ToString("N");
            void Phase(string phase)
            {
                try { new RevitCortex.Core.Security.AuditLogger().LogScriptPhase(runId, transactionMode, phase); }
                catch { /* Logging must never interrupt rollback. */ }
            }
            string TryRollback(Func<TransactionStatus> status, Func<TransactionStatus> rollback, bool allowCommitted = false)
            {
                Phase("checking_rollback");
                var outcome = ScriptRecovery.Process.ConfirmRollback<TransactionStatus>(status, rollback,
                    TransactionStatus.Started, TransactionStatus.RolledBack, allowCommitted ? TransactionStatus.Committed : null);
                Phase(outcome);
                return outcome;
            }
            Phase("script_execution");
            JObject prepared;
            JObject Prepare() => SafeScriptResultProjector.Project(
                method.Invoke(null, new object[] { globals.document, globals.uiDocument, globals.app }),
                scriptPath, scriptLifetime,
                elementIdValue: value => value is ElementId id ? id.Value : null,
                diagnosticReserveBytes: transactionMode == "none" || transactionMode == "group" ? 0 : ScriptFailureReport.ReserveBytes);

            if (transactionMode == "none")
            {
                prepared = Prepare();
            }
            else if (transactionMode == "group")
            {
                using var txGroup = new TransactionGroup(globals.document, "RevitCortex: Script Group");
                if (txGroup.Start() != TransactionStatus.Started)
                    return CortexResult<object>.Fail(CortexErrorCode.TransactionFailed, "Could not start group. No script was executed.");
                try
                {
                    prepared = Prepare();
                    Phase("group_assimilation");
                    var groupStatus = txGroup.GetStatus();
                    if (groupStatus == TransactionStatus.Started) groupStatus = txGroup.Assimilate();
                    if (groupStatus != TransactionStatus.Committed)
                    {
                        if (groupStatus != TransactionStatus.RolledBack) return ScriptRecovery.Process.Block();
                        return CortexResult<object>.Fail(
                            CortexErrorCode.TransactionFailed,
                            "Revit rolled back the script transaction group.",
                            suggestion: "Inspect Revit failures and verify model state before retrying. Do not retry automatically.",
                            context: new Dictionary<string, object> { ["transactionState"] = groupStatus.ToString() });
                    }
                }
                catch (ScriptResultException ex)
                {
                    return ex.ToFailure(TryRollback(txGroup.GetStatus, txGroup.RollBack));
                }
                catch (Exception ex)
                {
                    var outcome = TryRollback(txGroup.GetStatus, txGroup.RollBack, allowCommitted: true);
                    if (outcome == "committed") return CommittedFailure(ex);
                    if (outcome != "rolled_back") return ScriptRecovery.Failure();
                    throw;
                }
            }
            else
            {
                using var tx = new Transaction(globals.document, "RevitCortex: Script");
                var start = tx.Start();
                if (start != TransactionStatus.Started)
                    return CortexResult<object>.Fail(CortexErrorCode.TransactionFailed, "Could not start transaction. No script was executed.");
                try
                {
                    var txFailures = ScriptFailureHandling.Configure(tx, rollbackOnWarnings: strictWarnings);
                    prepared = Prepare();
                    if (transactionMode == "preview")
                    {
                        if (TryRollback(tx.GetStatus, tx.RollBack) != "rolled_back") return ScriptRecovery.Failure();
                        txFailures.AppendWarnings(prepared);
                        prepared["warningCoverage"] = "observed_only";
                        prepared["preview"] = true;
                        prepared["transactionState"] = "rolled_back";
                        prepared["commitValidated"] = false;
                        return CortexResult<object>.Ok(prepared);
                    }
                    Phase("transaction_commit");
                    var status = tx.GetStatus();
                    if (status == TransactionStatus.Started) status = tx.Commit();
                    if (status != TransactionStatus.Committed && status != TransactionStatus.RolledBack)
                        return ScriptRecovery.Process.Block();
                    if (status != TransactionStatus.Committed) return txFailures.ToFailure(status);
                    txFailures.AppendWarnings(prepared);
                }
                catch (ScriptResultException ex)
                {
                    return ex.ToFailure(TryRollback(tx.GetStatus, tx.RollBack));
                }
                catch (Exception ex)
                {
                    var outcome = TryRollback(tx.GetStatus, tx.RollBack, allowCommitted: true);
                    if (outcome == "committed") return CommittedFailure(ex);
                    if (outcome != "rolled_back") return ScriptRecovery.Failure();
                    throw;
                }
            }

            return CortexResult<object>.Ok(prepared);
        }
        catch (ScriptResultException ex)
        {
            return ex.ToFailure("not_managed");
        }
        catch (TargetInvocationException ex) when (ex.InnerException is ScriptPreconditionException)
        {
            return ((ScriptPreconditionException)ex.InnerException!).ToFailure(scriptExecuted: true);
        }
        catch (TargetInvocationException ex) when (ex.InnerException != null)
        {
            return CortexResult<object>.Fail(
                CortexErrorCode.Unknown,
                $"Runtime error: {ex.InnerException}",
                suggestion: "Check variable names, null references, and Revit API usage. Full stack trace above.");
        }
        catch (Exception ex)
        {
            return CortexResult<object>.Fail(
                CortexErrorCode.Unknown,
                $"Execution error: {ex.Message}");
        }
    }

    private static MethodInfo GetCompileMethod()
    {
        if (_compileMethod != null)
            return _compileMethod;

        lock (_compileLock)
        {
            if (_compileMethod != null)
                return _compileMethod;

            var dir = Path.GetDirectoryName(typeof(RoslynExecutor).Assembly.Location);
            if (string.IsNullOrEmpty(dir))
                dir = AppContext.BaseDirectory;

            var alc = new RoslynLoadContext(dir!);
            var toolsAsm = alc.LoadFromAssemblyPath(Path.Combine(dir!, "RevitCortex.Tools.dll"));
            var workerType = toolsAsm.GetType("RevitCortex.Tools.CodeExecution.RoslynCompilerWorker", throwOnError: true)!;
            _compileMethod = workerType.GetMethod("Compile", BindingFlags.Public | BindingFlags.Static)
                ?? throw new InvalidOperationException("RoslynCompilerWorker.Compile not found");
            return _compileMethod;
        }
    }

    private sealed class RoslynLoadContext : AssemblyLoadContext
    {
        private readonly string _dir;

        public RoslynLoadContext(string dir) : base(name: "RevitCortexRoslyn", isCollectible: false)
        {
            _dir = dir;
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            var name = assemblyName.Name;
            if (string.IsNullOrEmpty(name))
                return null;

            bool isolate = name!.StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal)
                || name == "System.Collections.Immutable"
                || name == "System.Reflection.Metadata"
                || name == "RevitCortex.Tools";

            if (isolate)
            {
                var path = Path.Combine(_dir, name + ".dll");
                if (File.Exists(path))
                    return LoadFromAssemblyPath(path);
            }

            return null;
        }
    }

    internal static string WrapCode(string userCode)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Linq;");
        sb.AppendLine("using System.Collections.Generic;");
        sb.AppendLine("using Autodesk.Revit.DB;");
        sb.AppendLine("using Autodesk.Revit.UI;");
        sb.AppendLine("namespace RevitCortex.DynamicScript {");
        sb.AppendLine("public static class ScriptRunner {");
        sb.AppendLine("public static object? Run(Document document, UIDocument uiDocument, Autodesk.Revit.ApplicationServices.Application app) {");
        sb.AppendLine("// ---- user code ----");
        sb.AppendLine(userCode);
        sb.AppendLine("return null;");
        sb.AppendLine("} } }");
        return sb.ToString();
    }

    private static List<string> GatherReferencePaths()
    {
        var refs = new List<string>();
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            try
            {
                if (!asm.IsDynamic && !string.IsNullOrEmpty(asm.Location) && File.Exists(asm.Location))
                    refs.Add(asm.Location);
            }
            catch { }
        }
        return refs.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static CortexResult<object> CommittedFailure(Exception error) =>
        CortexResult<object>.Fail(CortexErrorCode.Unknown,
            $"Revit committed the changes but response processing failed: {error}",
            suggestion: "Changes remain in the model. Inspect them and do not replay this request.",
            context: new Dictionary<string, object> { ["transactionState"] = "committed", ["restartRequired"] = false });

}
