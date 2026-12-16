using Newtonsoft.Json.Linq;
using RevitCortex.Tools.Meta;
using Xunit;

namespace RevitCortex.Tests.Tools;

public class AddinDiscoveryTests
{
    [Fact]
    public void BundleUsesPerComponentYearAndReportsUnregisteredAdapter()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var dir = root.CreateSubdirectory("ApplicationPlugins/Test.bundle");
            File.WriteAllText(Path.Combine(dir.FullName, "PackageContents.xml"), """
                <ApplicationPackage><Components>
                <ComponentEntry ModuleName="old.addin"><RuntimeRequirements SeriesMax="R2025"/></ComponentEntry>
                <ComponentEntry ModuleName="current.addin"><RuntimeRequirements SeriesMin="R2026"/></ComponentEntry>
                </Components></ApplicationPackage>
                """);
            File.WriteAllText(Path.Combine(dir.FullName, "current.addin"),
                "<RevitAddIns><AddIn Type='Application'><Assembly>current.dll</Assembly></AddIn></RevitAddIns>");
            var result = AddinDiscoverTool.Scan([root.FullName], new(), []);
            Assert.Empty((JArray)result["errors"]!);
            Assert.Single((JArray)result["entries"]!);
            Assert.False(result.Value<bool>("truncated"));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void DiscoverySeparatesDeclaredCommandsFromLoadedModulesAndSurvivesInvalidXml()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var dir = root.CreateSubdirectory("Revit/Addins/2026");
            var id = Guid.NewGuid();
            File.WriteAllText(Path.Combine(dir.FullName, "bad.addin"), "<!DOCTYPE a><a/>");
            File.WriteAllText(Path.Combine(dir.FullName, "ok.addin"), $"""
                <RevitAddIns><AddIn Type="Command"><Text>Demo</Text><Assembly>demo.dll</Assembly>
                <AddInId>{id}</AddInId><FullClassName>Demo.Run</FullClassName></AddIn></RevitAddIns>
                """);
            var adapter = "adapter." + id;
            var modules = new Dictionary<string, string?> { [Path.Combine(dir.FullName, "demo.dll")] = "1.2" };
            var result = AddinDiscoverTool.Scan([root.FullName], modules, [adapter]);
            var row = Assert.Single((JArray)result["entries"]!);
            Assert.Equal(adapter, row.Value<string>("adapterId"));
            Assert.Equal(id.ToString(), row.Value<string>("declaredCommandId"));
            Assert.True(row.Value<bool>("assemblyLoaded"));
            Assert.Single((JArray)result["errors"]!);
            var absent = AddinDiscoverTool.Scan([root.FullName], new(), []);
            Assert.False(absent["entries"]![0]!.Value<bool>("assemblyLoaded"));
            Assert.Null(absent["entries"]![0]!.Value<string>("adapterId"));
        }
        finally { root.Delete(true); }
    }
}
