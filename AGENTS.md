# RevitCortex 2026 — AI Assistant / Developer Guide

Revit 2026 multi-instance policy (2026-10-09): the server starts once automatically at the first Idling event, including empty Revit. Manual Stop stays off until manual Start or restart. Automatic listener restart prefers its previous port, then tries the other profile ports if that port is occupied. Explicit REVITCORTEX_PORT stays fixed; MCP clients never switch ports automatically. Release selects 8080 → 8888 → 8880 → 8088; Dev selects 8081 → 8889 → 8083 → 8891. Every MCP entry has an explicit fixed port; never fall back to another connection. Inspect get_connection_status/list_revit_instances for cached identity, then get_project_info or say_hello to verify the intended document. Automatic execution defaults to ON at every Revit launch for scripts and ordinary operations. The ribbon toggle and General Settings control one process-local policy. When ON there are no approval windows or countdowns; when OFF manual per-request confirmation remains. Orange indicates C# execution; blue indicates other tool execution. UI-thread work can pause blinking. No approval flags are persisted. The first C# request with no active document prepares a private metric service project. Never substitute that project for a user-named model. Shared settings must not be edited concurrently; temp scripts are isolated by process.

This file is the fork-specific source of truth for AI-assisted development.

## Trial edits in send_code_to_revit

Use transactionMode=preview for trial changes to the active model. Omit strictWarnings.
Do not start a Transaction, TransactionGroup or SubTransaction in auto or preview.
Regenerate before measuring changed geometry. Return plain data. Preview verifies rollback,
not commit-time warnings, and temporary IDs cannot be reused. Avoid files, reloads and other
external effects. In group/none scope SubTransaction directly with using. After an unknown
transaction outcome stop, inspect the model and restart the affected Revit instance. Never
retry automatically.

## Fork scope

This repository targets **Autodesk Revit 2026 only**.

- Revit: 2026
- Plugin/Tools runtime: .NET 8
- Build configurations: `Debug R26`, `Release R26`
- Older plugin targets R23/R24/R25 and R27 are intentionally not maintained in this fork.
- The upstream experimental Premium/License & Account entitlement subsystem is intentionally removed.
- The upstream MIT software license remains unchanged in `LICENSE`.

Do not restore multi-version compatibility or Premium entitlement gating unless the user explicitly decides to do so.

## Architecture

```text
MCP client
  -> RevitCortex.Server
  -> TCP / JSON-RPC
  -> RevitCortex.Plugin
  -> CortexRouter
  -> ICortexTool
  -> Autodesk Revit API
```

`CortexSession` provides shared session state, document capabilities, locale, confirmation callbacks and result cache. Revit API work that arrives from the socket background thread is dispatched through Revit `ExternalEvent`.

The TCP server is process-scoped: document close must not stop or restart it. Synchronize the session from ActiveUIDocument, never from a background DocumentOpened argument. Closing only the active document invalidates its context; Idling reconciles completed/cancelled closure. Validate the captured context again before ExternalEvent execution; never replay stale commands against another document.

## Registered add-in commands

Use `addin_list` and the explicit instance/document/provider context contract for installed plugin operations. `addin_execute` admits one operation; use its requestId/operationId for polling and cooperative cancellation. Never repeat a lost request with a new UUID. Transactions belong to the provider; Cortex must not add an outer transaction. Preserve read-only/disabled-tool/host approval checks. Only a registered stable loader can reload modules, without caller-supplied DLL paths. Core registry is not a script API. See [contract and verification](docs/addin-commands.md).

## Build and test

After Plugin/Tools changes:

```powershell
dotnet build src/RevitCortex.Plugin/RevitCortex.Plugin.csproj -c "Debug R26"
dotnet build src/RevitCortex.Tools/RevitCortex.Tools.csproj -c "Debug R26"
```

Before release:

```powershell
dotnet build src/RevitCortex.Plugin/RevitCortex.Plugin.csproj -c "Release R26"
dotnet build src/RevitCortex.Tools/RevitCortex.Tools.csproj -c "Release R26"
dotnet build src/RevitCortex.Server/RevitCortex.Server.csproj -c Release
dotnet test src/RevitCortex.Tests/RevitCortex.Tests.csproj -c "Debug R26"
```

Never claim a build/test passed unless it was actually executed or verified by CI.

## Core implementation rules

### Prefer dedicated tools

Use the most targeted `ICortexTool` for normal Revit work. `send_code_to_revit` is the last resort, not the default shortcut.

Typical choices:

- exact/simple element search → `export_elements_data`
- complex element filter → `ai_element_filter`
- current view → `get_current_view_elements`
- spatial query → `get_elements_in_spatial_volume`
- one/few parameters → `set_element_parameters`
- same value on many elements → `bulk_modify_parameter_values`
- different values per element → `sync_csv_parameters`
- copy selected properties → `match_element_properties`
- quick clash check → `clash_detection`
- visual clash workflow → `workflow_clash_review`

Never guess custom parameter names. Inspect a representative element first.

### Destructive operations

Use preview-first behavior where available:

1. `dryRun: true`
2. inspect counts/results
3. `dryRun: false`
4. Revit confirmation before the transaction when the tool requires it

New destructive tools must use `CortexSession.RequestConfirmation(...)` and the standard transaction failure handling conventions.

### Result contract

Return `CortexResult<object>` / `CortexResult<T>` with structured errors. Do not allow raw exceptions to escape normal tool execution.

Common error codes:

- `ElementNotFound`
- `PermissionDenied`
- `TransactionFailed`
- `InvalidInput`
- `Timeout`
- `Cancelled`
- `Unknown`

## `send_code_to_revit`

Custom C# execution for this fork is Revit 2026 / .NET 8 / Roslyn only.

Required gates remain:

1. `EnableCodeExecution` must be enabled.
2. Code must pass the sandbox.
3. Router permissions, disabled-tool settings and user-selected read-only mode still apply.
4. Critical confirmation is requested before execution.
5. Invocation is audited.

There is no Premium activation/expiry/license gate in this fork.

Available script globals:

- `document`
- `uiDocument`
- `app`

Use `ElementId.Value` for Revit 2026 API code.

`Document.EditFamily` is supported in a valid ExternalEvent API context; it is not inherently a modal UI command. Cortex rejects script entry with an open transaction and instruments direct EditFamily calls with runtime precondition checks. Unsupported delegate/conditional call forms fail before execution. ScriptPreconditionFailed reports whether script execution began; earlier effects are not claimed rolled back. Custom family-edit scripts must use `transactionMode: "none"`, not `auto`/`group`. Check the source document and family preconditions; manage family transactions and cleanup. Use the shipped FamilyLoadPolicy with both choices explicit, and Configure(tx, rollbackOnWarnings: true) for strict tasks. In none/group return capture diagnostics yourself; check the Close(false) boolean result. SaveAs uses a literal path in an existing folder; filesystem/backup checks stay outside the sandbox. Never invoke interactive editor/dialog flows. `none` does not provide a cross-document/file rollback. A timeout does not abort running API code. See [family editing](docs/family-editing.md). Compiler checks run once before confirmation and script persistence. In auto, use strictWarnings=true for tasks requiring rollback on warnings (default false). This flag is rejected in none/group; configure each owned transaction with rollbackOnWarnings: true instead.

## Script result and failure contract

Only auto/none/group transaction modes are supported; reject manual/readonly rather than silently opening an auto transaction. none is not read-only enforcement. Confirmation UI failures must return ConfirmationFailed with local full-exception diagnostics, never a fabricated user refusal. Preserve lifecycle cleanup even when ShowDialog fails. For manual confirmation bind its owner to UIApplication.MainWindowHandle. Expire pending confirmation on the UI Dispatcher and forbid approval after expiration. Never release a timed-out ExternalEvent slot before it drains; each caller must retain its own completion/result. See [confirmation crash fix](docs/confirmation-crash-fix.md). Update CortexBuild.Id for each new distributed build.


Return plain data, never raw Revit API objects or arbitrary POCOs. Anonymous objects, string-keyed dictionaries, arrays and bounded lazy LINQ are supported. See [safe script results](docs/safe-script-results.md). ResultSerializationFailed reports the rejected path and actual rollback state; never blindly retry.

For every mutation script, configure transaction-level IFailuresPreprocessor and SetClearAfterRollback(true) before changes. Auto mode installs ScriptFailureHandling.Configure automatically; script-owned transactions in group/none must call it after Start. Errors roll back the affected transaction; warnings are captured and removed from the Revit failure dialog, then returned to the agent; never force-accept unresolved errors or delete model elements as recovery. Capture descriptions, severity and numeric element IDs, check commit status, use a bounded dry-run before bulk replacement and retain the diagnostic report. Cancelled alone is ambiguous: verify model/context before continuing. This does not intercept native crashes or every modal window and does not bypass Cortex confirmation/security controls or enable persistent auto-approval.


## Automatic execution and activity indication

The ribbon **Автовыполнение** toggle and **Settings → General → Автоматическое выполнение** share one process-local policy. It defaults to ON at each Revit launch, as explicitly requested by the user on 2026-10-21. Switching documents does not reset it. Nothing is persisted to settings.json and other Revit processes are unaffected.

When ON, scripts and ordinary operations pass the host approval step immediately, without windows, countdowns or focus changes. When OFF, ordinary modifying operations use Allow once and critical C# uses Yes/No; X/Escape cancels. Read-only tools retain their existing confirmation requirements (normally none).

Cortex Switch is gray when stopped and green when idle. Every incoming TCP JSON-RPC request now triggers activity, including get_connection_status, say_hello, cached replies and rejected requests. C# requests use orange; other requests use blue. Brightness alternates every 300 ms when the UI Dispatcher is available. Short requests retain a 1.2-second recent-activity pulse, starting when the UI processes the notification. Executing tools retain priority until the handler finishes, even after a caller timeout, followed by a recent-activity pulse. The tooltip distinguishes execution from recent traffic. Socket notifications are coalesced and never wait for UI rendering. Long synchronous Revit work may still pause blinking and repaint; immediate visibility, especially on the Quick Access Toolbar, requires live verification. This is not a progress or responsiveness guarantee. No nested message pump, execution delay, screen access or window activation is used.

Sandbox checks, EnableCodeExecution, disabled tools, read-only mode, context checks, expiration and audit remain mandatory. Scripts cannot change host controls. Do not reintroduce per-dialog automatic approval or chat approval for already authorized work.

## UI rules

- `SettingsWindow` must retain navigation to General and Tools pages.
- Do not re-add a License & Account page unless the fork deliberately adopts a new entitlement model.
- `GeneralSettingsPage.xaml` control names must remain aligned with its code-behind.
- `ToolsSettingsPage.xaml` must retain `CodeExecToggle` because the code-behind uses it.
- Revit 2026 wording should be used in fork-specific visible descriptions.
- Normal destructive confirmations use `ConfirmationHelper` / `OperationConfirmationWindow`.
- Critical custom-C# confirmation uses the dedicated WPF window.
- `Diagnostic Report` is local-only; it must not silently email or upload data.

## Deployment

Machine scope:

```powershell
.\deploy.ps1
```

Side-by-side dev profile:

```powershell
.\deploy-dev.ps1
```

User scope:

```powershell
.\deploy-userscope.ps1
```

Diagnostics:

```powershell
.\check-install.ps1
```

All of these target Revit 2026 only.

## Releases and updates

`build-release.ps1` builds only `Release R26` and produces an R26-labelled ZIP.

`release.ps1` is fork-safe and must not publish into `LuDattilo` release repositories.

Automatic upstream updates are disabled in `UpdateChecker` until this fork has its own release channel. Do not re-enable the upstream manifest because it can replace fork-specific binaries with an upstream package.

## Security

Maintain these controls:

- sandbox validation for arbitrary C#;
- audit logging;
- read-only enforcement;
- disabled-tool enforcement;
- structured router errors;
- transaction rollback/failure checks;
- localhost bridge behavior;
- explicit confirmation semantics for destructive/critical operations.

Default-on process-local automatic execution without confirmation windows is an intentional product decision. Users can disable it on the ribbon or in General Settings. Sandbox validation, read-only enforcement, disabled-tool restrictions and auditing remain mandatory. Do not add a separate chat-approval step for send_code_to_revit within the user-authorized task.

## Documentation source of truth

Fork behavior should be consistent across:

- `README.md`
- `AGENTS.md`
- `CLAUDE.md`
- `distribution/README.txt`
- `distribution/LEGGIMI.md`
- `ai-skills/revitcortex/`

Large upstream historical/specification documents may still describe the original multi-version project. When they conflict with this file on target version/build/deploy/access policy, the **Revit 2026 fork rules in this file win**.
