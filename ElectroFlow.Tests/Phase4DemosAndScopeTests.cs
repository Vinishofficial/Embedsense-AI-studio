using ElectroFlow.Core.Models;
using ElectroFlow.Core.Persistence;
using ElectroFlow.SimEngine.Models;
using ElectroFlow.SimEngine.Services;

namespace ElectroFlow.Tests;

public class Phase4DemosAndScopeTests
{
    private static string DemosDir =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "ElectroFlow.App", "Assets", "Demos"));

    [Fact]
    public void Demo01_LedInteractiveAndBurnout_ScalesBrightnessAndBurnsOutAbove40mA()
    {
        string path = Path.Combine(DemosDir, "01_LED_Interactive_And_Burnout.eflow");
        Assert.True(File.Exists(path), $"Missing demo file: {path}");

        var doc = SchematicSerializer.LoadFromFile(path);
        var rv1 = doc.Components.First(c => c.TypeId == "potentiometer");
        var led = doc.Components.First(c => c.TypeId == "led_red");

        using var sim = new SimulationService();
        // Default 50% pot => ~5.8 mA safe glow
        var s50 = sim.EvaluateDcSnapshot(doc);
        Assert.Null(s50.FaultMessage);
        Assert.False(s50.States[led.Id].IsBurnedOut);
        Assert.InRange(s50.States[led.Id].CurrentAmps, 0.004, 0.008);

        // Increase pot toward 85% => brighter (~16 mA)
        rv1.SetDouble(ComponentPropertyKeys.PotentiometerPosition, 0.85);
        var s85 = sim.EvaluateDcSnapshot(doc);
        Assert.False(s85.States[led.Id].IsBurnedOut);
        Assert.True(s85.States[led.Id].Brightness > s50.States[led.Id].Brightness);

        // Push pot to 98% (20 ohm + 47 ohm = 67 ohm => >45 mA) => triggers >40 mA burnout!
        rv1.SetDouble(ComponentPropertyKeys.PotentiometerPosition, 0.98);
        var sBurn = sim.EvaluateDcSnapshot(doc);
        Assert.True(sBurn.States[led.Id].IsBurnedOut);
        Assert.NotNull(sBurn.FaultMessage);
    }

    [Fact]
    public void Demo02_ArduinoUnoBlink_RunsDualLedsUartAndScopeProbes()
    {
        string path = Path.Combine(DemosDir, "02_Arduino_Uno_Blink.eflow");
        Assert.True(File.Exists(path), $"Missing demo file: {path}");

        var doc = SchematicSerializer.LoadFromFile(path);
        Assert.Equal(2, doc.Probes.Count);

        var d1 = doc.Components.First(c => c.TypeId == "led_red");
        var d2 = doc.Components.First(c => c.TypeId == "led_green");

        using var mcuHost = new McuCoSimulationHost();
        using var sim = new SimulationService { SpeedMultiplier = 5.0 };

        string uartAccum = "";
        int scopeSamplesCh0 = 0;
        sim.UartOutputReceived += s => uartAccum += s;
        sim.ScopeSamplesPublished += batch =>
        {
            if (batch.ChannelSamples.TryGetValue(0, out var arr))
                scopeSamplesCh0 += arr.Length;
        };

        sim.AttachMcuHost(mcuHost);
        sim.SetDocument(doc, resetBurnoutAndTime: true);
        sim.Start();

        bool sawRed = false;
        bool sawGreen = false;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline && (!sawRed || !sawGreen || scopeSamplesCh0 == 0 || !uartAccum.Contains("D13=HIGH")))
        {
            var snap = sim.LatestSnapshot;
            if (snap.States.TryGetValue(d1.Id, out var s1) && s1.CurrentAmps > 0.008) sawRed = true;
            if (snap.States.TryGetValue(d2.Id, out var s2) && s2.CurrentAmps > 0.008) sawGreen = true;
            Thread.Sleep(10);
        }

        sim.Pause();
        Assert.True(sawRed, "Expected Demo 02 D13 Red LED to illuminate.");
        Assert.True(sawGreen, "Expected Demo 02 D12 Green LED to illuminate on alternating blink half-cycle.");
        Assert.True(scopeSamplesCh0 > 20, "Expected Virtual Oscilloscope CH1 probe to capture samples.");
        Assert.Contains("Arduino Uno Blink Started", uartAccum);
    }

    [Fact]
    public void Demo03_ArduinoServoLcdScope_DrivesServoLcdSerialAndPwmScope()
    {
        string path = Path.Combine(DemosDir, "03_Arduino_Servo_LCD_Scope.eflow");
        Assert.True(File.Exists(path), $"Missing demo file: {path}");

        var doc = SchematicSerializer.LoadFromFile(path);
        var lcd = doc.Components.First(c => c.TypeId == "lcd_16x2");
        var servo = doc.Components.First(c => c.TypeId == "servo_sg90");
        var pot = doc.Components.First(c => c.TypeId == "potentiometer");

        using var mcuHost = new McuCoSimulationHost();
        using var sim = new SimulationService { SpeedMultiplier = 4.0 };

        string uartAccum = "";
        double maxPwmScopeV = 0;
        double minPwmScopeV = 5;
        sim.UartOutputReceived += s => uartAccum += s;
        sim.ScopeSamplesPublished += batch =>
        {
            if (batch.ChannelSamples.TryGetValue(0, out var arr))
            {
                foreach (double v in arr)
                {
                    if (v > maxPwmScopeV) maxPwmScopeV = v;
                    if (v < minPwmScopeV) minPwmScopeV = v;
                }
            }
        };

        sim.AttachMcuHost(mcuHost);
        sim.SetDocument(doc, resetBurnoutAndTime: true);

        // Set pot to ~100% => A0 ~ 5V => angle ~ 180 deg
        pot.SetDouble(ComponentPropertyKeys.PotentiometerPosition, 1.0);
        sim.Start();

        bool lcdReady = false;
        bool servoMoved = false;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline && (!lcdReady || !servoMoved || maxPwmScopeV < 4.0 || !uartAccum.Contains("Servo Angle")))
        {
            var snap = sim.LatestSnapshot;
            if (snap.States.TryGetValue(lcd.Id, out var lState) && lState.LcdLines is { Count: >= 2 })
            {
                if (lState.LcdBacklightOn &&
                    lState.LcdLines[0].StartsWith("ElectroFlow Lab", StringComparison.Ordinal) &&
                    lState.LcdLines[1].StartsWith("Angle:", StringComparison.Ordinal))
                {
                    lcdReady = true;
                }
            }
            if (snap.States.TryGetValue(servo.Id, out var sState) && sState.ServoAngleDeg > 135.0)
                servoMoved = true;

            Thread.Sleep(10);
        }

        sim.Pause();
        Assert.True(lcdReady, "Expected Demo 03 16x2 LCD to show 'ElectroFlow Lab' and live angle.");
        Assert.True(servoMoved, "Expected Demo 03 SG90 Servo to rotate toward 180 deg when pot=100%.");
        Assert.True(maxPwmScopeV >= 4.0 && minPwmScopeV <= 0.5, $"Expected 0V..5V PWM pulses on CH1 scope, got {minPwmScopeV}..{maxPwmScopeV}V.");
        Assert.Contains("Servo Angle =", uartAccum);
    }

    [Fact]
    public void AllDemosAndInteractiveSwitches_ProduceZeroTimestepTooSmallExceptions()
    {
        int timestepErrors = 0;
        void OnFirstChance(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs e)
        {
            if (e.Exception is SpiceSharp.TimestepTooSmallException)
                Interlocked.Increment(ref timestepErrors);
        }

        AppDomain.CurrentDomain.FirstChanceException += OnFirstChance;
        try
        {
            // Demo 1 live transient + interactive switch & potentiometer toggles
            var doc1 = SchematicSerializer.LoadFromFile(Path.Combine(DemosDir, "01_LED_Interactive_And_Burnout.eflow"));
            var sw1 = doc1.Components.First(c => c.TypeId == "toggle_switch");
            var rv1 = doc1.Components.First(c => c.TypeId == "potentiometer");

            using var mcuHost = new McuCoSimulationHost();
            using var sim = new SimulationService { SpeedMultiplier = 2.0 };
            sim.AttachMcuHost(mcuHost);
            sim.SetDocument(doc1, resetBurnoutAndTime: true);
            sim.Start();

            for (int step = 0; step < 8; step++)
            {
                Thread.Sleep(45);
                Assert.True(sim.IsRunning, "SimulationService stopped unexpectedly on Demo 1.");
                sw1.SetBool(ComponentPropertyKeys.IsClosed, step % 2 == 0);
                rv1.SetDouble(ComponentPropertyKeys.PotentiometerPosition, 0.2 + step * 0.08);
                sim.NotifyInteractiveControlChanged();
            }
            sim.Pause();

            // Demo 2 live co-sim
            var doc2 = SchematicSerializer.LoadFromFile(Path.Combine(DemosDir, "02_Arduino_Uno_Blink.eflow"));
            sim.SetDocument(doc2, resetBurnoutAndTime: true);
            sim.Start();
            Thread.Sleep(350);
            Assert.True(sim.IsRunning, "SimulationService stopped unexpectedly on Demo 2.");
            sim.Pause();

            // Demo 3 live co-sim
            var doc3 = SchematicSerializer.LoadFromFile(Path.Combine(DemosDir, "03_Arduino_Servo_LCD_Scope.eflow"));
            sim.SetDocument(doc3, resetBurnoutAndTime: true);
            sim.Start();
            Thread.Sleep(350);
            Assert.True(sim.IsRunning, "SimulationService stopped unexpectedly on Demo 3.");
            sim.Pause();

            Assert.Equal(0, timestepErrors);
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= OnFirstChance;
        }
    }
}
