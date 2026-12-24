using ElectroFlow.Core.Catalog;
using ElectroFlow.Core.Geometry;
using ElectroFlow.Core.Models;
using ElectroFlow.SimEngine.Arduino;
using ElectroFlow.SimEngine.Native;
using ElectroFlow.SimEngine.Services;

namespace ElectroFlow.Tests;

public class Phase3ArduinoCoSimTests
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
    public void NativeBridge_ExecutesCompiledGpioAndUartHex()
    {
        string sketch = """
void setup() {
  pinMode(13, OUTPUT);
  digitalWrite(13, HIGH);
  Serial.begin(9600);
  Serial.println("HELLO AVR");
}
void loop() {
  delay(5);
}
""";
        var res = BuiltinInoCompiler.Compile(sketch);
        Assert.True(res.Success, res.LogOutput);
        Assert.False(string.IsNullOrEmpty(res.IntelHexText));

        using var mcu = new NativeMcuInstance();
        Assert.True(mcu.LoadHexText(res.IntelHexText!, out string err), err);

        mcu.StepCycles(50_000); // ~3.1 ms @ 16 MHz
        byte ddrB = mcu.ReadDdr(0);
        byte portB = mcu.ReadPortEffective(0);
        string uart = mcu.ReadUartString();

        Assert.True((ddrB & (1 << 5)) != 0, "D13 (PB5) should be configured as OUTPUT");
        Assert.True((portB & (1 << 5)) != 0, "D13 (PB5) should be driven HIGH");
        Assert.Contains("HELLO AVR", uart);
    }

    [Fact]
    public void NativeBridge_ReadsAdcVoltageAndGeneratesHardwarePwm()
    {
        string sketch = """
void setup() {
  pinMode(9, OUTPUT);
  analogWrite(9, 128);
  Serial.begin(9600);
  int val = analogRead(A0);
  Serial.println(val);
}
void loop() {
  delay(1);
}
""";
        var res = BuiltinInoCompiler.Compile(sketch);
        Assert.True(res.Success, res.LogOutput);

        using var mcu = new NativeMcuInstance();
        Assert.True(mcu.LoadHexText(res.IntelHexText!, out string err), err);
        mcu.SetAdcVoltage(0, 2.5); // Half of 5V => ~512

        // Run past setup()
        mcu.StepCycles(80_000);
        string uart = mcu.ReadUartString().Trim();
        Assert.True(int.TryParse(uart, out int adcCode), $"Expected integer ADC value, got '{uart}'");
        Assert.InRange(adcCode, 505, 520);

        // Measure Timer1 OC1A PWM duty on D9 over one full period (~1.02 ms = ~16,384 cycles)
        double dutySum = 0;
        for (int i = 0; i < 20; i++)
        {
            mcu.StepCycles(1600);
            dutySum += mcu.GetPinDuty(9);
        }
        double avgDuty = dutySum / 20.0;
        Assert.InRange(avgDuty, 0.38, 0.62);
    }

    [Fact]
    public void BlinkSketchCoSimulation_DrivesExternal220OhmAndRedLedWithRealisticCurrent()
    {
        string blinkSketch = """
void setup() {
  pinMode(13, OUTPUT);
}
void loop() {
  digitalWrite(13, HIGH);
  delay(20);
  digitalWrite(13, LOW);
  delay(20);
}
""";
        var compile = BuiltinInoCompiler.Compile(blinkSketch);
        Assert.True(compile.Success, compile.LogOutput);

        var doc = new SchematicDocument { Title = "Blink Integration" };
        var uno = ComponentCatalog.Create("arduino_uno", "U1", 40, 120);
        uno.SetString(ComponentPropertyKeys.SketchCode, blinkSketch);
        var r1 = ComponentCatalog.Create("resistor", "R1", 460, 100);
        r1.SetDouble(ComponentPropertyKeys.ResistanceOhms, 220.0);
        var led = ComponentCatalog.Create("led_red", "D1", 600, 90);
        var gnd = ComponentCatalog.Create("ground", "GND1", 660, 280);
        doc.Components.AddRange([uno, r1, led, gnd]);

        // U1.D13=(120,140) -> R1.1=(460,120)
        // R1.2=(560,120) -> D1.A=(600,120)
        // D1.K=(680,120) -> GND=(680,280)
        // U1.GND_1=(180,340) -> GND=(680,280)
        WirePins(doc, uno, "D13", r1, "1", horizontalFirst: false);
        WirePins(doc, r1, "2", led, "A", horizontalFirst: true);
        WirePins(doc, led, "K", gnd, "GND", horizontalFirst: true);
        WirePins(doc, uno, "GND_1", gnd, "GND", horizontalFirst: false);

        using var mcuHost = new McuCoSimulationHost();
        using var sim = new SimulationService { SpeedMultiplier = 2.0 };
        sim.AttachMcuHost(mcuHost);
        sim.SetDocument(doc, resetBurnoutAndTime: true);
        sim.Start();

        bool sawHighCurrent = false;
        bool sawLowOff = false;
        double observedHighMa = 0;

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(4);
        while (DateTime.UtcNow < deadline && (!sawHighCurrent || !sawLowOff))
        {
            var snap = sim.LatestSnapshot;
            if (snap.States.TryGetValue(led.Id, out var ledState) &&
                snap.States.TryGetValue(uno.Id, out var unoState))
            {
                if (unoState.Pin13LedOn && ledState.CurrentAmps > 0.010 && ledState.Brightness > 0.4)
                {
                    sawHighCurrent = true;
                    observedHighMa = Math.Max(observedHighMa, ledState.CurrentAmps * 1000.0);
                }
                else if (sawHighCurrent && !unoState.Pin13LedOn && ledState.CurrentAmps < 0.0005)
                {
                    sawLowOff = true;
                }
            }
            Thread.Sleep(5);
        }

        sim.Pause();
        Assert.Null(sim.LatestSnapshot.FaultMessage);
        Assert.True(sawHighCurrent, "Expected compiled Blink sketch to drive D13 HIGH and illuminate D1.");
        Assert.InRange(observedHighMa, 10.0, 16.0); // (5.0 - 1.85) / (220 + 40) ~= 12.1 mA
        Assert.True(sawLowOff, "Expected compiled Blink sketch to toggle D13 LOW after 20 ms delay.");
    }

    [Fact]
    public void ServoAndLcdCoSimulation_RotateHornAndDisplayText()
    {
        string sketch = """
#include <Servo.h>
#include <LiquidCrystal.h>
Servo s;
LiquidCrystal lcd(12, 11, 5, 4, 3, 2);
void setup() {
  s.attach(9);
  s.write(180);
  lcd.begin(16, 2);
  lcd.setCursor(0, 0);
  lcd.print("ElectroFlow");
  lcd.setCursor(0, 1);
  lcd.print("Angle: 180");
}
void loop() {
  delay(10);
}
""";
        var res = BuiltinInoCompiler.Compile(sketch);
        Assert.True(res.Success, res.LogOutput);

        var doc = new SchematicDocument();
        var uno = ComponentCatalog.Create("arduino_uno", "U1", 40, 340);
        uno.SetString(ComponentPropertyKeys.SketchCode, sketch);
        var servo = ComponentCatalog.Create("servo_sg90", "M1", 600, 260);
        var lcd = ComponentCatalog.Create("lcd_16x2", "LCD1", 100, 20);
        var gnd = ComponentCatalog.Create("ground", "GND1", 80, 640);
        doc.Components.AddRange([uno, servo, lcd, gnd]);

        void ChannelWire(ElectronicComponent a, string pinA, ElectronicComponent b, string pinB, double busY)
        {
            var p1 = a.TryGetPinWorldPosition(pinA)!.Value;
            var p2 = b.TryGetPinWorldPosition(pinB)!.Value;
            doc.Wires.Add(new Wire
            {
                StartPin = new PinRef(a.Id, pinA),
                EndPin = new PinRef(b.Id, pinB),
                Points = OrthogonalRouter.SimplifyCollinear([p1, new(p1.X, busY), new(p2.X, busY), p2])
            });
        }

        ChannelWire(uno, "GND_1", gnd, "GND", 610);
        ChannelWire(uno, "GND_2", servo, "GND", 620);
        ChannelWire(uno, "5V", servo, "VCC", 590);
        ChannelWire(uno, "D9", servo, "PWM", 250);

        // Route uno top pins to LCD top pins around left (X=20) or right (X=480) of LCD (X=100..440)
        // Use distinct top lanes Y = -10, -20, ... and side lanes X = 0, -10, ...
        var lcdMap = new (string UnoPin, string LcdPin, int Lane)[]
        {
            ("D12", "RS", 1),
            ("D11", "E", 2),
            ("D5", "D4", 3),
            ("D4", "D5", 4),
            ("D3", "D6", 5),
            ("D2", "D7", 6),
        };
        foreach (var (uPin, lPin, lane) in lcdMap)
        {
            var p1 = uno.TryGetPinWorldPosition(uPin)!.Value;
            var p2 = lcd.TryGetPinWorldPosition(lPin)!.Value;
            double midY = 340 - lane * 10;
            double sideX = 500 + lane * 10;
            double topY = -lane * 10;
            doc.Wires.Add(new Wire
            {
                StartPin = new PinRef(uno.Id, uPin),
                EndPin = new PinRef(lcd.Id, lPin),
                Points = OrthogonalRouter.SimplifyCollinear([
                    p1, new(p1.X, midY), new(sideX, midY), new(sideX, topY), new(p2.X, topY), p2
                ])
            });
        }
        // LCD Power (5V -> VDD/A, GND -> VSS/K) around left side (X = 20, 10)
        var p5v = uno.TryGetPinWorldPosition("5V")!.Value;
        var pVdd = lcd.TryGetPinWorldPosition("VDD")!.Value;
        var pA = lcd.TryGetPinWorldPosition("A")!.Value;
        doc.Wires.Add(new Wire
        {
            StartPin = new PinRef(uno.Id, "5V"),
            EndPin = new PinRef(lcd.Id, "VDD"),
            Points = [p5v, new(p5v.X, 600), new(20, 600), new(20, -70), new(pVdd.X, -70), pVdd]
        });
        doc.Wires.Add(new Wire
        {
            StartPin = new PinRef(lcd.Id, "VDD"),
            EndPin = new PinRef(lcd.Id, "A"),
            Points = [pVdd, new(pVdd.X, -80), new(pA.X, -80), pA]
        });
        var pGndTop = uno.TryGetPinWorldPosition("GND_TOP")!.Value;
        var pVss = lcd.TryGetPinWorldPosition("VSS")!.Value;
        var pK = lcd.TryGetPinWorldPosition("K")!.Value;
        doc.Wires.Add(new Wire
        {
            StartPin = new PinRef(uno.Id, "GND_TOP"),
            EndPin = new PinRef(lcd.Id, "VSS"),
            Points = [pGndTop, new(pGndTop.X, 340), new(10, 340), new(10, -90), new(pVss.X, -90), pVss]
        });
        doc.Wires.Add(new Wire
        {
            StartPin = new PinRef(lcd.Id, "VSS"),
            EndPin = new PinRef(lcd.Id, "K"),
            Points = [pVss, new(pVss.X, -100), new(pK.X, -100), pK]
        });

        using var mcuHost = new McuCoSimulationHost();
        using var sim = new SimulationService { SpeedMultiplier = 4.0 };
        sim.AttachMcuHost(mcuHost);
        sim.SetDocument(doc, resetBurnoutAndTime: true);
        sim.Start();

        bool lcdOk = false;
        bool servoOk = false;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline && (!lcdOk || !servoOk))
        {
            var snap = sim.LatestSnapshot;
            if (snap.States.TryGetValue(lcd.Id, out var lcdState) && lcdState.LcdLines is { Count: >= 2 })
            {
                if (lcdState.LcdLines[0].StartsWith("ElectroFlow", StringComparison.Ordinal) &&
                    lcdState.LcdLines[1].StartsWith("Angle: 180", StringComparison.Ordinal))
                {
                    lcdOk = true;
                }
            }
            if (snap.States.TryGetValue(servo.Id, out var servoState) && servoState.ServoAngleDeg > 140.0)
            {
                servoOk = true;
            }
            Thread.Sleep(10);
        }

        sim.Pause();
        Assert.True(lcdOk, "Expected HD44780 LCD to decode 'ElectroFlow' / 'Angle: 180' via 4-bit AVR GPIO.");
        Assert.True(servoOk, "Expected SG90 Servo to rotate toward 180 deg from Timer1 ISR PWM pulses.");
    }
}
