using ElectroFlow.Core.Catalog;
using ElectroFlow.Core.Editing;
using ElectroFlow.Core.Geometry;
using ElectroFlow.Core.Models;
using ElectroFlow.Core.Persistence;

namespace ElectroFlow.Tests;

public class Phase1CoreAndAssetTests
{
    [Fact]
    public void AllCatalogComponentsAndManifests_AreStrictly10PxGridAlignedAcrossAllRotations()
    {
        foreach (var template in ComponentCatalog.All)
        {
            Assert.True(template.OriginX % 10 == 0, $"{template.TypeId} OriginX={template.OriginX} must be multiple of 10");
            Assert.True(template.OriginY % 10 == 0, $"{template.TypeId} OriginY={template.OriginY} must be multiple of 10");

            var comp = ComponentCatalog.Create(template.TypeId, "X1", 100, 100);
            foreach (int rot in new[] { 0, 90, 180, 270 })
            {
                comp.Rotation = rot;
                foreach (var pin in comp.Pins)
                {
                    Assert.True(pin.LocalX % 10 == 0, $"{template.TypeId}.{pin.Name} LocalX={pin.LocalX} must be multiple of 10");
                    Assert.True(pin.LocalY % 10 == 0, $"{template.TypeId}.{pin.Name} LocalY={pin.LocalY} must be multiple of 10");

                    var world = comp.GetPinWorldPosition(pin);
                    Assert.True(LogicalGrid.IsGridAligned(world), $"{template.TypeId}.{pin.Name} rotated {rot}deg -> ({world.X},{world.Y}) off 10px grid");
                }
            }
        }
    }

    [Fact]
    public void ComponentAssets_ExistForEveryCatalogEntry_AndMatchManifestPins()
    {
        string? dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "ElectroFlow.App", "Assets", "Components"));
        Assert.True(Directory.Exists(dir), $"Assets directory not found: {dir}");

        foreach (var template in ComponentCatalog.All)
        {
            string svgPath = Path.Combine(dir, $"{template.TypeId}.svg");
            string jsonPath = Path.Combine(dir, $"{template.TypeId}.json");
            Assert.True(File.Exists(svgPath), $"Missing SVG asset: {svgPath}");
            Assert.True(File.Exists(jsonPath), $"Missing JSON manifest: {jsonPath}");

            var manifest = ComponentManifest.Deserialize(File.ReadAllText(jsonPath));
            Assert.Equal(template.TypeId, manifest.TypeId);
            Assert.Equal(template.Pins.Count, manifest.Pins.Count);
            foreach (var pin in manifest.Pins)
            {
                Assert.True(pin.LocalX % 10 == 0, $"{manifest.TypeId}.{pin.Name} LocalX off 10px grid");
                Assert.True(pin.LocalY % 10 == 0, $"{manifest.TypeId}.{pin.Name} LocalY off 10px grid");
            }
        }
    }

    [Fact]
    public void OrthogonalRouter_ProducesMinimalManhattanPath()
    {
        var path = OrthogonalRouter.Route(new Point2D(13, 24), new Point2D(97, 82), horizontalFirst: true);
        Assert.Equal(3, path.Count);
        Assert.Equal(new Point2D(10, 20), path[0]);
        Assert.Equal(new Point2D(100, 20), path[1]);
        Assert.Equal(new Point2D(100, 80), path[2]);
    }

    [Fact]
    public void SchematicSerializer_RoundTripsDocumentLosslessly()
    {
        var doc = new SchematicDocument { Title = "Divider Test" };
        var v1 = ComponentCatalog.Create("dc_source", "V1", 40, 60);
        var r1 = ComponentCatalog.Create("resistor", "R1", 160, 80);
        r1.SetDouble(ComponentPropertyKeys.ResistanceOhms, 470);
        doc.Components.AddRange([v1, r1]);
        doc.Wires.Add(new Wire
        {
            StartPin = new PinRef(v1.Id, "POS"),
            EndPin = new PinRef(r1.Id, "1"),
            Points = [v1.TryGetPinWorldPosition("POS")!.Value, r1.TryGetPinWorldPosition("1")!.Value]
        });
        doc.Probes.Add(new Probe
        {
            Label = "CH1",
            TargetKind = ProbeTargetKind.Wire,
            TargetId = doc.Wires[0].Id,
            ChannelIndex = 0,
            WorldX = 120,
            WorldY = 60
        });

        string json = SchematicSerializer.Serialize(doc);
        var loaded = SchematicSerializer.Deserialize(json);

        Assert.Equal(doc.Title, loaded.Title);
        Assert.Equal(2, loaded.Components.Count);
        Assert.Equal(470, loaded.Components[1].GetDouble(ComponentPropertyKeys.ResistanceOhms));
        Assert.Single(loaded.Wires);
        Assert.Single(loaded.Probes);
        Assert.Equal("CH1", loaded.Probes[0].Label);
    }

    [Fact]
    public void UndoRedoManager_RestoresPriorStates()
    {
        var mgr = new UndoRedoManager();
        var doc = new SchematicDocument { Title = "V1" };
        mgr.PushUndoState(doc);
        doc.Title = "V2";

        var undone = mgr.Undo(doc);
        Assert.NotNull(undone);
        Assert.Equal("V1", undone.Title);

        var redone = mgr.Redo(undone);
        Assert.NotNull(redone);
        Assert.Equal("V2", redone.Title);
    }
}
