using ElectroFlow.Core.Geometry;

namespace ElectroFlow.Core.Models;

public sealed class Wire
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public PinRef? StartPin { get; set; }
    public PinRef? EndPin { get; set; }
    public List<Point2D> Points { get; set; } = [];

    public Wire Clone() => new()
    {
        Id = Id,
        StartPin = StartPin,
        EndPin = EndPin,
        Points = [.. Points]
    };
}

public enum ProbeTargetKind
{
    Wire,
    Pin
}

public sealed class Probe
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Label { get; set; } = "CH1";
    public ProbeTargetKind TargetKind { get; set; } = ProbeTargetKind.Wire;
    public string TargetId { get; set; } = "";
    public int ChannelIndex { get; set; }
    public string ColorHex { get; set; } = "#38BDF8";
    public double WorldX { get; set; }
    public double WorldY { get; set; }

    public Probe Clone() => new()
    {
        Id = Id,
        Label = Label,
        TargetKind = TargetKind,
        TargetId = TargetId,
        ChannelIndex = ChannelIndex,
        ColorHex = ColorHex,
        WorldX = WorldX,
        WorldY = WorldY
    };
}

public sealed class Net
{
    public required string Name { get; init; }
    public bool IsGround => string.Equals(Name, "Net_0", StringComparison.Ordinal);
    public List<PinRef> ConnectedPins { get; } = [];
    public List<string> ConnectedWireIds { get; } = [];
    public List<Point2D> JunctionPoints { get; } = [];
}
