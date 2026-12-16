# Revit 2026 adapter discovery

Run `get_connection_status` on the intended fixed port and verify the project with `get_project_info`. Call `addin_discover` for the process inventory. Check the PID and port against the initial response. A process restart requires fresh discovery.

The tool reads user and machine Revit 2026 manifests and Autodesk application bundles. It reports manifest entry points, add-in IDs, file paths and versions. A Command entry declares a command. An Application entry can create additional ribbon commands at runtime. XML alone cannot enumerate them or prove they can run. A loaded assembly can belong to a failed startup. Review the Revit journal for application startup errors. Inventory paths may contain private data.

## Adding an adapter

Build a separate Revit 2026 .NET 8 IExternalApplication against the host RevitCortex.Core contract. Register an IAddinCommandProvider with the shared registry during startup and dispose its registration during shutdown. Use the provider ID `adapter.<lowercase vendor AddInId GUID>` to associate the provider with a manifest. Deploy the adapter into the same load context as Cortex. Keep the vendor binaries in their original location. Use one shared Core assembly. Rebuild only the adapter when adding another supported vendor operation.

The Geberit example builds with `dotnet build adapters/Geberit -c Release`. With Revit closed, place GeberitAdapter.dll beside the Cortex DLLs and place its .addin file under the user Revit 2026 Addins directory. Set Assembly in the copied manifest to the absolute adapter DLL path. Restart and confirm registration in each process. Remove the adapter manifest to disable it on the next launch.

Follow [the operation contract](addin-commands.md) for admission, request UUID, expected context, status, cancellation and auditing. Use the operation schema from `addin_list`. The two preview operations take an empty object. `geberit.status` checks the standard Windows bundle path and the current managed assemblies. `geberit.families` enumerates loaded project families whose names contain Geberit. It cannot establish the provenance of a renamed family. Both run inside the Cortex ExternalEvent. Neither opens a transaction.

## Geberit assessment

The inspected 2.15.11000 Revit 2026 entry assembly references System.Runtime 10 and RevitAPI 26.5. Check the exact host runtime before deployment. An older .NET 8 host may load the entry assembly and fail at startup.

The [manufacturer's feature and licensing page](https://www.geberit.de/sanitaer-rohrleitungssysteme/planung-installation/bim/) documents free catalog and assistant modules. The installation systems and Pluvia modules require licenses. Confirm country and entitlement with Geberit. The catalog UI allows product selection and family downloads. The installation systems workflow covers wall definition, fixture assignment, calculation, drawings, material and cut lists and export to ProPlanner. Confirm the receiving product's licensing separately.

Public command class names alone do not document a supported automation interface. No supported unattended vendor API for these steps or direct extraction of calculated 3D geometry has been verified. Use the vendor workflow for these functions pending SDK documentation and authorization. Keep product login, licensing and validation in the vendor application.

## Live verification

Use a disposable project and two processes. Check process-specific module presence, registration, preview results, cancellation and stale document rejection. Verify a known MEP provider still executes. Compare inventory with known placements, including fixtures with no physical connector. Confirm actual mounting references, wall clearance and service routes independently before a licensed calculation. Insertion points alone do not establish mounting heights.
