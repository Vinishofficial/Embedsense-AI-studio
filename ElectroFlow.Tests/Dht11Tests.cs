using ElectroFlow.App.Rendering;
using SkiaSharp;
using ElectroFlow.Core.Models;
using ElectroFlow.Core.Persistence;
using ElectroFlow.SimEngine.Arduino;
using ElectroFlow.SimEngine.Native;
using ElectroFlow.SimEngine.Services;

namespace ElectroFlow.Tests;

public class Dht11Tests
{
    [Fact]
    public void ClockAndByteArrayWorkAcrossMicrosecondWrap()
    {
        var result = BuiltinInoCompiler.Compile("""
            void setup() {
              Serial.begin(9600);
              byte values[2] = {1,0};
              int index = 1;
              values[index] |= (1 << 5);
              delay(65);
              unsigned long t = micros();
              delayMicroseconds(900);
              Serial.println(micros() - t);
              Serial.println(values[0] + values[1]);
            }
            void loop() {}
            """);
        Assert.True(result.Success);
        using var mcu = new NativeMcuInstance();
        Assert.True(mcu.LoadHexText(result.IntelHexText!, out _));
        mcu.StepCycles(1_200_000);
        var lines = mcu.ReadUartString().Trim().Split('\n');
        Assert.InRange(int.Parse(lines[0]), 895, 920);
        Assert.Equal("33", lines[1]);
    }

    [Theory]
    [InlineData(18, true, 37, 81)]
    [InlineData(2, true, 0, 0)]
    [InlineData(18, false, 0, 0)]
    public void SensorRespondsOnlyToValidStart(int lowMs, bool enabled, int temperature, int humidity)
    {
        var result = BuiltinInoCompiler.Compile($$"""
            void setup() {
                Serial.begin(9600);
                pinMode(7, OUTPUT);
                digitalWrite(7, LOW);
                delay({{lowMs}});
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
            """);
        Assert.True(result.Success);
        using var mcu = new NativeMcuInstance();
        Assert.True(mcu.LoadHexText(result.IntelHexText!, out _));
        mcu.WritePin(7, 1);
        if (enabled) mcu.SetDht11(7, temperature, humidity);
        mcu.StepCycles(500_000);
        Assert.Equal(temperature == 0 ? "timeout" : "81\n0\n37\n0\n118",
            mcu.ReadUartString().Trim().Replace("\r", ""));
    }

    [ExternalFixture("EMBEDSENSE_DHT_FIXTURE")]
    public void SavedCircuit()
    {
        var path = Environment.GetEnvironmentVariable("EMBEDSENSE_DHT_FIXTURE")!;
        var doc = SchematicSerializer.LoadFromFile(path);
        var sensor = Assert.Single(doc.Components, Dht11Settings.Matches);
        using var host = new McuCoSimulationHost();
        using var simulation = new SimulationService { SpeedMultiplier = 5 };
        simulation.AttachMcuHost(host);
        simulation.SetDocument(doc, true);
        string output = "";
        simulation.UartOutputReceived += text => output += text;
        string? reading;
        simulation.Start();
        try
        {
            Assert.True(SpinWait.SpinUntil(() => simulation.LatestSnapshot.SimTimeSeconds > 2.2, TimeSpan.FromSeconds(90)));
            reading = simulation.LatestSnapshot.States[sensor.Id].Dht11Display;
            sensor.SetDouble(Dht11Settings.TemperatureKey, 31);
            sensor.SetDouble(Dht11Settings.HumidityKey, 68);
            simulation.NotifyTopologyOrValueChanged();
            Assert.True(SpinWait.SpinUntil(() => simulation.LatestSnapshot.SimTimeSeconds > 4.3, TimeSpan.FromSeconds(90)));
        }
        finally { simulation.Pause(); }
        Assert.Contains("Humidity: 55%  Temperature: 24 C", output);
        Assert.Contains("Humidity: 68%  Temperature: 31 C", output);
        Assert.DoesNotContain("Error:", output);
        Assert.Equal("31°C  68% RH", simulation.LatestSnapshot.States[sensor.Id].Dht11Display);
        Assert.NotNull(reading);
        Assert.Equal("24°C  55% RH", reading);
        var registry = ComponentVisualRegistry.Shared;
        registry.PrepareEmbedded(sensor);
        using var bitmap = new SKBitmap(480, 720);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Transparent);
        canvas.Scale(3);
        var picture = registry.GetPicture(sensor);
        Assert.NotNull(picture);
        canvas.DrawPicture(picture);
        Assert.Equal(new SKColor(0, 64, 0), bitmap.GetPixel(240, 510));
        using var resources = new SkiaRenderResources();
        resources.DrawDht11Window(canvas, reading);
        Assert.Contains(Enumerable.Range(3 * 173, 30), y =>
            Enumerable.Range(3 * 43, 3 * 74).Any(x => bitmap.GetPixel(x, y).Green > 200));
        if (Environment.GetEnvironmentVariable("EMBEDSENSE_PREVIEW") is { } preview)
        {
            using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(preview, png.ToArray());
        }
    }
}
