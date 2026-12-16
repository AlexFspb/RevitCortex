using System;
using System.Linq;
using System.IO;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Threading;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RevitCortex.Core.Addins;

namespace RevitCortex.GeberitAdapter;

// Optional read-only adapter, registered by Revit at startup.
public sealed class App : IExternalApplication
{
    private IDisposable? _registration;
    public Result OnStartup(UIControlledApplication app)
    {
        try
        {
            _registration = AddinRegistry.Shared.Register(new Provider());
            return Result.Succeeded;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceError("Geberit adapter registration failed: {0}", ex);
            return Result.Failed;
        }
    }
    public Result OnShutdown(UIControlledApplication app) { _registration?.Dispose(); return Result.Succeeded; }
}

public sealed class Provider : IAddinCommandProvider
{
    private int _busy;
    private readonly string _loadedHash = HashLoadedImage();
    private static string HashLoadedImage()
    {
        var image = File.ReadAllBytes(typeof(Provider).Assembly.Location);
        using var stream = new MemoryStream(image);
        using var pe = new PEReader(stream);
        var metadata = pe.GetMetadataReader();
        if (metadata.GetGuid(metadata.GetModuleDefinition().Mvid) != typeof(Provider).Module.ModuleVersionId)
            throw new InvalidOperationException("File was replaced after module load; cannot report its hash as the loaded image.");
        return Convert.ToHexString(SHA256.HashData(image)).ToLowerInvariant();
    }
    private const string Empty = "{\"type\":\"object\",\"additionalProperties\":false}";

    private static readonly string[] Modules = { "Main", "Base", "Module.Catalog", "Module.GisDuofix", "Module.Assistant", "Module.Pluvia", "Native" };

    public AddinProviderInfo Describe() => new()
    {
        PluginId = "adapter.5478cb94-9c85-4382-95c0-c423ca7e6b0c",
        Name = "Geberit Revit inventory",
        LoadedVersion = typeof(Provider).Assembly.GetName().Version!.ToString(),
        ModuleId = typeof(Provider).Module.ModuleVersionId.ToString("D"),
        LoadedModuleSha256 = _loadedHash,
        Operations = new[]
        {
            new AddinCommandInfo { Name = "geberit.status", RequiresDocument = false, ArgumentsSchema = Empty,
                ResultSchema = """{"type":"array","items":{"type":"object","additionalProperties":false,"required":["module","installed","loaded","version"],"properties":{"module":{"type":"string"},"installed":{"type":"boolean"},"loaded":{"type":"boolean"},"version":{"type":"string"}}}}""" },
            new AddinCommandInfo { Name = "geberit.families", SupportsCancellation = true, ArgumentsSchema = Empty,
                ResultSchema = """{"type":"array","items":{"type":"object","additionalProperties":false,"required":["familyId","familyName"],"properties":{"familyId":{"type":"integer"},"familyName":{"type":"string"}}}}""" }
        }
    };
    public bool TryEnter(out IDisposable? lease)
    {
        lease = Interlocked.CompareExchange(ref _busy, 1, 0) == 0 ? new Release(() => Volatile.Write(ref _busy, 0)) : null;
        return lease != null;
    }
    private sealed class Release(Action action) : IDisposable { public void Dispose() => action(); }

    public AddinCommandResult Execute(AddinExecutionContext context)
    {
        if (context.Mode != "preview") throw new InvalidOperationException("Only preview is supported.");
        var result = new JArray();
        if (context.OperationName == "geberit.status")
        {
            var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "Autodesk", "ApplicationPlugins", "Geberit.BIM.Plugin.bundle", "Revit2026");
            var assemblies = AppDomain.CurrentDomain.GetAssemblies().Where(a => !a.IsDynamic).ToArray();
            foreach (var module in Modules)
            {
                var path = Path.Combine(directory, "Geberit.Revit.PlugIn." + module + ".dll");
                var installed = File.Exists(path);
                result.Add(new JObject { ["module"] = module, ["installed"] = installed,
                    ["loaded"] = assemblies.Any(a => string.Equals(a.Location, path, StringComparison.OrdinalIgnoreCase)),
                    ["version"] = installed ? System.Diagnostics.FileVersionInfo.GetVersionInfo(path).FileVersion ?? "" : "" });
            }
        }
        else if (context.OperationName == "geberit.families")
        {
            var app = (UIApplication)context.RevitApplication!;
            var doc = app.ActiveUIDocument?.Document ?? throw new InvalidOperationException("No active document.");
            using var families = new FilteredElementCollector(doc);
            foreach (Family family in families.OfClass(typeof(Family)))
            {
                context.Cancellation.ThrowIfCancellationRequested();
                if (family.Name.Contains("Geberit", StringComparison.OrdinalIgnoreCase))
                    result.Add(new JObject { ["familyId"] = family.Id.Value, ["familyName"] = family.Name });
            }
        }
        else throw new InvalidOperationException("Unknown operation.");
        return new() { Status = "succeeded", TransactionOutcome = "none", ModelChanged = false,
            ExternalEffects = false, ResultJson = result.ToString(Formatting.None) };
    }
}
