using ElectroFlow.Core.Models;
using ElectroFlow.SimEngine.Arduino;
using ElectroFlow.SimEngine.Models;

namespace ElectroFlow.App.Services.AI.Context;

public sealed record WorkspaceStateSnapshot(
    SchematicDocument DocumentClone,
    string? SelectedComponentId,
    string EditorSketchCode,
    string CompilerLog,
    string SerialTerminalText,
    string FirmwarePath,
    bool IsSimulationRunning,
    SimSnapshot LatestSnapshot,
    long DocumentVersion,
    long SnapshotDocumentVersion);

/// <summary>
/// Thread-safe bridge between ElectroFlow's UI/ViewModel state and background AI context/tool execution.
/// </summary>
public interface IWorkspaceAccessor
{
    Task<WorkspaceStateSnapshot> CaptureSnapshotAsync(CancellationToken ct = default);
    Task RunOnUiThreadAsync(Action action, CancellationToken ct = default);
    Task<T> RunOnUiThreadAsync<T>(Func<T> func, CancellationToken ct = default);

    /// <summary>Live document reference; MUST only be read/mutated inside RunOnUiThreadAsync.</summary>
    SchematicDocument LiveDocument { get; }
    string LiveSketchCode { get; set; }
    string LiveCompilerLog { get; set; }
    string LiveStatusText { get; set; }
    string? LiveSelectedComponentId { get; }

    void CaptureUndoSnapshot();
    void NotifyCircuitEdited();
    void RefreshCanvas();
    void RefreshUndoRedo();
    void SetSelectedComponent(ElectronicComponent? component);

    void StartSimulation();
    void PauseSimulation();
    SimSnapshot StepSimulation();
    void ResetSimulation();
    Task<CompileResult> CompileFirmwareAsync(string sketchCode, CancellationToken ct = default);
    void UploadCompiledFirmware(string componentId, string? intelHexText, string? firmwarePath);
    void SaveSchematicToPath(string path);
}
