using ElectroFlow.Core.Geometry;

namespace ElectroFlow.Core.Models;

public enum PinKind
{
    Passive,
    Power,
    Ground,
    DigitalIO,
    AnalogIn,
    PwmOut
}

public sealed class PinDefinition
{
    public required string Name { get; init; }
    public string Label { get; init; } = "";
    public double LocalX { get; init; }
    public double LocalY { get; init; }
    public PinKind Kind { get; init; } = PinKind.Passive;
    public int? ArduinoPinNumber { get; init; }

    public string EffectiveLabel => string.IsNullOrEmpty(Label) ? Name : Label;
}

public sealed record PinRef(string ComponentId, string PinName)
{
    public string Key => $"{ComponentId}:{PinName}";
}
