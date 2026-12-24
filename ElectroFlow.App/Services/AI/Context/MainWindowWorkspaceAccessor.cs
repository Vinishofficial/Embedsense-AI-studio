using Avalonia.Threading;
using ElectroFlow.App.ViewModels;
using ElectroFlow.Core.Models;
using ElectroFlow.SimEngine.Arduino;
using ElectroFlow.SimEngine.Models;

namespace ElectroFlow.App.Services.AI.Context;

public sealed class MainWindowWorkspaceAccessor : IWorkspaceAccessor
{
    private readonly MainWindowViewModel _vm;

    public MainWindowWorkspaceAccessor(MainWindowViewModel vm)
    {
        _vm = vm ?? throw new ArgumentNullException(nameof(vm));
    }

    public SchematicDocument LiveDocument => _vm.Document;
    public string LiveSketchCode
    {
        get => _vm.SketchCode;
        set => _vm.SketchCode = value;
    }
    public string LiveCompilerLog
    {
        get => _vm.CompilerLog;
        set => _vm.CompilerLog = value;
    }
    public string LiveStatusText
    {
        get => _vm.StatusText;
        set => _vm.StatusText = value;
    }
    public string? LiveSelectedComponentId => _vm.SelectedComponent?.Id;

    public Task<WorkspaceStateSnapshot> CaptureSnapshotAsync(CancellationToken ct = default)
    {
        return RunOnUiThreadAsync(() => new WorkspaceStateSnapshot(
            _vm.Document.Clone(),
            _vm.SelectedComponent?.Id,
            _vm.SketchCode,
            _vm.CompilerLog,
            _vm.SerialTerminalText,
            _vm.FirmwarePath,
            _vm.IsSimRunning,
            _vm.LatestSnapshot,
            _vm.DocumentVersion,
            _vm.SnapshotDocumentVersion), ct);
    }

    public Task RunOnUiThreadAsync(Action action, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }
        return Dispatcher.UIThread.InvokeAsync(() => { ct.ThrowIfCancellationRequested(); action(); }).GetTask();
    }

    public Task<T> RunOnUiThreadAsync<T>(Func<T> func, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (Dispatcher.UIThread.CheckAccess())
            return Task.FromResult(func());

        return Dispatcher.UIThread.InvokeAsync(() => { ct.ThrowIfCancellationRequested(); return func(); }).GetTask();
    }

    public void CaptureUndoSnapshot() => _vm.CaptureUndoSnapshot();
    public void NotifyCircuitEdited() => _vm.NotifyCircuitEdited();
    public void RefreshCanvas() => _vm.RequestCanvasRefresh();
    public void RefreshUndoRedo() => _vm.RefreshUndoRedoState();
    public void SetSelectedComponent(ElectronicComponent? component) => _vm.SetSelectedComponent(component);

    public void StartSimulation() => _vm.SetSimulationRunning(true);
    public void PauseSimulation() => _vm.SetSimulationRunning(false);
    public SimSnapshot StepSimulation() => _vm.StepSimulationOnce();
    public void ResetSimulation() => _vm.ResetSimulationState();

    public Task<CompileResult> CompileFirmwareAsync(string sketchCode, CancellationToken ct = default)
        => ArduinoCompilerService.CompileSketchAsync(sketchCode, ct);

    public void UploadCompiledFirmware(string componentId, string? intelHexText, string? firmwarePath)
        => _vm.UploadFirmwareToMcu(componentId, intelHexText, firmwarePath);

    public void SaveSchematicToPath(string path) => _vm.SaveDocumentToPath(path);
}
