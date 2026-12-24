using System.Collections.Concurrent;
using System.Text;
using ElectroFlow.Core.Models;
using ElectroFlow.Core.Netlist;
using ElectroFlow.SimEngine.Arduino;
using ElectroFlow.SimEngine.Models;
using ElectroFlow.SimEngine.Native;
using ElectroFlow.SimEngine.Peripherals;

namespace ElectroFlow.SimEngine.Services;

public sealed class McuCoSimulationHost : IMcuCoSimulationHost
{
    private const uint CyclesPer100UsSlice = 1600; // 16 MHz * 100 us

    private sealed class UnoRuntime
    {
        public Dictionary<int, (string Supply, string Ground, int Model, EnvironmentSample Sample)> Sensors { get; } = [];
        public required string ComponentId { get; init; }
        public required NativeMcuInstance Native { get; init; }
        public string LastFirmwareKey { get; set; } = "";
        public byte[] LastDdr { get; } = new byte[3];
        public double[] PinOutputVoltages { get; } = new double[20];
        public bool[] PinIsOutput { get; } = new bool[20];
        public bool[] PinIsPullup { get; } = new bool[20];
        public double TxLedHoldSec { get; set; }
        public double RxLedHoldSec { get; set; }
        public bool Pin13LedOn { get; set; }
        public byte[] LivePortShadow { get; } = new byte[3];
        public bool[] EventReplayLevels { get; } = new bool[20];
    }

    private readonly object _sync = new();
    private readonly Dictionary<string, UnoRuntime> _unos = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Hd44780LcdDecoder> _lcds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Sg90ServoDecoder> _servos = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _uartOutQueue = new();
    private readonly ConcurrentDictionary<string, string> _compiledSketchHexCache = new(StringComparer.Ordinal);

    private SchematicDocument _doc = new();
    private CompiledNetlist? _netlist;

    public void InitializeForDocument(SchematicDocument document)
    {
        lock (_sync)
        {
            _doc = document;
            _netlist = NetlistCompiler.Compile(document);

            var activeUnoIds = document.Components
                .Where(c => c.TypeId == "arduino_uno")
                .Select(c => c.Id)
                .ToHashSet(StringComparer.Ordinal);

            foreach (var oldId in _unos.Keys.Where(id => !activeUnoIds.Contains(id)).ToList())
            {
                _unos[oldId].Native.Dispose();
                _unos.Remove(oldId);
            }

            foreach (var comp in document.Components)
            {
                if (comp.TypeId == "arduino_uno")
                {
                    if (!_unos.TryGetValue(comp.Id, out var uno))
                    {
                        uno = new UnoRuntime
                        {
                            ComponentId = comp.Id,
                            Native = new NativeMcuInstance()
                        };
                        _unos[comp.Id] = uno;
                    }
                    EnsureFirmwareLoaded(comp, uno);
                    BindSensors(document, _netlist.PinToNet, comp, uno);
                }
                else if (comp.TypeId == "lcd_16x2")
                {
                    if (!_lcds.ContainsKey(comp.Id))
                        _lcds[comp.Id] = new Hd44780LcdDecoder();
                }
                else if (comp.TypeId == "servo_sg90")
                {
                    if (!_servos.ContainsKey(comp.Id))
                        _servos[comp.Id] = new Sg90ServoDecoder();
                }
            }
        }
    }

    public void RefreshSensorConnections(SchematicDocument document, IReadOnlyDictionary<string, string> pinToNet)
    {
        lock (_sync)
        {
            foreach (var comp in document.Components)
                if (_unos.TryGetValue(comp.Id, out var uno))
                    BindSensors(document, pinToNet, comp, uno);
        }
    }

    private static void BindSensors(SchematicDocument document, IReadOnlyDictionary<string, string> nets,
        ElectronicComponent comp, UnoRuntime uno)
    {
        // Direction changes also rebuild SPICE. Keep any in-flight frame on unchanged connections.
        var stale = uno.Sensors.Keys.ToHashSet();
        foreach (var sensor in document.Components)
        {
            var model = ImportedModels.Resolve(sensor);
            if (model == "hdc1080")
            {
                string? sda = nets.GetValueOrDefault($"{comp.Id}:A4");
                string? scl = nets.GetValueOrDefault($"{comp.Id}:A5");
                if (sda != null && scl != null && sda != scl &&
                    nets.GetValueOrDefault($"{sensor.Id}:SDA") == sda && nets.GetValueOrDefault($"{sensor.Id}:SCL") == scl)
                {
                    stale.Remove(-1);
                    uno.Sensors[-1] = ($"{sensor.Id}:VCC", $"{sensor.Id}:GND", 1080, EnvironmentSample.Read(sensor));
                }
                continue;
            }
            if (model is not ("dht11" or "dht22")) continue;
            if (!nets.TryGetValue($"{sensor.Id}:DATA", out var data)) continue;
            foreach (var pin in comp.Pins)
            {
                if (pin.ArduinoPinNumber is not int ap || nets.GetValueOrDefault($"{comp.Id}:{pin.Name}") != data) continue;
                string supply = $"{sensor.Id}:VCC";
                if (uno.Sensors.TryGetValue(ap, out var old) && old.Supply != supply)
                    uno.Native.SetDht11(ap, -1, 0);
                stale.Remove(ap);
                uno.Sensors[ap] = (supply, $"{sensor.Id}:GND", model == "dht22" ? 22 : 11, EnvironmentSample.Read(sensor));
            }
        }
        foreach (var pin in stale)
        {
            uno.Native.SetEnvironment(pin, 0, 0, 0);
            uno.Sensors.Remove(pin);
        }
    }

    public void UploadCompiledFirmware(string componentId, string? intelHexText, string? firmwarePath)
    {
        lock (_sync)
        {
            if (!_unos.TryGetValue(componentId, out var uno))
            {
                uno = new UnoRuntime
                {
                    ComponentId = componentId,
                    Native = new NativeMcuInstance()
                };
                _unos[componentId] = uno;
            }

            if (!string.IsNullOrEmpty(firmwarePath) && File.Exists(firmwarePath))
            {
                uno.Native.LoadFirmwareFile(firmwarePath, out _);
                uno.LastFirmwareKey = "file:" + firmwarePath;
            }
            else if (!string.IsNullOrEmpty(intelHexText))
            {
                uno.Native.LoadHexText(intelHexText, out _);
                uno.LastFirmwareKey = "hex:" + intelHexText.GetHashCode(StringComparison.Ordinal);
            }
            RefreshDdrAndPorts(uno);
        }
    }

    private void EnsureFirmwareLoaded(ElectronicComponent comp, UnoRuntime uno)
    {
        string fwPath = comp.GetString(ComponentPropertyKeys.FirmwarePath);
        if (!string.IsNullOrWhiteSpace(fwPath) && File.Exists(fwPath))
        {
            string key = "file:" + fwPath + ":" + File.GetLastWriteTimeUtc(fwPath).Ticks;
            if (!string.Equals(uno.LastFirmwareKey, key, StringComparison.Ordinal))
            {
                uno.Native.LoadFirmwareFile(fwPath, out _);
                uno.LastFirmwareKey = key;
            }
            RefreshDdrAndPorts(uno);
            return;
        }

        string sketch = comp.GetString(ComponentPropertyKeys.SketchCode);
        if (string.IsNullOrWhiteSpace(sketch)) return;

        string sketchKey = "sketch:" + sketch.GetHashCode(StringComparison.Ordinal);
        if (string.Equals(uno.LastFirmwareKey, sketchKey, StringComparison.Ordinal)) return;

        if (!_compiledSketchHexCache.TryGetValue(sketch, out var hex))
        {
            var res = BuiltinInoCompiler.Compile(sketch);
            if (res.Success && !string.IsNullOrEmpty(res.IntelHexText))
            {
                hex = res.IntelHexText;
                _compiledSketchHexCache[sketch] = hex;
            }
        }

        if (!string.IsNullOrEmpty(hex))
        {
            uno.Native.LoadHexText(hex, out _);
            uno.LastFirmwareKey = sketchKey;
            RefreshDdrAndPorts(uno);
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            foreach (var uno in _unos.Values)
            {
                uno.Native.Reset();
                uno.TxLedHoldSec = 0;
                uno.RxLedHoldSec = 0;
                uno.Pin13LedOn = false;
                Array.Clear(uno.PinOutputVoltages);
                Array.Clear(uno.EventReplayLevels);
                RefreshDdrAndPorts(uno);
            }
            foreach (var lcd in _lcds.Values) lcd.Reset();
            foreach (var servo in _servos.Values) servo.Reset();
            while (_uartOutQueue.TryDequeue(out _)) { }
        }
    }

    public bool StepSlice(double sliceSeconds, IReadOnlyDictionary<string, double> pinVoltages, out bool directionChanged)
    {
        directionChanged = false;
        lock (_sync)
        {
            if (_unos.Count == 0) return false;
            _netlist ??= NetlistCompiler.Compile(_doc);

            foreach (var comp in _doc.Components)
            {
                if (comp.TypeId != "arduino_uno" || !_unos.TryGetValue(comp.Id, out var uno)) continue;

                // 1. Feed external SPICE pin voltages & analog ADC channels back into MCU
                foreach (var pin in comp.Pins)
                {
                    if (pin.ArduinoPinNumber is null) continue;
                    int ap = pin.ArduinoPinNumber.Value;
                    string key = $"{comp.Id}:{pin.Name}";
                    pinVoltages.TryGetValue(key, out double v);

                    if (!uno.PinIsOutput[ap])
                        uno.Native.WritePin(ap, v > 2.2 ? 1 : 0);

                    if (ap >= 14 && ap <= 19)
                        uno.Native.SetAdcVoltage(ap - 14, v);
                }

                foreach (var (ap, link) in uno.Sensors)
                {
                    bool powered = pinVoltages.TryGetValue(link.Supply, out double vcc)
                        && pinVoltages.TryGetValue(link.Ground, out double gnd)
                        && vcc - gnd >= (link.Model == 1080 ? 2.7 : 3.0) && vcc - gnd <= 5.5;
                    uno.Native.SetEnvironment(ap, powered ? link.Model : 0, link.Sample.TemperatureTenths, link.Sample.HumidityTenths);
                }

                // 2. Step ATmega328P core 1,600 cycles (100 us @ 16 MHz)
                uno.Native.StepCycles(CyclesPer100UsSlice);

                // 3. Read output pin states & PWM duty cycles
                if (RefreshDdrAndPorts(uno))
                    directionChanged = true;

                // 4. Replay single-cycle pin transition events to Servos & LCDs connected to this Arduino
                var events = uno.Native.PollPinEvents();
                ProcessPinEventsForPeripherals(comp.Id, uno, events);

                // 5. Read UART TX bytes
                string tx = uno.Native.ReadUartString();
                if (!string.IsNullOrEmpty(tx))
                {
                    _uartOutQueue.Enqueue(tx);
                    uno.TxLedHoldSec = 0.045;
                }
                else
                {
                    uno.TxLedHoldSec = Math.Max(0.0, uno.TxLedHoldSec - sliceSeconds);
                }
                uno.RxLedHoldSec = Math.Max(0.0, uno.RxLedHoldSec - sliceSeconds);
            }

            foreach (var servo in _servos.Values)
                servo.AdvanceTime(sliceSeconds);

            return true;
        }
    }

    private bool RefreshDdrAndPorts(UnoRuntime uno)
    {
        byte ddrB = uno.Native.ReadDdr(0);
        byte ddrC = uno.Native.ReadDdr(1);
        byte ddrD = uno.Native.ReadDdr(2);

        bool changed = ddrB != uno.LastDdr[0] || ddrC != uno.LastDdr[1] || ddrD != uno.LastDdr[2];
        uno.LastDdr[0] = ddrB;
        uno.LastDdr[1] = ddrC;
        uno.LastDdr[2] = ddrD;

        byte portB = uno.Native.ReadPortLatch(0);
        byte portC = uno.Native.ReadPortLatch(1);
        byte portD = uno.Native.ReadPortLatch(2);
        uno.LivePortShadow[0] = portB;
        uno.LivePortShadow[1] = portC;
        uno.LivePortShadow[2] = portD;

        for (int ap = 0; ap < 20; ap++)
        {
            (byte ddr, byte port, int bit) = ap switch
            {
                <= 7 => (ddrD, portD, ap),
                <= 13 => (ddrB, portB, ap - 8),
                _ => (ddrC, portC, ap - 14)
            };

            bool isOut = ((ddr >> bit) & 1) != 0;
            bool latchHigh = ((port >> bit) & 1) != 0;
            uno.PinIsOutput[ap] = isOut;
            uno.PinIsPullup[ap] = !isOut && latchHigh;

            double duty = uno.Native.GetPinDuty(ap);
            // If pin switched smoothly within 100 us slice or is steady DC/PWM:
            // Preserve instantaneous crisp 0/5V transitions for slow waves (<= 2kHz) and duty average for fast PWM
            uno.PinOutputVoltages[ap] = isOut
                ? (duty is > 0.01 and < 0.99 ? 5.0 * duty : (latchHigh ? 5.0 : 0.0))
                : 0.0;
        }

        uno.Pin13LedOn = uno.PinIsOutput[13] && uno.PinOutputVoltages[13] > 1.2;
        return changed;
    }

    private void ProcessPinEventsForPeripherals(string unoId, UnoRuntime uno, ReadOnlySpan<EfPinEvent> events)
    {
        if (_netlist is null) return;

        // Build map from Arduino pin number -> net name
        var unoComp = _doc.FindComponent(unoId);
        if (unoComp is null) return;

        var netToArduinoPin = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var pin in unoComp.Pins)
        {
            if (pin.ArduinoPinNumber is int ap &&
                _netlist.PinToNet.TryGetValue($"{unoId}:{pin.Name}", out var netName))
            {
                netToArduinoPin[netName] = ap;
            }
        }

        // Update SG90 Servos from cycle-exact PWM edge transitions
        foreach (var servoComp in _doc.Components.Where(c => c.TypeId == "servo_sg90"))
        {
            if (!_servos.TryGetValue(servoComp.Id, out var servo)) continue;
            if (!_netlist.PinToNet.TryGetValue($"{servoComp.Id}:PWM", out var pwmNet)) continue;
            if (!netToArduinoPin.TryGetValue(pwmNet, out int pwmPin)) continue;

            for (int i = 0; i < events.Length; i++)
            {
                if (events[i].ArduinoPin == pwmPin)
                    servo.OnEdge(events[i].CycleOffset, events[i].Level != 0);
            }
        }

        // Replay all pin events once onto Uno's monotonic cycle-ordered level tracker while feeding LCDs
        var lcdDecoders = _doc.Components
            .Where(c => c.TypeId == "lcd_16x2" && _lcds.ContainsKey(c.Id))
            .Select(c =>
            {
                int GetPinFor(string lcdPinName)
                {
                    if (_netlist.PinToNet.TryGetValue($"{c.Id}:{lcdPinName}", out var net) &&
                        netToArduinoPin.TryGetValue(net, out int ap))
                        return ap;
                    return -1;
                }
                int[] dPins = [GetPinFor("D0"), GetPinFor("D1"), GetPinFor("D2"), GetPinFor("D3"),
                               GetPinFor("D4"), GetPinFor("D5"), GetPinFor("D6"), GetPinFor("D7")];
                bool hasLower = dPins[0] >= 0 || dPins[1] >= 0 || dPins[2] >= 0 || dPins[3] >= 0;
                return (Lcd: _lcds[c.Id], Rs: GetPinFor("RS"), Rw: GetPinFor("RW"), E: GetPinFor("E"), DPins: dPins, HasLower: hasLower);
            })
            .Where(x => x.Rs >= 0 && x.E >= 0)
            .ToList();

        for (int i = 0; i < events.Length; i++)
        {
            ref readonly var ev = ref events[i];
            if (ev.ArduinoPin < 20)
                uno.EventReplayLevels[ev.ArduinoPin] = ev.Level != 0;

            foreach (var l in lcdDecoders)
            {
                if (ev.ArduinoPin == l.E)
                {
                    bool rs = uno.EventReplayLevels[l.Rs];
                    bool rw = l.Rw >= 0 && uno.EventReplayLevels[l.Rw];
                    bool en = uno.EventReplayLevels[l.E];
                    byte data8 = 0;
                    for (int b = 0; b < 8; b++)
                    {
                        if (l.DPins[b] >= 0 && uno.EventReplayLevels[l.DPins[b]])
                            data8 |= (byte)(1 << b);
                    }
                    l.Lcd.SampleBus(rs, rw, en, data8, l.HasLower);
                }
            }
        }
    }

    public double GetPinOutputVoltage(string componentId, int arduinoPin)
    {
        if (arduinoPin is < 0 or >= 20) return 0.0;
        return _unos.TryGetValue(componentId, out var uno) ? uno.PinOutputVoltages[arduinoPin] : 0.0;
    }

    public bool IsPinOutput(string componentId, int arduinoPin)
    {
        if (arduinoPin is < 0 or >= 20) return false;
        return _unos.TryGetValue(componentId, out var uno) && uno.PinIsOutput[arduinoPin];
    }

    public bool IsPinPullup(string componentId, int arduinoPin)
    {
        if (arduinoPin is < 0 or >= 20) return false;
        return _unos.TryGetValue(componentId, out var uno) && uno.PinIsPullup[arduinoPin];
    }

    public void PopulateArduinoRuntimeState(string componentId, ref ComponentRuntimeState state)
    {
        if (!_unos.TryGetValue(componentId, out var uno)) return;
        state = state with
        {
            Pin13LedOn = uno.Pin13LedOn,
            TxLedOn = uno.TxLedHoldSec > 0.001,
            RxLedOn = uno.RxLedHoldSec > 0.001
        };
    }

    public void ProcessDecodedPeripherals(
        SchematicDocument document,
        IReadOnlyDictionary<string, string> pinToNet,
        IReadOnlyDictionary<string, double> netVoltages,
        double simTimeSeconds,
        Dictionary<string, ComponentRuntimeState> states)
    {
        foreach (var comp in document.Components)
        {
            if (ImportedModels.Resolve(comp) is "dht11" or "dht22")
            {
                double supply = GetNetV($"{comp.Id}:VCC") - GetNetV($"{comp.Id}:GND");
                if (supply is >= 3 and <= 5.5)
                    states[comp.Id] = new ComponentRuntimeState(Dht11Display: Dht11Settings.Matches(comp)
                        ? Dht11Settings.Read(comp).Display : EnvironmentSample.Read(comp).Display);
            }
            else if (comp.TypeId == "servo_sg90" && _servos.TryGetValue(comp.Id, out var servo))
            {
                double vcc = GetNetV($"{comp.Id}:VCC") - GetNetV($"{comp.Id}:GND");
                double angle = vcc > 2.5 ? servo.CurrentAngleDeg : 90.0;
                states[comp.Id] = new ComponentRuntimeState(ServoAngleDeg: angle);
            }
            else if (comp.TypeId == "lcd_16x2" && _lcds.TryGetValue(comp.Id, out var lcd))
            {
                double vdd = GetNetV($"{comp.Id}:VDD") - GetNetV($"{comp.Id}:VSS");
                double vbl = GetNetV($"{comp.Id}:A") - GetNetV($"{comp.Id}:K");
                bool powerOn = vdd > 2.5;
                bool blOn = powerOn && (vbl > 2.0 || !pinToNet.ContainsKey($"{comp.Id}:A"));
                states[comp.Id] = new ComponentRuntimeState(
                    LcdLines: powerOn ? lcd.GetLines() : ["                ", "                "],
                    LcdBacklightOn: blOn);
            }
        }

        double GetNetV(string pinKey)
        {
            if (pinToNet.TryGetValue(pinKey, out var net) && netVoltages.TryGetValue(net, out double v))
                return v;
            return 0.0;
        }
    }

    public string DrainUartOutput()
    {
        if (_uartOutQueue.IsEmpty) return "";
        var sb = new StringBuilder();
        while (_uartOutQueue.TryDequeue(out var chunk))
            sb.Append(chunk);
        return sb.ToString();
    }

    public void EnqueueUartInput(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        lock (_sync)
        {
            foreach (var uno in _unos.Values)
            {
                uno.Native.WriteUart(text);
                uno.RxLedHoldSec = 0.045;
            }
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            foreach (var uno in _unos.Values)
                uno.Native.Dispose();
            _unos.Clear();
        }
    }
}
