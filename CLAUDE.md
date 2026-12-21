# RevitCortex 2026 — Claude / MCP Guide

Revit 2026 multi-instance policy (2026-10-09): the server starts once automatically at the first Idling event, including empty Revit. Manual Stop stays off until manual Start or restart. Automatic listener restart prefers its previous port, then tries the other profile ports if that port is occupied. Explicit REVITCORTEX_PORT stays fixed; MCP clients never switch ports automatically. Release selects 8080 → 8888 → 8880 → 8088; Dev selects 8081 → 8889 → 8083 → 8891. Every MCP entry has an explicit fixed port; never fall back to another connection. Inspect get_connection_status/list_revit_instances for cached identity, then get_project_info or say_hello to verify the intended document. Automatic execution defaults to ON at every Revit launch for scripts and ordinary operations. The ribbon toggle and General Settings control one process-local policy. When ON there are no approval windows or countdowns; when OFF manual per-request confirmation remains. Orange indicates C# execution; blue indicates other tool execution. UI-thread work can pause blinking. No approval flags are persisted. The first C# request with no active document prepares a private metric service project. Never substitute that project for a user-named model. Shared settings must not be edited concurrently; temp scripts are isolated by process.

`AGENTS.md` is the canonical fork-specific development guide. This file summarizes the rules most relevant to Claude-style MCP operation and code work.

## Trial edits in send_code_to_revit

Use transactionMode=preview for trial changes to the active model. Omit strictWarnings.
Do not start a Transaction, TransactionGroup or SubTransaction in auto or preview.
Regenerate before measuring changed geometry. Return plain data. Preview verifies rollback,
not commit-time warnings, and temporary IDs cannot be reused. Avoid files, reloads and other
external effects. In group/none scope SubTransaction directly with using. After an unknown
transaction outcome stop, inspect the model and restart the affected Revit instance. Never
retry automatically.

## Target

This fork supports **Autodesk Revit 2026 only** and targets **.NET 8**.

Do not use or recommend legacy R23/R24/R25/R27 build matrices for this fork.

The upstream experimental **Premium / License & Account** entitlement subsystem is not part of this fork. The upstream MIT software license remains unchanged in `LICENSE`.

## Runtime flow

```text
Claude / MCP client
  -> RevitCortex.Server
  -> local TCP / JSON-RPC bridge
  -> RevitCortex.Plugin in Revit 2026
  -> CortexRouter
  -> ICortexTool
  -> Revit API
```

The server starts automatically at the first Idling event. Cortex Switch stops or restarts it; a manual stop stays off until a manual start or Revit restart.

## Session behavior

- Prefer dedicated tools.
- Reuse information already present in the conversation instead of re-querying Revit.
- Keep large model-data responses scoped with filters/limits/compact modes.
- For custom parameters, inspect a sample element first; never guess the exact parameter name.
- Use a new conversation/session when old large tool outputs make the context noisy.

Cortex stays enabled across document/family closure. The active UI document is the MCP target; background families must not replace it. No active document produces a model-command error while TCP remains available. Queued commands are cancelled when their captured context changes; manual Cortex stop is respected.

## Tool selection

Use the narrowest dedicated tool available.

Examples:

- simple element search → `export_elements_data`
- complex logical filtering → `ai_element_filter`
- current view → `get_current_view_elements`
- spatial query → `get_elements_in_spatial_volume`
- single/few parameter writes → `set_element_parameters`
- same parameter/value on many elements → `bulk_modify_parameter_values`
- per-element differing values → `sync_csv_parameters`
- copy properties → `match_element_properties`
- quick clashes → `clash_detection`
- visual clash review → `workflow_clash_review`

Default-on automatic execution is intentional. No approval windows or countdowns appear while it is enabled. Only the user-facing host controls change this process-local policy. Other execution safeguards remain mandatory.

## Destructive writes

Use preview-first behavior when supported:

1. call with `dryRun: true`;
2. inspect the proposed impact;
3. execute with `dryRun: false`;
4. respect Revit confirmation and transaction results.

Do not describe a rolled-back Revit transaction as successful.

## `send_code_to_revit`

Treat this tool as **last resort**. Use it when a dedicated tool does not cover the requested operation adequately.

For this fork:

- Revit 2026 / .NET 8 only;
- Roslyn execution path only;
- `EnableCodeExecution` must be enabled;
- sandbox validation remains mandatory;
- user-selected read-only mode and disabled-tool restrictions remain active;
- there is no Premium activation/license gate;
- each execution is audited;
- critical confirmation happens in Revit before execution.

Globals available to the script:

- `document`
- `uiDocument`
- `app`

For Revit 2026, use `ElementId.Value`.

`Document.EditFamily` is supported in a valid ExternalEvent API context; it is not inherently a modal UI command. Cortex rejects script entry with an open transaction and instruments direct EditFamily calls with runtime precondition checks. Unsupported delegate/conditional call forms fail before execution. ScriptPreconditionFailed reports whether script execution began; earlier effects are not claimed rolled back. Custom family-edit scripts must use `transactionMode: "none"`, not `auto`/`group`. Check the source document and family preconditions; manage family transactions and cleanup. Use the shipped FamilyLoadPolicy with both choices explicit, and Configure(tx, rollbackOnWarnings: true) for strict tasks. In none/group return capture diagnostics yourself; check the Close(false) boolean result. SaveAs uses a literal path in an existing folder; filesystem/backup checks stay outside the sandbox. Never invoke interactive editor/dialog flows. `none` does not provide a cross-document/file rollback. A timeout does not abort running API code. See [family editing](docs/family-editing.md). Compiler checks run once before confirmation and script persistence. In auto, use strictWarnings=true for tasks requiring rollback on warnings (default false). This flag is rejected in none/group; configure each owned transaction with rollbackOnWarnings: true instead.

## Automatic execution and activity indication

The ribbon **Автовыполнение** toggle and **Settings → General → Автоматическое выполнение** share one process-local policy. It defaults to ON at each Revit launch, as explicitly requested by the user on 2026-10-21. Switching documents does not reset it. Nothing is persisted to settings.json and other Revit processes are unaffected.

When ON, scripts and ordinary operations pass the host approval step immediately, without windows, countdowns or focus changes. When OFF, ordinary modifying operations use Allow once and critical C# uses Yes/No; X/Escape cancels. Read-only tools retain their existing confirmation requirements (normally none).

Cortex Switch is gray when stopped and green when idle. Every incoming TCP JSON-RPC request now triggers activity, including get_connection_status, say_hello, cached replies and rejected requests. C# requests use orange; other requests use blue. Brightness alternates every 300 ms when the UI Dispatcher is available. Short requests retain a 1.2-second recent-activity pulse, starting when the UI processes the notification. Executing tools retain priority until the handler finishes, even after a caller timeout, followed by a recent-activity pulse. The tooltip distinguishes execution from recent traffic. Socket notifications are coalesced and never wait for UI rendering. Long synchronous Revit work may still pause blinking and repaint; immediate visibility, especially on the Quick Access Toolbar, requires live verification. This is not a progress or responsiveness guarantee. No nested message pump, execution delay, screen access or window activation is used.

Sandbox checks, EnableCodeExecution, disabled tools, read-only mode, context checks, expiration and audit remain mandatory. Scripts cannot change host controls. Do not reintroduce per-dialog automatic approval or chat approval for already authorized work.

## Diagnostic reports

The ribbon **Diagnostic Report** action creates a local ZIP and opens it in Explorer. It does not automatically email the upstream author or upload the report.

## Registered add-in commands

Use `addin_list` and the explicit instance/document/provider context contract for installed plugin operations. `addin_execute` admits one operation; use its requestId/operationId for polling and cooperative cancellation. Never repeat a lost request with a new UUID. Transactions belong to the provider; Cortex must not add an outer transaction. Preserve read-only/disabled-tool/host approval checks. Only a registered stable loader can reload modules, without caller-supplied DLL paths. Core registry is not a script API. See [contract and verification](docs/addin-commands.md).

## Build commands

```powershell
dotnet build src/RevitCortex.Plugin/RevitCortex.Plugin.csproj -c "Debug R26"
dotnet build src/RevitCortex.Tools/RevitCortex.Tools.csproj -c "Debug R26"
dotnet build src/RevitCortex.Server/RevitCortex.Server.csproj -c Release
dotnet test src/RevitCortex.Tests/RevitCortex.Tests.csproj -c "Debug R26"
```

Before release, also validate Plugin and Tools with `Release R26`.

## Deploy

```powershell
.\deploy.ps1
```

Side-by-side development install:

```powershell
.\deploy-dev.ps1
```

User-scope install:

```powershell
.\deploy-userscope.ps1
```

All deploy paths in this fork are for **Revit 2026**.

## Release policy

`build-release.ps1` creates an R26 package.

`release.ps1` must remain fork-safe and must not publish into `LuDattilo/revitcortex-releases`.

Automatic upstream update checks are disabled until this fork has its own release channel. Do not point the customized fork back at the upstream manifest.

## AI skill references

Use `ai-skills/revitcortex/SKILL.md` as the router for focused references. Fork-specific references for build targeting and script escalation have been updated for Revit 2026.

## Source precedence

Some large documents under `docs/` and `WORKFLOWS.md` originated upstream and may contain historical multi-version examples. If a legacy version/build/access statement conflicts with the current fork behavior, use this precedence:

1. current source code / project files;
2. `AGENTS.md`;
3. this file;
4. `README.md` and current fork-specific AI references;
5. upstream historical documentation.

## Script result and failure contract

Only auto/none/group transaction modes are supported; reject manual/readonly rather than silently opening an auto transaction. none is not read-only enforcement. Confirmation UI failures must return ConfirmationFailed with local full-exception diagnostics, never a fabricated user refusal. Preserve lifecycle cleanup even when ShowDialog fails. Confirmation timers require a rendered visible window; bind its owner to UIApplication.MainWindowHandle. Expire pending confirmation on the UI Dispatcher and forbid approval after expiration. Never release a timed-out ExternalEvent slot before it drains; each caller must retain its own completion/result. See [confirmation crash fix](docs/confirmation-crash-fix.md). Update CortexBuild.Id for each new distributed build.


Return plain data, never raw Revit API objects or arbitrary POCOs. Anonymous objects, string-keyed dictionaries, arrays and bounded lazy LINQ are supported. See [safe script results](docs/safe-script-results.md). ResultSerializationFailed reports the rejected path and actual rollback state; never blindly retry.

For every mutation script, configure transaction-level IFailuresPreprocessor and SetClearAfterRollback(true) before changes. Auto mode installs ScriptFailureHandling.Configure automatically; script-owned transactions in group/none must call it after Start. Errors roll back the affected transaction; warnings are captured and removed from the Revit failure dialog, then returned to the agent; never force-accept unresolved errors or delete model elements as recovery. Capture descriptions, severity and numeric element IDs, check commit status, use a bounded dry-run before bulk replacement and retain the diagnostic report. Cancelled alone is ambiguous: verify model/context before continuing. This does not intercept native crashes or every modal window and does not bypass Cortex confirmation/security controls or enable persistent auto-approval.
