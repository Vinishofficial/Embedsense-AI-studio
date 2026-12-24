using System.Text;
using ElectroFlow.Core.Catalog;
using ElectroFlow.Core.Geometry;
using ElectroFlow.Core.Import;
using ElectroFlow.Core.Models;
using ElectroFlow.Core.Persistence;
using ElectroFlow.SimEngine.Services;

namespace ElectroFlow.Tests;

public class Phase6LibraryAnd3DImportTests
{
    [Fact]
    public void ProteusLibraryImporter_ParsesSpiceSubcktAndProteusBinaryAndAligns10PxGrid()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "ElectroFlow_LibTest_" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(tempDir);
        try
        {
            string spiceLib = Path.Combine(tempDir, "TIMER.LIB");
            File.WriteAllText(spiceLib, """
                * Proteus / SPICE compatible timer
                .SUBCKT NE555 GND TRIG OUT RESET CTRL THRS DISCH VCC
                R1 VCC GND 5000
                .ENDS NE555
                """);

            var subcktParts = ProteusLibraryImporter.ImportFromFile(spiceLib);
            var ne555 = Assert.Single(subcktParts);
            Assert.Equal("NE555", ne555.DisplayName);
            Assert.Equal(8, ne555.Pins.Count);
            Assert.Equal(PinKind.Ground, ne555.Pins[0].Kind);
            Assert.Equal(PinKind.Power, ne555.Pins[7].Kind);

            var layout = ProceduralSvgGenerator.BuildAlignedPinLayout(
                ne555.Pins.Select(p => (p.Name, p.Label, p.Kind)).ToList(),
                ne555.LayoutStyle);

            Assert.True(layout.Width % 20 == 0 && layout.Height % 20 == 0);
            Assert.True(layout.OriginX % 10 == 0 && layout.OriginY % 10 == 0);
            foreach (var pin in layout.Pins)
            {
                Assert.True(pin.LocalX % 10 == 0);
                Assert.True(pin.LocalY % 10 == 0);
            }

            string svg = ProceduralSvgGenerator.GenerateSvg(ne555.DisplayName, ne555.PackageFootprint, ne555.SimBehavior, layout.Width, layout.Height, layout.Pins);
            Assert.Contains("<svg", svg);
            Assert.Contains("NE555", svg);

            // Binary Proteus .LIB scanner test
            string binLib = Path.Combine(tempDir, "SENS_DEMO.LIB");
            byte[] binBytes = [0x01, 0x00, 0x02, .. Encoding.ASCII.GetBytes("HC_SR04"), 0x00, 0x03, .. Encoding.ASCII.GetBytes("VCC"), 0x00, .. Encoding.ASCII.GetBytes("TRIG"), 0x00, .. Encoding.ASCII.GetBytes("ECHO"), 0x00, .. Encoding.ASCII.GetBytes("GND"), 0x00];
            File.WriteAllBytes(binLib, binBytes);

            var binParts = ProteusLibraryImporter.ImportFromFile(binLib);
            Assert.Contains(binParts, p => p.DisplayName.Equals("HC_SR04", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Model3DParser_LoadsObjStlStepAndWrlCleanly()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "ElectroFlow_3DTest_" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(tempDir);
        try
        {
            string objPath = Path.Combine(tempDir, "pkg.obj");
            File.WriteAllText(objPath, """
                v 0 0 0
                v 10 0 0
                v 10 4 6
                v 0 4 6
                f 1 2 3 4
                """);
            var objMesh = Model3DParser.LoadFromFile(objPath);
            Assert.Equal(2, objMesh.Triangles.Count);
            Assert.Equal(10f, objMesh.RawSizeMm.X, 2);

            string stlPath = Path.Combine(tempDir, "cap.stl");
            File.WriteAllText(stlPath, """
                solid cap
                facet normal 0 0 1
                  outer loop
                    vertex 0 0 0
                    vertex 5 0 0
                    vertex 5 5 3
                  endloop
                endfacet
                endsolid cap
                """);
            var stlMesh = Model3DParser.LoadFromFile(stlPath);
            Assert.Single(stlMesh.Triangles);

            string stepPath = Path.Combine(tempDir, "dip8.step");
            File.WriteAllText(stepPath, """
                ISO-10303-21;
                DATA;
                #1=CARTESIAN_POINT('',(0.,0.,0.));
                #2=CARTESIAN_POINT('',(9.5,0.,0.));
                #3=CARTESIAN_POINT('',(9.5,6.4,3.5));
                #4=CARTESIAN_POINT('',(0.,6.4,3.5));
                #5=VERTEX_POINT('',#1);
                #6=VERTEX_POINT('',#2);
                #7=EDGE_CURVE('',#5,#6,#99,.T.);
                ENDSEC;
                """);
            var stepMesh = Model3DParser.LoadFromFile(stepPath);
            Assert.Equal(12, stepMesh.Triangles.Count); // bounding body + edges
            Assert.NotEmpty(stepMesh.WireEdges);

            string wrlPath = Path.Combine(tempDir, "led.wrl");
            File.WriteAllText(wrlPath, """
                #VRML V2.0 utf8
                Shape { geometry IndexedFaceSet {
                  coord Coordinate { point [ 0 0 0, 5 0 0, 0 8 0 ] }
                  coordIndex [ 0, 1, 2, -1 ]
                } }
                """);
            var wrlMesh = Model3DParser.LoadFromFile(wrlPath);
            Assert.Single(wrlMesh.Triangles);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void UserComponentLibraryStore_PersistsRegistersAndSimulatesCustomPart()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "ElectroFlow_StoreTest_" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(tempDir);
        string typeId = "test_cust_res_" + Guid.NewGuid().ToString("N")[..6];
        try
        {
            var layout = ProceduralSvgGenerator.BuildAlignedPinLayout(
                [("A", "1", PinKind.Passive), ("B", "2", PinKind.Passive)],
                PackageLayoutStyle.TwoPinHorizontal);
            string svg = ProceduralSvgGenerator.GenerateSvg("Custom 500R", "AXIAL-0.4", "resistor", layout.Width, layout.Height, layout.Pins);

            var tmpl = new ComponentTemplate
            {
                TypeId = typeId,
                DisplayName = "Custom 500R",
                Category = "Custom Parts",
                DesignatorPrefix = "RC",
                Width = layout.Width,
                Height = layout.Height,
                OriginX = layout.OriginX,
                OriginY = layout.OriginY,
                Pins = layout.Pins,
                PackageFootprint = "AXIAL-0.4",
                CustomSvgMarkup = svg,
                IsUserCustom = true,
                DefaultProperties = new Dictionary<string, string>
                {
                    [ComponentPropertyKeys.SimBehavior] = "resistor",
                    [ComponentPropertyKeys.ResistanceOhms] = "500"
                }
            };

            UserComponentLibraryStore.SaveOrUpdate(tmpl, tempDir);
            Assert.True(ComponentCatalog.UnregisterCustom(typeId));

            var reloaded = UserComponentLibraryStore.LoadAndRegisterAll(tempDir);
            Assert.Single(reloaded);
            Assert.NotNull(ComponentCatalog.Get(typeId));

            // Wire custom resistor across 5V DC source and verify Ohm's Law I = 10 mA
            var doc = new SchematicDocument { Title = "Custom Resistor Circuit" };
            var v1 = ComponentCatalog.Create("dc_source", "V1", 40, 80);
            var rc1 = ComponentCatalog.Create(typeId, "RC1", 160, 100);
            var gnd = ComponentCatalog.Create("ground", "GND1", 60, 200);
            doc.Components.AddRange([v1, rc1, gnd]);
            doc.Wires.Add(new Wire { StartPin = new PinRef(v1.Id, "POS"), EndPin = new PinRef(rc1.Id, "A"), Points = [v1.TryGetPinWorldPosition("POS")!.Value, rc1.TryGetPinWorldPosition("A")!.Value] });
            doc.Wires.Add(new Wire { StartPin = new PinRef(rc1.Id, "B"), EndPin = new PinRef(v1.Id, "NEG"), Points = [rc1.TryGetPinWorldPosition("B")!.Value, v1.TryGetPinWorldPosition("NEG")!.Value] });
            doc.Wires.Add(new Wire { StartPin = new PinRef(v1.Id, "NEG"), EndPin = new PinRef(gnd.Id, "GND"), Points = [v1.TryGetPinWorldPosition("NEG")!.Value, gnd.TryGetPinWorldPosition("GND")!.Value] });

            // Round-trip .eflow serialization
            var roundTripped = SchematicSerializer.Deserialize(SchematicSerializer.Serialize(doc));
            using var sim = new SimulationService();
            var snap = sim.EvaluateDcSnapshot(roundTripped);
            Assert.Null(snap.FaultMessage);
            Assert.InRange(Math.Abs(snap.ComponentCurrents[rc1.Id]), 0.0099, 0.0101);
        }
        finally
        {
            ComponentCatalog.UnregisterCustom(typeId);
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
