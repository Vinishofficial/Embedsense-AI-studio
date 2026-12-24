using ElectroFlow.Core.Catalog;
using ElectroFlow.Core.Models;
using ElectroFlow.SimEngine.Services;

namespace ElectroFlow.Tests;

public class Phase5BoundaryAndStartupTests
{
    [Fact]
    public void ArchitectureBoundaries_CoreAndSimEngineHaveZeroForbiddenReferences()
    {
        var coreRefs = typeof(SchematicDocument).Assembly.GetReferencedAssemblies()
            .Select(a => a.Name ?? "")
            .ToList();

        Assert.DoesNotContain(coreRefs, r => r.Contains("Avalonia", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(coreRefs, r => r.Contains("SkiaSharp", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(coreRefs, r => r.Contains("Svg", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(coreRefs, r => r.Contains("SpiceSharp", StringComparison.OrdinalIgnoreCase));

        var simRefs = typeof(SimulationService).Assembly.GetReferencedAssemblies()
            .Select(a => a.Name ?? "")
            .ToList();

        Assert.DoesNotContain(simRefs, r => r.Contains("Avalonia", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(simRefs, r => r.Contains("SkiaSharp", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(simRefs, r => r.Contains("Svg", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void AppOutputDirectory_ContainsNativeBridgeDllAllAssetsAndAllDemos()
    {
        string appOutDir = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "ElectroFlow.App", "bin", "Debug", "net10.0"));

        Assert.True(Directory.Exists(appOutDir), $"App output dir missing: {appOutDir}");
        Assert.True(File.Exists(Path.Combine(appOutDir, "ElectroFlow.NativeBridge.dll")), "ElectroFlow.NativeBridge.dll missing from App output");
        Assert.True(File.Exists(Path.Combine(appOutDir, "ElectroFlow.App.dll")), "ElectroFlow.App.dll missing from App output");

        string compDir = Path.Combine(appOutDir, "Assets", "Components");
        foreach (var t in ComponentCatalog.All)
        {
            Assert.True(File.Exists(Path.Combine(compDir, $"{t.TypeId}.svg")), $"Missing output SVG: {t.TypeId}.svg");
            Assert.True(File.Exists(Path.Combine(compDir, $"{t.TypeId}.json")), $"Missing output JSON: {t.TypeId}.json");
        }

        string demoDir = Path.Combine(appOutDir, "Assets", "Demos");
        Assert.True(File.Exists(Path.Combine(demoDir, "01_LED_Interactive_And_Burnout.eflow")));
        Assert.True(File.Exists(Path.Combine(demoDir, "02_Arduino_Uno_Blink.eflow")));
        Assert.True(File.Exists(Path.Combine(demoDir, "03_Arduino_Servo_LCD_Scope.eflow")));
    }
}
