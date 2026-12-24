using ElectroFlow.Core.Catalog;
using ElectroFlow.Core.Models;
using ElectroFlow.Core.Persistence;
using ElectroFlow.SimEngine.Services;

namespace ElectroFlow.Tests;

public class ImportedDeviceBehaviorTests
{
    // Existing circuits carry the old passive property. Exercise the fallback
    // using explicit pin references, without touching any installed libraries.
    private static ElectronicComponent Legacy(string type, params string[] pins)
    {
        var part = new ElectronicComponent { TypeId = type, X = 600, Width = 200, Height = 100 };
        part.SetString(ComponentPropertyKeys.SimBehavior, "ic_passthrough");
        foreach (var pin in pins)
            part.Pins.Add(new PinDefinition
            {
                Name = pin, LocalX = 20 * part.Pins.Count, LocalY = 20,
                Kind = pin == "GND" ? PinKind.Ground : pin == "VCC" ? PinKind.Power : PinKind.Passive
            });
        return part;
    }

    private static void Connect(SchematicDocument doc, ElectronicComponent a, string pa, ElectronicComponent b, string pb)
        => doc.Wires.Add(new Wire { StartPin = new(a.Id, pa), EndPin = new(b.Id, pb) });

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 0)]
    [InlineData(6, 4)]
    [InlineData(7, 5)]
    [InlineData(9, 5)]
    [InlineData(12, 5)]
    public void LoadedRegulator(double input, double expected)
    {
        var source = ComponentCatalog.Create("dc_source", "V1", 0, 0);
        var ground = ComponentCatalog.Create("ground", "G1", 100, 100);
        var load = ComponentCatalog.Create("resistor", "R1", 300, 0);
        var regulator = Legacy("prot_lm7805_to220", "VI", "GND", "VO");
        var doc = new SchematicDocument();
        doc.Components.AddRange([source, ground, load, regulator]);
        source.SetDouble(ComponentPropertyKeys.VoltageVolts, input);
        load.SetDouble(ComponentPropertyKeys.ResistanceOhms, 100);
        Connect(doc, source, "POS", regulator, "VI");
        Connect(doc, source, "NEG", ground, "GND");
        Connect(doc, ground, "GND", regulator, "GND");
        Connect(doc, load, "1", regulator, "VO");
        Connect(doc, load, "2", ground, "GND");
        using var service = new SimulationService();
        var result = service.EvaluateDcSnapshot(doc);
        Assert.Null(result.FaultMessage);
        Assert.InRange(result.PinVoltages[$"{regulator.Id}:VO"], expected - .01, expected + .01);
        Assert.InRange(result.ComponentCurrents[source.Id], expected / 100 - .001, expected / 100 + .001);
    }

    private static string Run(ElectronicComponent sensor, string sketch, bool powered, bool connected)
    {
        var uno = ComponentCatalog.Create("arduino_uno", "U1", 0, 0);
        uno.SetString(ComponentPropertyKeys.SketchCode, sketch);
        var doc = new SchematicDocument();
        doc.Components.AddRange([uno, sensor]);
        if (powered) Connect(doc, uno, "5V", sensor, "VCC");
        Connect(doc, uno, "GND_TOP", sensor, "GND");
        if (sensor.TypeId == "prot_hdc1080")
        {
            Connect(doc, uno, "A4", sensor, "SDA");
            if (connected) Connect(doc, uno, "A5", sensor, "SCL");
        }
        else
        {
            var pullup = ComponentCatalog.Create("resistor", "R1", 900, 0);
            pullup.SetDouble(ComponentPropertyKeys.ResistanceOhms, 10000);
            doc.Components.Add(pullup);
            Connect(doc, pullup, "1", uno, "5V");
            Connect(doc, pullup, "2", uno, "D7");
            if (connected) Connect(doc, uno, "D7", sensor, "DATA");
        }
        using var host = new McuCoSimulationHost();
        using var service = new SimulationService();
        service.AttachMcuHost(host);
        service.SetDocument(SchematicSerializer.Deserialize(SchematicSerializer.Serialize(doc)), true);
        string output = "";
        service.UartOutputReceived += text => output += text;
        service.Start();
        try
        {
            Assert.True(SpinWait.SpinUntil(() => service.LatestSnapshot.SimTimeSeconds > .06, TimeSpan.FromSeconds(10)));
        }
        finally { service.Pause(); }
        return output.Replace("\r", "").Trim();
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void Dht22SignedTenthsAndChecksum(bool powered, bool connected)
    {
        var sensor = Legacy("prot_dht22_sensor", "GND", "NC", "DATA", "VCC");
        sensor.SetDouble(Dht11Settings.TemperatureKey, -5.3);
        sensor.SetDouble(Dht11Settings.HumidityKey, 65.4);
        var actual = Run(sensor, """
            void setup() {
                Serial.begin(9600);
                pinMode(7, OUTPUT);
                digitalWrite(7, LOW);
                delay(2);
                digitalWrite(7, HIGH);
                delayMicroseconds(40);
                pinMode(7, INPUT_PULLUP);
                unsigned long t = micros();
                while (digitalRead(7) == HIGH) {
                    if (micros() - t > 100) { Serial.println("timeout"); return; }
                }
                while (digitalRead(7) == LOW) {}
                while (digitalRead(7) == HIGH) {}
                byte frame[5] = {0};
                for (int i = 0; i < 40; i++) {
                    while (digitalRead(7) == LOW) {}
                    t = micros();
                    while (digitalRead(7) == HIGH) {}
                    if (micros() - t > 40) { frame[i/8] |= (1 << (7 - i%8)); }
                }
                for (int j = 0; j < 5; j++) { Serial.println(frame[j]); }
            }
            void loop() {}
            """, powered, connected);
        Assert.Equal(powered && connected ? "2\n142\n128\n53\n69" : "timeout", actual);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void Hdc1080TransactionAndConversion(bool powered, bool connected)
    {
        var sensor = Legacy("prot_hdc1080", "SDA", "GND", "NC", "NC_2", "VCC", "SCL", "DAP");
        sensor.SetDouble(Dht11Settings.TemperatureKey, 42.5);
        sensor.SetDouble(Dht11Settings.HumidityKey, 50);
        var actual = Run(sensor, """
            #include <Wire.h>
            void setup() {
                Serial.begin(9600);
                Wire.begin();
                Wire.beginTransmission(0x40);
                Wire.write(0xFF);
                if (Wire.endTransmission() != 0) { Serial.println("NACK"); return; }
                Wire.requestFrom(0x40, 2);
                Serial.println(Wire.read());
                Serial.println(Wire.read());
                Wire.beginTransmission(0x40);
                Wire.write(0);
                Wire.endTransmission();
                Serial.println(Wire.requestFrom(0x40, 4));
                delay(20);
                Serial.println(Wire.requestFrom(0x40, 4));
                while (Wire.available()) { Serial.println(Wire.read()); }
                Serial.println(Wire.read());
            }
            void loop() {}
            """, powered, connected);
        Assert.Equal(powered && connected ? "16\n80\n0\n4\n128\n0\n128\n0\n-1" : "NACK", actual);
    }
}
