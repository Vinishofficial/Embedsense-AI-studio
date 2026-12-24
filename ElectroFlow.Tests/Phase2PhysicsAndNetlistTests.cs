using ElectroFlow.Core.Catalog;
using ElectroFlow.Core.Geometry;
using ElectroFlow.Core.Models;
using ElectroFlow.Core.Netlist;
using ElectroFlow.SimEngine.Services;

namespace ElectroFlow.Tests;

public class Phase2PhysicsAndNetlistTests
{
    private static void WirePins(SchematicDocument doc, ElectronicComponent a, string pinA, ElectronicComponent b, string pinB, bool horizontalFirst = true)
    {
        var p1 = a.TryGetPinWorldPosition(pinA)!.Value;
        var p2 = b.TryGetPinWorldPosition(pinB)!.Value;
        doc.Wires.Add(new Wire
        {
            StartPin = new PinRef(a.Id, pinA),
            EndPin = new PinRef(b.Id, pinB),
            Points = OrthogonalRouter.Route(p1, p2, horizontalFirst)
        });
    }

    [Fact]
    public void NetlistCompiler_GroundAlwaysReservesNet0_AndNonShortingCrossoversStaySeparate()
    {
        var doc = new SchematicDocument();
        var v1 = ComponentCatalog.Create("dc_source", "V1", 40, 40);
        var r1 = ComponentCatalog.Create("resistor", "R1", 160, 40);
        var gnd = ComponentCatalog.Create("ground", "GND1", 60, 140);
        doc.Components.AddRange([v1, r1, gnd]);

        // Crossing orthogonal wires without endpoint junction
        doc.Wires.Add(new Wire
        {
            StartPin = new PinRef(v1.Id, "POS"),
            EndPin = new PinRef(r1.Id, "1"),
            Points = [new(80, 40), new(160, 40), new(160, 60)]
        });
        doc.Wires.Add(new Wire
        {
            StartPin = new PinRef(v1.Id, "NEG"),
            EndPin = new PinRef(gnd.Id, "GND"),
            Points = [new(80, 120), new(120, 120), new(120, 10), new(20, 10), new(20, 140), new(80, 140)]
        });
        // Add an isolated horizontal wire crossing the vertical segment at x=120, y=70 (no vertex at (120,70))
        var r2 = ComponentCatalog.Create("resistor", "R2", 260, 50);
        doc.Components.Add(r2);
        doc.Wires.Add(new Wire
        {
            StartPin = new PinRef(r1.Id, "2"),
            EndPin = new PinRef(r2.Id, "1"),
            Points = [new(260, 60), new(260, 70)]
        });
        // Explicit crossing wire across (120, 70)
        var cross = new Wire { Points = [new(100, 70), new(140, 70)] };
        doc.Wires.Add(cross);

        var compiled = NetlistCompiler.Compile(doc);
        Assert.Equal("Net_0", compiled.PinToNet[$"{gnd.Id}:GND"]);
        Assert.Equal("Net_0", compiled.PinToNet[$"{v1.Id}:NEG"]);
        Assert.NotEqual("Net_0", compiled.PinToNet[$"{v1.Id}:POS"]);
        Assert.NotEqual("Net_0", compiled.WireToNet[cross.Id]);
    }

    [Fact]
    public void NetlistCompiler_DetectsTJunctionOntoExistingWireSegment()
    {
        var doc = new SchematicDocument();
        var v1 = ComponentCatalog.Create("dc_source", "V1", 0, 0);
        var r1 = ComponentCatalog.Create("resistor", "R1", 200, 40);
        var r2 = ComponentCatalog.Create("resistor", "R2", 100, 100);
        doc.Components.AddRange([v1, r1, r2]);

        // Horizontal trunk from (40,0) to (200,0) -> (200,60)
        doc.Wires.Add(new Wire
        {
            StartPin = new PinRef(v1.Id, "POS"),
            EndPin = new PinRef(r1.Id, "1"),
            Points = [new(40, 0), new(200, 0), new(200, 60)]
        });

        // Branch wire starts at r2.Pin1=(100,120) and terminates right onto trunk interior at (100,0)
        doc.Wires.Add(new Wire
        {
            StartPin = new PinRef(r2.Id, "1"),
            Points = [new(100, 120), new(100, 0)]
        });

        var compiled = NetlistCompiler.Compile(doc);
        Assert.Equal(compiled.PinToNet[$"{v1.Id}:POS"], compiled.PinToNet[$"{r2.Id}:1"]);
        Assert.Contains(new Point2D(100, 0), compiled.JunctionPoints);
    }

    [Fact]
    public void OhmsLaw_5VAcross1kOhm_ProducesExact5mA()
    {
        var doc = new SchematicDocument();
        var v1 = ComponentCatalog.Create("dc_source", "V1", 40, 40);
        v1.SetDouble(ComponentPropertyKeys.VoltageVolts, 5.0);
        var r1 = ComponentCatalog.Create("resistor", "R1", 180, 40);
        r1.SetDouble(ComponentPropertyKeys.ResistanceOhms, 1000.0);
        var gnd = ComponentCatalog.Create("ground", "GND1", 60, 140);
        doc.Components.AddRange([v1, r1, gnd]);

        WirePins(doc, v1, "POS", r1, "1", horizontalFirst: true);
        WirePins(doc, r1, "2", v1, "NEG", horizontalFirst: false);
        WirePins(doc, v1, "NEG", gnd, "GND");

        using var sim = new SimulationService();
        var snap = sim.EvaluateDcSnapshot(doc);
        Assert.Null(snap.FaultMessage);

        Assert.Equal(5.0, snap.PinVoltages[$"{r1.Id}:1"], 3);
        Assert.Equal(0.0, snap.PinVoltages[$"{r1.Id}:2"], 3);
        Assert.Equal(0.005, snap.ComponentCurrents[r1.Id], 4);
        Assert.Equal(0.005, snap.ComponentCurrents[v1.Id], 4);
        Assert.True(snap.WireCurrents[doc.Wires[0].Id] > 0.0049);
    }

    [Fact]
    public void SeriesAndParallelResistors_MatchKirchhoffLaws()
    {
        // Series: 10V -> 1k -> 3k -> GND => midpoint = 7.5V, I = 2.5 mA
        var seriesDoc = new SchematicDocument();
        var vs = ComponentCatalog.Create("dc_source", "V1", 40, 40);
        vs.SetDouble(ComponentPropertyKeys.VoltageVolts, 10.0);
        var rs1 = ComponentCatalog.Create("resistor", "R1", 180, 20);
        rs1.SetDouble(ComponentPropertyKeys.ResistanceOhms, 1000.0);
        var rs2 = ComponentCatalog.Create("resistor", "R2", 320, 20);
        rs2.SetDouble(ComponentPropertyKeys.ResistanceOhms, 3000.0);
        var gs = ComponentCatalog.Create("ground", "GND1", 60, 140);
        seriesDoc.Components.AddRange([vs, rs1, rs2, gs]);
        WirePins(seriesDoc, vs, "POS", rs1, "1", horizontalFirst: true);
        WirePins(seriesDoc, rs1, "2", rs2, "1", horizontalFirst: true);
        WirePins(seriesDoc, rs2, "2", gs, "GND", horizontalFirst: false);
        WirePins(seriesDoc, vs, "NEG", gs, "GND");

        using var sim = new SimulationService();
        var seriesSnap = sim.EvaluateDcSnapshot(seriesDoc);
        Assert.Null(seriesSnap.FaultMessage);
        Assert.InRange(seriesSnap.PinVoltages[$"{rs2.Id}:1"], 7.49, 7.51);
        Assert.InRange(seriesSnap.ComponentCurrents[rs1.Id], 0.00249, 0.00251);

        // Parallel: 5V -> (1k || 1k) -> GND => Itotal = 10 mA, each branch = 5 mA
        var parDoc = new SchematicDocument();
        var vp = ComponentCatalog.Create("dc_source", "V1", 40, 40);
        vp.SetDouble(ComponentPropertyKeys.VoltageVolts, 5.0);
        var rp1 = ComponentCatalog.Create("resistor", "R1", 180, 20);
        rp1.SetDouble(ComponentPropertyKeys.ResistanceOhms, 1000.0);
        var rp2 = ComponentCatalog.Create("resistor", "R2", 180, 80);
        rp2.SetDouble(ComponentPropertyKeys.ResistanceOhms, 1000.0);
        var gp = ComponentCatalog.Create("ground", "GND1", 60, 160);
        parDoc.Components.AddRange([vp, rp1, rp2, gp]);
        WirePins(parDoc, vp, "POS", rp1, "1", horizontalFirst: true);
        WirePins(parDoc, vp, "POS", rp2, "1", horizontalFirst: false);
        WirePins(parDoc, rp1, "2", gp, "GND", horizontalFirst: false);
        WirePins(parDoc, rp2, "2", gp, "GND", horizontalFirst: false);
        WirePins(parDoc, vp, "NEG", gp, "GND");

        var parSnap = sim.EvaluateDcSnapshot(parDoc);
        Assert.InRange(parSnap.ComponentCurrents[rp1.Id], 0.00499, 0.00501);
        Assert.InRange(parSnap.ComponentCurrents[rp2.Id], 0.00499, 0.00501);
        Assert.InRange(parSnap.ComponentCurrents[vp.Id], 0.00998, 0.01002);
    }

    [Fact]
    public void LedForwardVoltageAndBurnoutThreshold_BehaveAccurately()
    {
        // Safe Red LED: 5V + 220 ohm => Vf ~ 1.85V, I ~ 14.3 mA
        var doc = new SchematicDocument();
        var v1 = ComponentCatalog.Create("dc_source", "V1", 40, 40);
        var r1 = ComponentCatalog.Create("resistor", "R1", 160, 20);
        r1.SetDouble(ComponentPropertyKeys.ResistanceOhms, 220.0);
        var led = ComponentCatalog.Create("led_red", "D1", 300, 10);
        var gnd = ComponentCatalog.Create("ground", "GND1", 60, 140);
        doc.Components.AddRange([v1, r1, led, gnd]);
        WirePins(doc, v1, "POS", r1, "1", horizontalFirst: true);
        WirePins(doc, r1, "2", led, "A", horizontalFirst: true);
        WirePins(doc, led, "K", gnd, "GND", horizontalFirst: false);
        WirePins(doc, v1, "NEG", gnd, "GND");

        using var sim = new SimulationService();
        var safeSnap = sim.EvaluateDcSnapshot(doc);
        Assert.Null(safeSnap.FaultMessage);
        var ledState = safeSnap.States[led.Id];
        Assert.False(ledState.IsBurnedOut);
        Assert.InRange(ledState.VoltageDrop, 1.75, 1.95);
        Assert.InRange(ledState.CurrentAmps, 0.013, 0.016);
        Assert.True(ledState.Brightness > 0.5);

        // Drop resistance to 22 ohm => >130 mA => triggers >40 mA burnout
        r1.SetDouble(ComponentPropertyKeys.ResistanceOhms, 22.0);
        var blowSnap = sim.EvaluateDcSnapshot(doc);
        Assert.True(blowSnap.States[led.Id].IsBurnedOut);
        Assert.NotNull(blowSnap.FaultMessage);

        // Next evaluation sees blown open circuit until Reset()
        var afterBlow = sim.EvaluateDcSnapshot(doc);
        Assert.True(afterBlow.States[led.Id].IsBurnedOut);
        Assert.True(afterBlow.States[led.Id].CurrentAmps < 0.001);
        Assert.Equal(0.0, afterBlow.States[led.Id].Brightness);

        // Reset restores LED when resistance is safe again
        r1.SetDouble(ComponentPropertyKeys.ResistanceOhms, 220.0);
        sim.Reset();
        var recovered = sim.LatestSnapshot;
        Assert.False(recovered.States[led.Id].IsBurnedOut);
        Assert.InRange(recovered.States[led.Id].CurrentAmps, 0.013, 0.016);
    }

    [Fact]
    public void ToggleSwitchAndPotentiometer_ModifyCircuitLive()
    {
        var doc = new SchematicDocument();
        var v1 = ComponentCatalog.Create("dc_source", "V1", 40, 40);
        var sw = ComponentCatalog.Create("toggle_switch", "SW1", 140, 10);
        var pot = ComponentCatalog.Create("potentiometer", "RV1", 260, 0);
        pot.SetDouble(ComponentPropertyKeys.ResistanceOhms, 1000.0);
        pot.SetDouble(ComponentPropertyKeys.PotentiometerPosition, 0.25);
        var gnd = ComponentCatalog.Create("ground", "GND1", 60, 140);
        doc.Components.AddRange([v1, sw, pot, gnd]);

        WirePins(doc, v1, "POS", sw, "1", horizontalFirst: true);
        WirePins(doc, sw, "2", pot, "1", horizontalFirst: true);
        WirePins(doc, pot, "3", gnd, "GND", horizontalFirst: false);
        WirePins(doc, v1, "NEG", gnd, "GND");

        using var sim = new SimulationService();
        sw.SetBool(ComponentPropertyKeys.IsClosed, true);
        var closedSnap = sim.EvaluateDcSnapshot(doc);
        Assert.Null(closedSnap.FaultMessage);
        // R1-to-Wiper = 250 ohm, Wiper-to-Pin3 = 750 ohm => V(W) = 5 * 750 / 1000 = 3.75V
        Assert.InRange(closedSnap.PinVoltages[$"{pot.Id}:2"], 3.70, 3.80);

        sw.SetBool(ComponentPropertyKeys.IsClosed, false);
        var openSnap = sim.EvaluateDcSnapshot(doc);
        Assert.True(openSnap.PinVoltages[$"{pot.Id}:2"] < 0.01);
    }

    [Fact]
    public void TransientSimulation_LiveThreadProducesSnapshotsAndRcCharging()
    {
        var doc = new SchematicDocument();
        var v1 = ComponentCatalog.Create("dc_source", "V1", 40, 40);
        var sw = ComponentCatalog.Create("toggle_switch", "SW1", 140, 10);
        sw.SetBool(ComponentPropertyKeys.IsClosed, false);
        var r1 = ComponentCatalog.Create("resistor", "R1", 240, 20);
        r1.SetDouble(ComponentPropertyKeys.ResistanceOhms, 1000.0);
        var c1 = ComponentCatalog.Create("capacitor", "C1", 360, 10);
        c1.SetDouble(ComponentPropertyKeys.CapacitanceFarads, 1e-6); // tau = 1 ms
        var gnd = ComponentCatalog.Create("ground", "GND1", 60, 160);
        doc.Components.AddRange([v1, sw, r1, c1, gnd]);

        WirePins(doc, v1, "POS", sw, "1", horizontalFirst: true);
        WirePins(doc, sw, "2", r1, "1", horizontalFirst: true);
        WirePins(doc, r1, "2", c1, "POS", horizontalFirst: true);
        WirePins(doc, c1, "NEG", gnd, "GND", horizontalFirst: false);
        WirePins(doc, v1, "NEG", gnd, "GND");

        using var sim = new SimulationService { SpeedMultiplier = 2.0 };
        sim.SetDocument(doc, resetBurnoutAndTime: true);
        Assert.Null(sim.LatestSnapshot.FaultMessage);
        sim.Start();
        SpinWait.SpinUntil(() => sim.LatestSnapshot.SimTimeSeconds >= 0.002, TimeSpan.FromSeconds(2));
        Assert.Null(sim.LatestSnapshot.FaultMessage);
        Assert.True(sim.LatestSnapshot.PinVoltages[$"{c1.Id}:POS"] < 0.05);

        // Close switch during live transient simulation
        double tBeforeClose = sim.LatestSnapshot.SimTimeSeconds;
        sw.SetBool(ComponentPropertyKeys.IsClosed, true);
        sim.NotifyInteractiveControlChanged();
        SpinWait.SpinUntil(() => sim.LatestSnapshot.SimTimeSeconds >= tBeforeClose + 0.010, TimeSpan.FromSeconds(2));
        sim.Pause();

        Assert.True(sim.LatestSnapshot.SimTimeSeconds > 0.005);
        Assert.InRange(sim.LatestSnapshot.PinVoltages[$"{c1.Id}:POS"], 4.5, 5.01);
    }
}
