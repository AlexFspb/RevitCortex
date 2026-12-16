using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using System.Xml.Linq;
using Newtonsoft.Json.Linq;
using RevitCortex.Core.Addins;
using RevitCortex.Core.Results;
using RevitCortex.Core.Session;
using RevitCortex.Core.Tools;

namespace RevitCortex.Tools.Meta;

[ToolSafety(true, false)]
public sealed class AddinDiscoverTool : ICortexTool
{
    public string Name => "addin_discover";
    public string Category => "Meta";
    public bool RequiresDocument => false;
    public bool IsDynamic => false;
    public string Description => "Inspect Revit 2026 manifests and managed modules in this process without loading plugins.";

    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var roots = new[] { Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.CommonApplicationData,
            Environment.SpecialFolder.ProgramFiles }.Select(folder => Path.Combine(Environment.GetFolderPath(folder), "Autodesk"));
        var modules = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies().Where(a => !a.IsDynamic))
        {
            try
            {
                if (!string.IsNullOrEmpty(assembly.Location))
                    modules[assembly.Location] = assembly.GetName().Version?.ToString();
            }
            catch (NotSupportedException) { }
        }
        var providers = AddinRegistry.Shared.List();
        var adapters = providers.Where(p => p.Value<string>("state") is "ready" or "busy").Select(p => p.Value<string>("pluginId")).OfType<string>().ToArray();
        var inventory = Scan(roots, modules, adapters);
        return CortexResult<object>.Ok(new { pid = Environment.ProcessId, port = session.BridgePort,
            inventory, providers, note = "Assembly presence does not establish startup success, licensing or UI command availability." });
    }

    internal static JObject Scan(IEnumerable<string> roots, Dictionary<string,string?> modules, string[] adapters)
    {
        var entries = new JArray();
        var errors = new JArray();
        const int limit = 512;
        var truncated = false;
        var bundleCount = 0;
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots)
        {
            Collect(Path.Combine(root, "Revit", "Addins", "2026"));
            var packages = Path.Combine(root, "ApplicationPlugins");
            if (!Directory.Exists(packages)) continue;
            try
            {
                foreach (var bundle in Directory.EnumerateDirectories(packages, "*.bundle"))
                {
                    if (++bundleCount > limit) { truncated = true; break; }
                    Collect(Path.Combine(bundle, "Revit2026"));
                    var manifest = Path.Combine(bundle, "PackageContents.xml");
                    if (!File.Exists(manifest)) continue;
                    try
                    {
                        foreach (var component in Read(manifest).Descendants("ComponentEntry"))
                        {
                            var module = (string?)component.Attribute("ModuleName");
                            if (module == null || !module.EndsWith(".addin", StringComparison.OrdinalIgnoreCase)) continue;
                            if (files.Count >= limit) { truncated = true; break; }
                            var requirement = component.Element("RuntimeRequirements") ?? component.Parent?.Element("RuntimeRequirements") ??
                                component.Document?.Root?.Element("RuntimeRequirements");
                            if (!Supports2026(requirement)) continue;
                            var path = Path.GetFullPath(module, bundle);
                            if (path.StartsWith(bundle + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                                files.Add(path);
                        }
                    }
                    catch (Exception ex) { errors.Add(new JObject { ["file"] = manifest, ["error"] = ex.Message }); }
                }
            }
            catch (Exception ex) { errors.Add(ex.Message); }
        }
        foreach (var file in files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                foreach (var node in Read(file).Descendants("AddIn"))
                {
                    if (entries.Count >= limit) { truncated = true; break; }
                    var library = ((string?)node.Element("Assembly"))?.Trim().Trim('"');
                    if (string.IsNullOrWhiteSpace(library))
                    {
                        errors.Add("Missing Assembly in " + file);
                        continue;
                    }
                    var path = Path.GetFullPath(library, Path.GetDirectoryName(file)!);
                    var loaded = modules.TryGetValue(path, out var version);
                    var local = Path.IsPathFullyQualified(path) && !path.StartsWith(@"\\", StringComparison.Ordinal);
                    var installed = local && File.Exists(path);
                    var id = ((string?)node.Element("AddInId") ?? (string?)node.Element("ClientId"))?.Trim();
                    var type = (string?)node.Attribute("Type");
                    var adapterId = Guid.TryParse(id, out var guid) ? "adapter." + guid.ToString("D") : null;
                    entries.Add(new JObject {
                        ["manifest"] = file, ["name"] = (string?)node.Element("Name") ?? (string?)node.Element("Text") ?? Path.GetFileNameWithoutExtension(path),
                        ["assemblyPath"] = path, ["assemblyLoaded"] = loaded, ["loadedVersion"] = version,
                        ["fileVersion"] = installed ? System.Diagnostics.FileVersionInfo.GetVersionInfo(path).FileVersion : null,
                        ["entryPoint"] = (string?)node.Element("FullClassName"), ["manifestType"] = type,
                        ["addinId"] = id, ["declaredCommandId"] = type == "Command" ? id : null,
                        ["adapterId"] = adapterId != null && adapters.Contains(adapterId, StringComparer.OrdinalIgnoreCase) ? adapterId : null
                    });
                }
            }
            catch (Exception ex) { errors.Add(new JObject { ["file"] = file, ["error"] = ex.Message }); }
        }
        return new JObject { ["entries"] = entries, ["errors"] = errors, ["truncated"] = truncated };

        void Collect(string directory)
        {
            try
            {
                if (Directory.Exists(directory))
                    foreach (var file in Directory.EnumerateFiles(directory, "*.addin"))
                    {
                        if (files.Count >= limit) { truncated = true; break; }
                        files.Add(file);
                    }
            }
            catch (Exception ex) { errors.Add(ex.Message); }
        }
    }

    private static XDocument Read(string path)
    {
        using var stream = File.OpenRead(path);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null, MaxCharactersInDocument = 2_000_000 });
        return XDocument.Load(reader);
    }

    private static bool Supports2026(XElement? limits)
    {
        var min = (string?)limits?.Attribute("SeriesMin");
        var max = (string?)limits?.Attribute("SeriesMax");
        return (min == null || string.CompareOrdinal(min, "R2026") <= 0) &&
            (max == null || string.CompareOrdinal(max, "R2026") >= 0);
    }
}
