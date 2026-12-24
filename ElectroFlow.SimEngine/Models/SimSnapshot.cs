namespace ElectroFlow.SimEngine.Models;

public sealed record ComponentRuntimeState(
    double CurrentAmps = 0.0,
    double VoltageDrop = 0.0,
    double PowerWatts = 0.0,
    double Brightness = 0.0,
    bool IsBurnedOut = false,
    double ServoAngleDeg = 90.0,
    bool PowerLedOn = false,
    bool Pin13LedOn = false,
    bool TxLedOn = false,
    bool RxLedOn = false,
    IReadOnlyList<string>? LcdLines = null,
    bool LcdBacklightOn = false,
    string? Dht11Display = null);

public sealed record ScopeSampleBatch(
    double StartTimeSeconds,
    double SampleIntervalSeconds,
    IReadOnlyDictionary<int, double[]> ChannelSamples);

public sealed class SimSnapshot
{
    public static SimSnapshot Empty { get; } = new();

    public long FrameSequence { get; init; }
    public double SimTimeSeconds { get; init; }
    public bool IsRunning { get; init; }
    public IReadOnlyDictionary<string, double> NetVoltages { get; init; } = new Dictionary<string, double>();
    public IReadOnlyDictionary<string, double> ComponentCurrents { get; init; } = new Dictionary<string, double>();
    public IReadOnlyDictionary<string, double> PinVoltages { get; init; } = new Dictionary<string, double>();
    public IReadOnlyDictionary<string, double> PinCurrents { get; init; } = new Dictionary<string, double>();
    public IReadOnlyDictionary<string, double> WireCurrents { get; init; } = new Dictionary<string, double>();
    public IReadOnlyDictionary<string, string> PinToNetMap { get; init; } = new Dictionary<string, string>();
    public IReadOnlyDictionary<string, string> WireToNetMap { get; init; } = new Dictionary<string, string>();
    public IReadOnlyDictionary<string, ComponentRuntimeState> States { get; init; } = new Dictionary<string, ComponentRuntimeState>();
    public string? FaultMessage { get; init; }
}
