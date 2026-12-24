using System.Diagnostics;
using ElectroFlow.Core.Geometry;
using ElectroFlow.Core.Models;
using ElectroFlow.SimEngine.Models;
using ElectroFlow.SimEngine.Spice;
using SpiceSharp;
using SpiceSharp.Simulations;

namespace ElectroFlow.SimEngine.Services;

public interface IMcuCoSimulationHost : IDisposable
{
    void InitializeForDocument(SchematicDocument document);
    void RefreshSensorConnections(SchematicDocument document, IReadOnlyDictionary<string, string> pinToNet);
    void Reset();
    bool StepSlice(
        double sliceSeconds,
        IReadOnlyDictionary<string, double> pinVoltages,
        out bool directionChanged);
    double GetPinOutputVoltage(string componentId, int arduinoPin);
    bool IsPinOutput(string componentId, int arduinoPin);
    bool IsPinPullup(string componentId, int arduinoPin);
    void PopulateArduinoRuntimeState(
        string componentId,
        ref ComponentRuntimeState state);
    void ProcessDecodedPeripherals(
        SchematicDocument document,
        IReadOnlyDictionary<string, string> pinToNet,
        IReadOnlyDictionary<string, double> netVoltages,
        double simTimeSeconds,
        Dictionary<string, ComponentRuntimeState> states);
    string DrainUartOutput();
    void EnqueueUartInput(string text);
}

public sealed class SimulationService : IDisposable
{
    public const double CoSimSliceSeconds = 100e-6; // 100 us = 1,600 cycles @ 16 MHz
    private const double RollingTransientStopSeconds = 60.0;

    private readonly object _sync = new();
    private readonly HashSet<string> _burnedOutIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> _lastCapVoltages = new(StringComparer.Ordinal);

    private SchematicDocument _document = new();
    private SimSnapshot _latestSnapshot = SimSnapshot.Empty;
    private IMcuCoSimulationHost? _mcuHost;

    private CancellationTokenSource? _runCts;
    private Thread? _simThread;
    private volatile bool _isRunning;
    private volatile bool _circuitDirty = true;
    private volatile bool _resetRequested;
    private double _speedMultiplier = 1.0;
    private double _simTimeSeconds;
    private long _frameSequence;

    public bool IsRunning => _isRunning;
    public double SpeedMultiplier
    {
        get => _speedMultiplier;
        set => _speedMultiplier = Math.Clamp(value, 0.05, 5.0);
    }

    public SimSnapshot LatestSnapshot => Volatile.Read(ref _latestSnapshot);

    public event Action<SimSnapshot>? SnapshotPublished;
    public event Action<ScopeSampleBatch>? ScopeSamplesPublished;
    public event Action<string>? UartOutputReceived;

    public void AttachMcuHost(IMcuCoSimulationHost? mcuHost)
    {
        lock (_sync)
        {
            _mcuHost = mcuHost;
            _circuitDirty = true;
        }
    }

    public void SetDocument(SchematicDocument document, bool resetBurnoutAndTime = false)
    {
        lock (_sync)
        {
            _document = document ?? new SchematicDocument();
            if (resetBurnoutAndTime)
            {
                _burnedOutIds.Clear();
                _lastCapVoltages.Clear();
                _simTimeSeconds = 0.0;
                _frameSequence = 0;
                _mcuHost?.InitializeForDocument(_document);
            }
            _circuitDirty = true;
        }

        if (!_isRunning)
            PublishSnapshot(EvaluateOperatingPointInternal(resetBurnoutAndTime ? 0.0 : _simTimeSeconds, isRunning: false));
    }

    public void NotifyTopologyOrValueChanged()
    {
        _circuitDirty = true;
        if (!_isRunning)
            PublishSnapshot(EvaluateOperatingPointInternal(_simTimeSeconds, isRunning: false));
    }

    public void NotifyInteractiveControlChanged()
    {
        // Potentiometers alter resistance values so circuit rebuild is triggered;
        // Toggle/Push switches use dynamic VoltageSwitch control sources in-place during transient.
        _circuitDirty = true;
        if (!_isRunning)
            PublishSnapshot(EvaluateOperatingPointInternal(_simTimeSeconds, isRunning: false));
    }

    public void Start()
    {
        if (_isRunning) return;

        lock (_sync)
        {
            _isRunning = true;
            _circuitDirty = true;
            _mcuHost?.InitializeForDocument(_document);
            _runCts = new CancellationTokenSource();
            var ct = _runCts.Token;
            _simThread = new Thread(() => RunSimulationLoop(ct))
            {
                IsBackground = true,
                Name = "ElectroFlow.SimEngine"
            };
            _simThread.Start();
        }
    }

    public void Pause()
    {
        CancellationTokenSource? cts;
        Thread? thread;
        lock (_sync)
        {
            if (!_isRunning) return;
            _isRunning = false;
            cts = _runCts;
            thread = _simThread;
            _runCts = null;
            _simThread = null;
        }

        cts?.Cancel();
        thread?.Join(500);
        cts?.Dispose();

        var snap = LatestSnapshot;
        PublishSnapshot(new SimSnapshot
        {
            FrameSequence = snap.FrameSequence,
            SimTimeSeconds = snap.SimTimeSeconds,
            IsRunning = false,
            NetVoltages = snap.NetVoltages,
            ComponentCurrents = snap.ComponentCurrents,
            PinVoltages = snap.PinVoltages,
            PinCurrents = snap.PinCurrents,
            WireCurrents = snap.WireCurrents,
            PinToNetMap = snap.PinToNetMap,
            WireToNetMap = snap.WireToNetMap,
            States = snap.States,
            FaultMessage = snap.FaultMessage
        });
    }

    public void Reset()
    {
        bool wasRunning = _isRunning;
        if (wasRunning) Pause();

        lock (_sync)
        {
            _burnedOutIds.Clear();
            _lastCapVoltages.Clear();
            _simTimeSeconds = 0.0;
            _frameSequence = 0;
            _resetRequested = true;
            _circuitDirty = true;
            _mcuHost?.Reset();
        }

        PublishSnapshot(EvaluateOperatingPointInternal(0.0, isRunning: false));
        if (wasRunning) Start();
    }

    public SimSnapshot StepOnce()
    {
        if (_isRunning) Pause();
        var preSnap = EvaluateOperatingPointInternal(_simTimeSeconds, isRunning: false);
        _mcuHost?.StepSlice(CoSimSliceSeconds, preSnap.PinVoltages, out _);
        _simTimeSeconds += CoSimSliceSeconds;
        var snap = EvaluateOperatingPointInternal(_simTimeSeconds, isRunning: false);
        string? uart = _mcuHost?.DrainUartOutput();
        if (!string.IsNullOrEmpty(uart))
            UartOutputReceived?.Invoke(uart);
        PublishSnapshot(snap);
        return snap;
    }

    /// <summary>
    /// Deterministic synchronous DC evaluation used for step mode and automated physics tests.
    /// </summary>
    public SimSnapshot EvaluateDcSnapshot(SchematicDocument doc, bool preserveBurnout = true)
    {
        lock (_sync)
        {
            _document = doc;
            if (!preserveBurnout) _burnedOutIds.Clear();
            return EvaluateOperatingPointInternal(_simTimeSeconds, isRunning: false);
        }
    }

    private SimSnapshot EvaluateOperatingPointInternal(double simTime, bool isRunning)
    {
        SchematicDocument doc;
        IMcuCoSimulationHost? mcu;
        lock (_sync)
        {
            doc = _document;
            mcu = _mcuHost;
        }

        if (doc.Components.Count == 0)
            return new SimSnapshot { SimTimeSeconds = simTime, IsRunning = isRunning };

        try
        {
            var build = CircuitBuilder.Build(
                doc,
                _burnedOutIds,
                _lastCapVoltages,
                mcu is null ? null : mcu.GetPinOutputVoltage,
                mcu is null ? null : mcu.IsPinOutput,
                mcu is null ? null : mcu.IsPinPullup);

            mcu?.RefreshSensorConnections(doc, build.Netlist.PinToNet);
            var op = new OP("op");
            var exporters = CreateExporters(op, build);
            SimSnapshot? snap = null;
            foreach (int exportType in op.Run(build.Circuit, OP.ExportOperatingPoint))
            {
                if (exportType == OP.ExportOperatingPoint)
                    snap = ExtractSnapshot(doc, build, exporters, simTime, isRunning, mcu, out _);
            }

            return snap ?? new SimSnapshot { SimTimeSeconds = simTime, IsRunning = isRunning };
        }
        catch (Exception ex)
        {
            return new SimSnapshot
            {
                FrameSequence = Interlocked.Increment(ref _frameSequence),
                SimTimeSeconds = simTime,
                IsRunning = isRunning,
                FaultMessage = $"SPICE solver notice: {ex.Message}"
            };
        }
    }

    private void RunSimulationLoop(CancellationToken ct)
    {
        var wallClock = Stopwatch.StartNew();
        double lastWallSec = wallClock.Elapsed.TotalSeconds;
        double simTimeBudget = 0.0;

        CircuitBuildResult? build = null;
        Transient? tran = null;
        IEnumerator<int>? enumerator = null;
        SimulationExporters? exporters = null;
        bool useIcOnRebuild = false;
        int consecutiveSolverFaults = 0;

        var scopeBuffer = new Dictionary<int, List<double>>();
        double batchStartTime = _simTimeSeconds;

        double localBaseTime = 0.0;

        void DisposeRunner()
        {
            enumerator?.Dispose();
            enumerator = null;
            tran = null;
            exporters = null;
        }

        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (_circuitDirty || enumerator is null || build is null || tran is null || exporters is null)
                {
                    DisposeRunner();

                    SchematicDocument docSnapshot;
                    IMcuCoSimulationHost? mcu;
                    lock (_sync)
                    {
                        docSnapshot = _document.Clone();
                        mcu = _mcuHost;
                        _circuitDirty = false;
                        if (_resetRequested)
                        {
                            _simTimeSeconds = 0.0;
                            _resetRequested = false;
                            useIcOnRebuild = false;
                            consecutiveSolverFaults = 0;
                        }
                    }

                    if (docSnapshot.Components.Count == 0)
                    {
                        PublishSnapshot(new SimSnapshot { SimTimeSeconds = _simTimeSeconds, IsRunning = true });
                        Thread.Sleep(16);
                        continue;
                    }

                    try
                    {
                        build = CircuitBuilder.Build(
                            docSnapshot,
                            _burnedOutIds,
                            useIcOnRebuild ? _lastCapVoltages : null,
                            mcu is null ? null : mcu.GetPinOutputVoltage,
                            mcu is null ? null : mcu.IsPinOutput,
                            mcu is null ? null : mcu.IsPinPullup);

                        // Keep MaxStep bounded to CoSimSliceSeconds so adaptive timesteps never balloon to hours
                        tran = new Transient("tran", CoSimSliceSeconds, RollingTransientStopSeconds, CoSimSliceSeconds);
                        if (docSnapshot.Components.Any(c => c.TypeId == "capacitor"))
                            tran.TimeParameters.UseIc = true;

                        mcu?.RefreshSensorConnections(docSnapshot, build.Netlist.PinToNet);
                        exporters = CreateExporters(tran, build);
                        enumerator = tran.Run(build.Circuit, Transient.ExportTransient).GetEnumerator();
                        useIcOnRebuild = true;
                        localBaseTime = 0.0;
                    }
                    catch (SpiceSharpException ex)
                    {
                        DisposeRunner();
                        consecutiveSolverFaults++;
                        if (consecutiveSolverFaults >= 3)
                        {
                            _isRunning = false;
                            PublishSnapshot(new SimSnapshot
                            {
                                FrameSequence = Interlocked.Increment(ref _frameSequence),
                                SimTimeSeconds = _simTimeSeconds,
                                IsRunning = false,
                                FaultMessage = $"SPICE solver notice: {ex.Message}"
                            });
                            break;
                        }
                        useIcOnRebuild = false;
                        _circuitDirty = true;
                        Thread.Sleep(4);
                        continue;
                    }
                }

                double nowWall = wallClock.Elapsed.TotalSeconds;
                double wallDt = Math.Clamp(nowWall - lastWallSec, 0.0, 0.04);
                lastWallSec = nowWall;

                simTimeBudget = Math.Min(simTimeBudget + wallDt * _speedMultiplier, 0.05);
                // Cap per-tick slices so UI snapshots stay responsive (~10 ms max simulated per tick)
                int maxSlicesThisTick = Math.Min(120, Math.Max(1, (int)(simTimeBudget / CoSimSliceSeconds)));
                if (simTimeBudget < CoSimSliceSeconds)
                {
                    Thread.Sleep(2);
                    continue;
                }

                SimSnapshot? lastSnap = null;
                scopeBuffer.Clear();
                batchStartTime = _simTimeSeconds;

                for (int s = 0; s < maxSlicesThisTick && !ct.IsCancellationRequested && !_circuitDirty; s++)
                {
                    double localTarget = localBaseTime + CoSimSliceSeconds;
                    bool stepped = false;
                    int safety = 0;
                    try
                    {
                        while (enumerator.MoveNext() && safety++ < 64)
                        {
                            stepped = true;
                            localBaseTime = tran.Time;
                            if (tran.Time >= localTarget - 1e-9)
                                break;
                        }
                    }
                    catch (SpiceSharpException ex)
                    {
                        DisposeRunner();
                        consecutiveSolverFaults++;
                        if (consecutiveSolverFaults >= 3)
                        {
                            _isRunning = false;
                            PublishSnapshot(new SimSnapshot
                            {
                                FrameSequence = Interlocked.Increment(ref _frameSequence),
                                SimTimeSeconds = _simTimeSeconds,
                                IsRunning = false,
                                FaultMessage = $"SPICE convergence notice: {ex.Message}"
                            });
                            return;
                        }
                        useIcOnRebuild = false;
                        _circuitDirty = true;
                        break;
                    }

                    if (!stepped || localBaseTime >= RollingTransientStopSeconds - CoSimSliceSeconds * 0.5)
                    {
                        _circuitDirty = true;
                        break;
                    }

                    consecutiveSolverFaults = 0;
                    _simTimeSeconds += CoSimSliceSeconds;
                    simTimeBudget -= CoSimSliceSeconds;

                    IMcuCoSimulationHost? mcu;
                    SchematicDocument liveDoc;
                    lock (_sync)
                    {
                        mcu = _mcuHost;
                        liveDoc = _document;
                    }

                    lastSnap = ExtractSnapshot(liveDoc, build, exporters, _simTimeSeconds, true, mcu, out bool burnedOutTriggered);

                    // Record probe channels for Virtual Oscilloscope
                    foreach (var probe in liveDoc.Probes)
                    {
                        double pv = ResolveProbeVoltage(probe, lastSnap);
                        if (!scopeBuffer.TryGetValue(probe.ChannelIndex, out var list))
                        {
                            list = [];
                            scopeBuffer[probe.ChannelIndex] = list;
                        }
                        list.Add(pv);
                    }

                    if (mcu is not null)
                    {
                        bool dirChanged = false;
                        mcu.StepSlice(CoSimSliceSeconds, lastSnap.PinVoltages, out dirChanged);
                        if (dirChanged)
                            _circuitDirty = true;
                    }

                    if (burnedOutTriggered)
                    {
                        _circuitDirty = true;
                        break;
                    }
                }

                if (lastSnap is not null)
                    PublishSnapshot(lastSnap);

                if (scopeBuffer.Count > 0)
                {
                    var dict = scopeBuffer.ToDictionary(k => k.Key, k => k.Value.ToArray());
                    ScopeSamplesPublished?.Invoke(new ScopeSampleBatch(batchStartTime, CoSimSliceSeconds, dict));
                }

                string? uart = _mcuHost?.DrainUartOutput();
                if (!string.IsNullOrEmpty(uart))
                    UartOutputReceived?.Invoke(uart);

                Thread.Sleep(2);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            PublishSnapshot(new SimSnapshot
            {
                FrameSequence = Interlocked.Increment(ref _frameSequence),
                SimTimeSeconds = _simTimeSeconds,
                IsRunning = false,
                FaultMessage = $"Simulation fault: {ex}"
            });
            _isRunning = false;
        }
        finally
        {
            DisposeRunner();
        }
    }

    private static double ResolveProbeVoltage(Probe probe, SimSnapshot snap)
    {
        if (probe.TargetKind == ProbeTargetKind.Pin &&
            snap.PinVoltages.TryGetValue(probe.TargetId, out double pv))
            return pv;

        if (probe.TargetKind == ProbeTargetKind.Wire &&
            snap.WireToNetMap.TryGetValue(probe.TargetId, out var net) &&
            snap.NetVoltages.TryGetValue(net, out double wv))
            return wv;

        return 0.0;
    }

    private sealed class SimulationExporters
    {
        public Dictionary<string, RealVoltageExport> NetVoltages { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, RealPropertyExport> ComponentCurrents { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, RealPropertyExport> PinCurrents { get; } = new(StringComparer.Ordinal);
    }

    private static SimulationExporters CreateExporters(IBiasingSimulation sim, CircuitBuildResult build)
    {
        var exporters = new SimulationExporters();

        foreach (var net in build.Netlist.Nets)
        {
            if (build.NetAliasMap.TryGetValue(net.Name, out var spiceNode) && spiceNode != "0")
                exporters.NetVoltages[net.Name] = new RealVoltageExport(sim, spiceNode);
        }

        foreach (var compInfo in build.BuiltComponents)
        {
            var c = compInfo.Component;
            if (compInfo.HasCustomCurrentEntity ||
                c.TypeId is "resistor" or "dc_source" or "capacitor" or "toggle_switch" or "push_button" or "potentiometer"
                or "led_red" or "led_green" or "led_blue" or "led_yellow" or "servo_sg90" or "lcd_16x2")
            {
                exporters.ComponentCurrents[c.Id] = new RealPropertyExport(sim, compInfo.PrimarySpiceEntityName, "i");
            }

            foreach (var kv in compInfo.PinSpiceEntities)
                exporters.PinCurrents[$"{c.Id}:{kv.Key}"] = new RealPropertyExport(sim, kv.Value, "i");
        }

        return exporters;
    }

    private SimSnapshot ExtractSnapshot(
        SchematicDocument doc,
        CircuitBuildResult build,
        SimulationExporters exporters,
        double simTime,
        bool isRunning,
        IMcuCoSimulationHost? mcu,
        out bool newlyBurnedOut)
    {
        newlyBurnedOut = false;

        var netVoltages = new Dictionary<string, double>(StringComparer.Ordinal) { ["Net_0"] = 0.0 };
        foreach (var net in build.Netlist.Nets)
        {
            if (build.NetAliasMap.TryGetValue(net.Name, out var spiceNode))
            {
                if (spiceNode == "0")
                    netVoltages[net.Name] = 0.0;
                else if (exporters.NetVoltages.TryGetValue(net.Name, out var exp))
                {
                    double v = SafeExport(exp);
                    netVoltages[net.Name] = v;
                }
            }
        }

        var pinVoltages = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var kv in build.Netlist.PinToNet)
        {
            netVoltages.TryGetValue(kv.Value, out double v);
            pinVoltages[kv.Key] = v;
        }

        var pinCurrents = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var compInfo in build.BuiltComponents)
        {
            var c = compInfo.Component;
            foreach (var kv in compInfo.PinSpiceEntities)
            {
                string pinKey = $"{c.Id}:{kv.Key}";
                if (exporters.PinCurrents.TryGetValue(pinKey, out var exp))
                {
                    double rawI = SafeExport(exp);
                    double sign = compInfo.PinSign.TryGetValue(kv.Key, out double s) ? s : 1.0;
                    pinCurrents[pinKey] = rawI * sign;
                }
            }
        }

        var compCurrents = new Dictionary<string, double>(StringComparer.Ordinal);
        var states = new Dictionary<string, ComponentRuntimeState>(StringComparer.Ordinal);
        string? faultMsg = null;

        foreach (var compInfo in build.BuiltComponents)
        {
            var c = compInfo.Component;
            double amps = exporters.ComponentCurrents.TryGetValue(c.Id, out var cExp) ? SafeExport(cExp) : 0.0;
            if (c.TypeId == "dc_source") amps = -amps; // Positive out of + terminal
            compCurrents[c.Id] = amps;

            if (c.TypeId == "capacitor")
            {
                pinVoltages.TryGetValue($"{c.Id}:POS", out double vp);
                pinVoltages.TryGetValue($"{c.Id}:NEG", out double vn);
                _lastCapVoltages[c.Id] = vp - vn;
            }
            else if (c.TypeId is "led_red" or "led_green" or "led_blue" or "led_yellow" ||
                     string.Equals(c.GetString(ComponentPropertyKeys.SimBehavior), "led", StringComparison.OrdinalIgnoreCase))
            {
                pinVoltages.TryGetValue($"{c.Id}:A", out double va);
                pinVoltages.TryGetValue($"{c.Id}:K", out double vk);
                double vd = va - vk;
                double maxAmps = c.GetDouble(ComponentPropertyKeys.MaxCurrentMa, 40.0) / 1000.0;

                bool burned = _burnedOutIds.Contains(c.Id);
                if (!burned && amps > maxAmps)
                {
                    burned = true;
                    _burnedOutIds.Add(c.Id);
                    newlyBurnedOut = true;
                    faultMsg = $"{c.Designator} burned out! Current {amps * 1000.0:0.1} mA exceeded {maxAmps * 1000.0:0} mA limit.";
                }
                else if (burned)
                {
                    faultMsg ??= $"{c.Designator} is burned out (Reset simulation to replace).";
                }

                double brightness = burned ? 0.0 : (amps > 0.0002 ? Math.Clamp(amps / 0.020, 0.05, 1.35) : 0.0);
                states[c.Id] = new ComponentRuntimeState(
                    CurrentAmps: amps,
                    VoltageDrop: vd,
                    PowerWatts: Math.Max(0, vd * amps),
                    Brightness: brightness,
                    IsBurnedOut: burned);
            }
            else if (c.TypeId == "arduino_uno")
            {
                var st = new ComponentRuntimeState(PowerLedOn: isRunning);
                mcu?.PopulateArduinoRuntimeState(c.Id, ref st);
                states[c.Id] = st;
            }
        }

        mcu?.ProcessDecodedPeripherals(doc, build.Netlist.PinToNet, netVoltages, simTime, states);

        var wireCurrents = EstimateWireBranchCurrents(doc, build, pinCurrents);

        return new SimSnapshot
        {
            FrameSequence = Interlocked.Increment(ref _frameSequence),
            SimTimeSeconds = simTime,
            IsRunning = isRunning,
            NetVoltages = netVoltages,
            ComponentCurrents = compCurrents,
            PinVoltages = pinVoltages,
            PinCurrents = pinCurrents,
            WireCurrents = wireCurrents,
            PinToNetMap = build.Netlist.PinToNet,
            WireToNetMap = build.Netlist.WireToNet,
            States = states,
            FaultMessage = faultMsg
        };
    }

    private static Dictionary<string, double> EstimateWireBranchCurrents(
        SchematicDocument doc,
        CircuitBuildResult build,
        IReadOnlyDictionary<string, double> pinCurrents)
    {
        var result = new Dictionary<string, double>(StringComparer.Ordinal);
        if (doc.Wires.Count == 0) return result;

        // Solve branch currents per net by aggregating net pin injections along connected wire graphs
        foreach (var net in build.Netlist.Nets)
        {
            if (net.ConnectedWireIds.Count == 0) continue;
            var netWires = doc.Wires.Where(w => net.ConnectedWireIds.Contains(w.Id)).ToList();
            if (netWires.Count == 0) continue;

            if (netWires.Count == 1)
            {
                var w = netWires[0];
                double iVal = 0;
                if (w.StartPin is not null && pinCurrents.TryGetValue(w.StartPin.Key, out double isPin))
                    iVal = -isPin; // Current flowing FROM startPin INTO wire
                else if (w.EndPin is not null && pinCurrents.TryGetValue(w.EndPin.Key, out double iePin))
                    iVal = iePin; // Current flowing FROM wire INTO endPin
                result[w.Id] = iVal;
                continue;
            }

            // Build vertex adjacency spanning forest per net for KCL branch currents
            var nodeInjections = new Dictionary<(int x, int y), double>();
            foreach (var pinRef in net.ConnectedPins)
            {
                var comp = doc.FindComponent(pinRef.ComponentId);
                var pos = comp?.TryGetPinWorldPosition(pinRef.PinName);
                if (pos is null) continue;
                var k = ((int)Math.Round(pos.Value.X), (int)Math.Round(pos.Value.Y));
                pinCurrents.TryGetValue(pinRef.Key, out double iIntoPin);
                nodeInjections[k] = nodeInjections.TryGetValue(k, out double cur) ? cur - iIntoPin : -iIntoPin;
            }

            var adj = new Dictionary<(int x, int y), List<(Wire wire, (int x, int y) other, double dirSign)>>();
            void AddEdge((int x, int y) u, (int x, int y) v, Wire wire, double sign)
            {
                if (!adj.TryGetValue(u, out var list)) { list = []; adj[u] = list; }
                list.Add((wire, v, sign));
            }

            foreach (var w in netWires)
            {
                if (w.Points.Count < 2) continue;
                var a = SnapKey(w.Points[0]);
                var b = SnapKey(w.Points[^1]);
                AddEdge(a, b, w, 1.0);
                AddEdge(b, a, w, -1.0);
            }

            var visitedNodes = new HashSet<(int x, int y)>();
            foreach (var root in adj.Keys)
            {
                if (visitedNodes.Contains(root)) continue;
                DfsKcl(root);
            }

            double DfsKcl((int x, int y) u)
            {
                visitedNodes.Add(u);
                double netSum = nodeInjections.TryGetValue(u, out double inj) ? inj : 0.0;

                if (adj.TryGetValue(u, out var edges))
                {
                    foreach (var (wire, v, sign) in edges)
                    {
                        if (visitedNodes.Contains(v)) continue;
                        double childSum = DfsKcl(v);
                        // Current leaves u toward v if netSum/childSum balances: flow from v->u is childSum
                        result[wire.Id] = -childSum * sign;
                        netSum += childSum;
                    }
                }
                return netSum;
            }
        }

        return result;

        static (int x, int y) SnapKey(Point2D p)
        {
            var s = LogicalGrid.Snap(p);
            return ((int)Math.Round(s.X), (int)Math.Round(s.Y));
        }
    }

    private static double SafeExport(Export<double> exporter)
    {
        try
        {
            double v = exporter.Value;
            return double.IsFinite(v) ? v : 0.0;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Export error: {ex.Message}");
            return 0.0;
        }
    }

    private void PublishSnapshot(SimSnapshot snapshot)
    {
        Interlocked.Exchange(ref _latestSnapshot, snapshot);
        SnapshotPublished?.Invoke(snapshot);
    }

    public void Dispose()
    {
        Pause();
        _mcuHost?.Dispose();
    }
}
