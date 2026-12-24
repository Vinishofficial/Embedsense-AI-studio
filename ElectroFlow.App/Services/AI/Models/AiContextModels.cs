using ElectroFlow.Core.Geometry;
using ElectroFlow.Core.Models;
using ElectroFlow.Core.Netlist;
using ElectroFlow.SimEngine.Models;

namespace ElectroFlow.App.Services.AI.Models;

public enum SnapshotFreshness
{
    Empty,
    Current,
    Stale,
    Fault
}

public sealed record AiPinContext(
    string ComponentId,
    string PinName,
    string Label,
    PinKind Kind,
    int? ArduinoPinNumber,
    Point2D WorldPosition,
    string? NetName);

public sealed record AiComponentContext(
    string Id,
    string TypeId,
    string Designator,
    string DisplayName,
    double X,
    double Y,
    double Width,
    double Height,
    int Rotation,
    bool IsSelected,
    bool IsUserCustom,
    IReadOnlyDictionary<string, string> Properties,
    IReadOnlyList<AiPinContext> Pins);

public sealed record AiWireContext(
    string Id,
    PinRef? StartPin,
    PinRef? EndPin,
    string? NetName,
    IReadOnlyList<Point2D> Points);

public sealed record AiNetContext(
    string Name,
    bool IsGround,
    IReadOnlyList<string> ConnectedPins,
    IReadOnlyList<string> ConnectedWireIds,
    IReadOnlyList<Point2D> JunctionPoints);

public sealed record AiCircuitContext(
    string Title,
    int SchemaVersion,
    string? SelectedComponentId,
    IReadOnlyList<AiComponentContext> Components,
    IReadOnlyList<AiWireContext> Wires,
    IReadOnlyList<Probe> Probes,
    IReadOnlyList<AiNetContext> Nets,
    IReadOnlyDictionary<string, string> PinToNet,
    IReadOnlyDictionary<string, string> WireToNet,
    IReadOnlyList<Point2D> JunctionPoints);

public sealed record AiFirmwareContext(
    string? TargetComponentId,
    string? TargetDesignator,
    string EditorSketchCode,
    string ComponentSketchCode,
    string FirmwareFilePath,
    bool HasEditorComponentMismatch,
    string? MismatchDescription,
    string CompilerLog,
    bool HasArduinoUno);

public sealed record AiSimulationContext(
    bool IsRunning,
    SnapshotFreshness Freshness,
    string FreshnessReason,
    long FrameSequence,
    double SimTimeSeconds,
    string? FaultMessage,
    IReadOnlyDictionary<string, double> NetVoltages,
    IReadOnlyDictionary<string, double> ComponentCurrents,
    IReadOnlyDictionary<string, double> PinVoltages,
    IReadOnlyDictionary<string, double> PinCurrents,
    IReadOnlyDictionary<string, double> WireCurrents,
    IReadOnlyDictionary<string, ComponentRuntimeState> States,
    string SerialTerminalOutput);

public sealed record AiCatalogSummaryItem(
    string TypeId,
    string DisplayName,
    string Category,
    string DesignatorPrefix,
    double Width,
    double Height,
    double OriginX,
    double OriginY,
    bool IsUserCustom,
    IReadOnlyList<PinDefinition> Pins,
    IReadOnlyDictionary<string, string> DefaultProperties);

public sealed record AiProjectContext(
    DateTimeOffset CapturedAt,
    SchematicDocument DocumentSnapshot,
    CompiledNetlist CompiledNetlist,
    AiCircuitContext Circuit,
    AiFirmwareContext Firmware,
    AiSimulationContext Simulation,
    IReadOnlyList<AiCatalogSummaryItem> CatalogComponents);
