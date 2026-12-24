using ElectroFlow.App.Rendering;
using ElectroFlow.App.ViewModels;
using ElectroFlow.Core.Catalog;
using ElectroFlow.Core.Import;
using ElectroFlow.Core.Models;
using ElectroFlow.Core.Persistence;
using SkiaSharp;

namespace ElectroFlow.Tests;

public sealed class ExternalFixtureAttribute : FactAttribute
{
    public ExternalFixtureAttribute(string variable)
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(variable)))
            Skip = $"Set {variable} to the external fixture path.";
    }
}

public class ImportedSymbolTests
{
    [Theory]
    [InlineData("LM7805_TO220", true)]
    [InlineData("LM7805", false)]
    [InlineData("LM7805_SOT23", false)]
    [InlineData("TemperatureSensor", false)]
    [InlineData("LM7805_TO2200", false)]
    public void GeneratedTabNeedsPackageEvidence(string name, bool tab)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            string file = Path.Combine(folder.FullName, "parts.sub");
            File.WriteAllText(file, $".SUBCKT {name} IN GND OUT\n.ENDS\n");
            var editor = new ComponentLibraryViewModel();
            editor.ImportLibraryOrModelFile(file);
            var part = editor.BuildTemplate();
            Assert.Equal(3, part.Pins.Count);
            Assert.Equal(tab, part.CustomSvgMarkup!.Contains("id=\"metal\""));
            Assert.Equal(tab, part.PackageFootprint == "TO-220");
            Assert.Contains(tab ? "Generated TO-220" : "Generated symbol", editor.PreviewDimensionsText);
            Assert.Contains("Generated", part.DefaultProperties[ComponentPropertyKeys.ArtworkNotice]);
            Assert.Equal(["IN", "GND", "OUT"], part.Pins.Select(p => p.Name).ToArray());
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void UnsupportedDrawingStillPreservesSensorContacts()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(folder.FullName, "sensor.lib");
            File.WriteAllText(file, """
                EESchema-LIBRARY Version 2.4
                DEF Sensor U 0 40 Y Y 1 F N
                F2 "Package_TO_SOT_SMD:SOT-23" 0 0 50 H I C CNN
                DRAW
                C 0 0 100 0 1 10 N
                X VCC 1 0 200 100 D 50 50 1 1 W
                X DATA 2 300 0 100 L 50 50 1 1 B
                X GND 3 0 -200 100 U 50 50 1 1 W
                ENDDRAW
                ENDDEF
                """);
            var editor = new ComponentLibraryViewModel();
            editor.ImportLibraryOrModelFile(file);
            Assert.Contains("Generated symbol", editor.PreviewDimensionsText);
            editor.PackageFootprint = "TO-220";
            var part = editor.BuildTemplate();
            Assert.DoesNotContain("id=\"metal\"", part.CustomSvgMarkup);
            Assert.Contains("<circle cx='70' cy='10'", part.CustomSvgMarkup);
            Assert.Contains(">DATA</text>", part.CustomSvgMarkup);
            Assert.Equal([(70d,10d),(130d,50d),(70d,90d)], part.Pins.Select(p => (p.LocalX,p.LocalY)).ToArray());
        }
        finally { folder.Delete(true); }
    }

    [ExternalFixture("EMBEDSENSE_PROTEUS_DHT")]
    public void ProteusSensorArtworkAndLeads()
    {
        var file = Environment.GetEnvironmentVariable("EMBEDSENSE_PROTEUS_DHT")!;
        var editor = new ComponentLibraryViewModel();
        editor.ImportLibraryOrModelFile(file);
        foreach (var (name, polygons, y) in new[] { ("DHT11 SENSOR", 150, 230d), ("DHT22 SENSOR", 29, 260d) })
        {
            editor.SelectedCandidate = Assert.Single(editor.FilteredCandidates, c => !c.IsSavedCustom && c.DisplayName == name);
            var part = editor.BuildTemplate();
            Assert.Equal(polygons, part.CustomSvgMarkup!.Split("<polygon ").Length - 1);
            Assert.Equal(["GND","NC","DATA","VCC"], part.Pins.Select(p => p.Name).ToArray());
            Assert.Equal([110d,90d,70d,50d], part.Pins.Select(p => p.LocalX).ToArray());
            Assert.All(part.Pins, p => Assert.Equal(y, p.LocalY));
            Assert.Contains("controls omitted", editor.PreviewDimensionsText);
            Assert.DoesNotContain("Generated", editor.PreviewDimensionsText);
            Assert.DoesNotContain("Incomplete", editor.PreviewDimensionsText);
        }
    }

    [ExternalFixture("EMBEDSENSE_PROTEUS_ESP")]
    public void ProteusBoardHasNoPhantomParts()
    {
        var file = Environment.GetEnvironmentVariable("EMBEDSENSE_PROTEUS_ESP")!;
        var part = Assert.Single(ProteusLibraryImporter.ImportFromFile(file));
        Assert.Equal("ESP32 DEVKIT CHANCUCO", part.DisplayName);
        Assert.Equal(30, part.Pins.Count);
        Assert.Equal(30, part.Pins.Select(p => p.Name).Distinct().Count());
        Assert.Equal(2, part.Pins.Count(p => p.Label == "GND"));
        var d15 = Assert.Single(part.Geometry!.Pins, p => p.Name == "D15");
        Assert.Equal((340d,330d), (d15.LocalX,d15.LocalY));
        Assert.Contains("CHANCUCO", part.CustomSvgMarkup);
        Assert.Equal(33, part.CustomSvgMarkup!.Split("<text ").Length - 1);
        Assert.False(part.DefaultProperties.ContainsKey(ComponentPropertyKeys.ArtworkNotice));
    }

    [ExternalFixture("EMBEDSENSE_REGULATORS")]
    public void RegulatorRetainsSourceDrawingWhenFootprintChanges()
    {
        var editor = new ComponentLibraryViewModel();
        editor.ImportLibraryOrModelFile(Environment.GetEnvironmentVariable("EMBEDSENSE_REGULATORS")!);
        editor.SelectedCandidate = Assert.Single(editor.FilteredCandidates, c => !c.IsSavedCustom && c.DisplayName == "LM7805_TO220");
        Assert.Contains("Package_TO_SOT_THT:TO-220-3_Vertical", editor.FootprintOptions);
        editor.PackageFootprint = "TO-220";
        var part = editor.BuildTemplate();
        Assert.Contains("y='-15' width='80' height='55'", part.CustomSvgMarkup);
        Assert.Equal([(10d,70d),(70d,130d),(130d,70d)], part.Pins.Select(p => (p.LocalX,p.LocalY)).ToArray());
        Assert.Equal("lm7805", part.DefaultProperties[ComponentPropertyKeys.SimBehavior]);
    }

    [Fact]
    public void LegacySymbolRetainsDrawingAndPinPositions()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(folder.FullName, "Regulator.lib");
            File.WriteAllText(path, """
                EESchema-LIBRARY Version 2.4
                DEF TestRegulator U 0 40 Y Y 1 F N
                DRAW
                S -200 100 200 -100 0 1 10 f
                X IN 1 -300 0 100 R 50 50 1 1 W
                X GND 2 0 -200 100 U 50 50 1 1 W
                X OUT 3 300 0 100 L 50 50 1 1 w
                ENDDRAW
                ENDDEF
                """);
            var editor = new ComponentLibraryViewModel();
            editor.ImportLibraryOrModelFile(path);
            var template = editor.BuildTemplate();
            Assert.Contains("<rect", template.CustomSvgMarkup);
            Assert.Equal([(10d,50d), (70d,90d), (130d,50d)], template.Pins.Select(p => (p.LocalX, p.LocalY)).ToArray());
            VerifyRoundTrip(template, folder.FullName);
        }
        finally { folder.Delete(true); }
    }

    [ExternalFixture("EMBEDSENSE_KICAD_FIXTURE")]
    public void Hdc1080FromPublicKiCadLibrary()
    {
        // https://github.com/KiCad/kicad-symbols/blob/master/Sensor_Humidity.lib
        var path = Environment.GetEnvironmentVariable("EMBEDSENSE_KICAD_FIXTURE")!;
        var editor = new ComponentLibraryViewModel();
        editor.ImportLibraryOrModelFile(path);
        editor.SelectedCandidate = Assert.Single(editor.FilteredCandidates, c => c.DisplayName == "HDC1080" && !c.IsSavedCustom);
        var part = editor.BuildTemplate();
        Assert.Contains("<rect", part.CustomSvgMarkup);
        Assert.Contains("SCL", part.CustomSvgMarkup);
        Assert.Equal("Package_SON:Texas_PWSON-N6", part.PackageFootprint);
        Assert.Equal("hdc1080", part.DefaultProperties[ComponentPropertyKeys.SimBehavior]);
        Assert.Equal(["SDA","GND","NC","NC_2","VCC","SCL","DAP"], part.Pins.Select(p => p.Name).ToArray());
        Assert.Equal([(130d,70d),(50d,130d),(10d,70d),(10d,90d),(50d,10d),(130d,50d),(10d,50d)],
            part.Pins.Select(p => (p.LocalX,p.LocalY)).ToArray());
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            VerifyRoundTrip(part, folder.FullName);
        }
        finally { folder.Delete(true); }
    }

    private static void VerifyRoundTrip(ComponentTemplate template, string folder)
    {
        try
        {
            UserComponentLibraryStore.SaveOrUpdate(template, folder);
            ComponentCatalog.UnregisterCustom(template.TypeId);
            var reloaded = Assert.Single(UserComponentLibraryStore.LoadAndRegisterAll(folder));
            Assert.Equal(template.CustomSvgMarkup, reloaded.CustomSvgMarkup);
            var placed = ComponentCatalog.Create(template.TypeId, "U1", 50, 80, 90);
            var doc = new SchematicDocument();
            doc.Components.Add(placed);
            var restored = Assert.Single(SchematicSerializer.Deserialize(SchematicSerializer.Serialize(doc)).Components);
            Assert.Equal(template.Pins.Select(p => (p.Name,p.LocalX,p.LocalY)), restored.Pins.Select(p => (p.Name,p.LocalX,p.LocalY)));
            Assert.False(Dht11Settings.Matches(restored));
            var registry = ComponentVisualRegistry.Shared;
            registry.RefreshCustomVisual(template.TypeId);
            Assert.NotNull(registry.GetPicture(template.TypeId));
            ComponentCatalog.UnregisterCustom(template.TypeId);
            registry.PrepareEmbedded(restored);
            var picture = registry.GetPicture(restored);
            Assert.NotNull(picture);
            Assert.Equal(template.Width, picture.CullRect.Width);
            using var bitmap = new SKBitmap((int)template.Width, (int)template.Height);
            using var canvas = new SKCanvas(bitmap);
            canvas.Clear(SKColors.Transparent);
            canvas.DrawPicture(picture);
            Assert.True(bitmap.GetPixel(bitmap.Width / 2, bitmap.Height / 2).Alpha > 0);
            var editor = new ComponentLibraryViewModel();
            editor.InspectExistingComponent(restored);
            var edited = editor.BuildTemplate();
            Assert.Equal(template.CustomSvgMarkup, edited.CustomSvgMarkup);
            Assert.Equal(template.Pins.Select(p => (p.LocalX,p.LocalY)), edited.Pins.Select(p => (p.LocalX,p.LocalY)));
        }
        finally { ComponentCatalog.UnregisterCustom(template.TypeId); }
    }
}
