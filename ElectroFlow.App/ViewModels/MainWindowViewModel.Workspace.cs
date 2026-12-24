using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Immutable;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ElectroFlow.App.Rendering;
using ElectroFlow.App.Services.AI.Security;
using ElectroFlow.Core.Catalog;
using ElectroFlow.Core.Geometry;
using ElectroFlow.Core.Models;
using ElectroFlow.Core.Netlist;
using ElectroFlow.SimEngine.Arduino;
using ElectroFlow.SimEngine.Models;

namespace ElectroFlow.App.ViewModels;

public sealed record CommandPaletteItemVm(
    string Id,
    string Title,
    string Category,
    string Shortcut,
    string ActionKind,
    string? Payload = null);

public sealed record DiagnosticNetRowVm(
    string NetName,
    string VoltageText,
    string RoleBadge,
    IBrush AccentBrush);

public sealed record DiagnosticComponentRowVm(
    string Designator,
    string DisplayName,
    string CurrentText,
    string StateText,
    IBrush StateBrush);

public sealed record CompilerLineVm(
    int LineNumber,
    string Severity,
    string Text,
    IBrush TextBrush);

public sealed record AiActivityRowVm(
    string Timestamp,
    string Action,
    string Actor,
    string Detail,
    IBrush BadgeBrush);

public sealed record ScopeChannelBadgeVm(
    int ChannelIndex,
    string Label,
    string Readout,
    bool IsActive,
    IBrush ColorBrush);

public sealed partial class MainWindowViewModel
{
    private static readonly IBrush BrushCyan = new ImmutableSolidColorBrush(Color.FromRgb(0x22, 0xD3, 0xEE));
    private static readonly IBrush BrushNominal = new ImmutableSolidColorBrush(Color.FromRgb(0x10, 0xB9, 0x81));
    private static readonly IBrush BrushAmber = new ImmutableSolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
    private static readonly IBrush BrushFault = new ImmutableSolidColorBrush(Color.FromRgb(0xFB, 0x71, 0x85));
    private static readonly IBrush BrushMuted = new ImmutableSolidColorBrush(Color.FromRgb(0x8E, 0xA3, 0xBD));
    private static readonly IBrush BrushPurple = new ImmutableSolidColorBrush(Color.FromRgb(0xA7, 0x8B, 0xFA));
    private static readonly IBrush[] ScopeChannelBrushes =
    [
        new ImmutableSolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8)),
        new ImmutableSolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B)),
        new ImmutableSolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99)),
        new ImmutableSolidColorBrush(Color.FromRgb(0xF4, 0x72, 0xB6))
    ];

    private DateTime _lastDiagnosticsRefreshUtc = DateTime.MinValue;
    private readonly List<CommandPaletteItemVm> _baseCommandItems = [];

    public WorkspaceLayoutViewModel Layout { get; } = new();

    // Title Bar, Status Bar & Canvas HUD Telemetry
    [ObservableProperty] private bool _hasUnsavedChanges;
    [ObservableProperty] private string _cursorCoordsText = "X: 000  Y: 000";
    [ObservableProperty] private int _partsCount;
    [ObservableProperty] private int _wiresCount;
    [ObservableProperty] private int _netsCount;
    [ObservableProperty] private string _circuitCountsText = "0 PARTS · 0 NETS";
    [ObservableProperty] private string _groundStatusText = "Net_0 Ready";
    [ObservableProperty] private string _activeMcuTargetText = "TARGET: ATmega328P (Virtual)";
    [ObservableProperty] private string _faultBannerText = "";

    // Selected Component Hero & Telemetry Strip
    [ObservableProperty] private Bitmap? _selectedComponentThumbnail;
    [ObservableProperty] private string _selectedVoltageReadout = "— V";
    [ObservableProperty] private string _selectedCurrentReadout = "— mA";
    [ObservableProperty] private string _selectedPowerReadout = "Idle";

    // Firmware Studio Extensions
    [ObservableProperty] private bool _isCompilingFirmware;
    [ObservableProperty] private string _firmwareBuildStatusBadge = "READY";
    [ObservableProperty] private IBrush _firmwareBuildStatusBrush = BrushCyan;
    [ObservableProperty] private string _firmwareCompilerBackendText = "Built-in AVR";
    [ObservableProperty] private string _firmwareLineNumbersText = "1";
    [ObservableProperty] private string _firmwareLineCountText = "1 line";
    [ObservableProperty] private bool _isFirmwareFindVisible;
    [ObservableProperty] private string _firmwareFindQuery = "";
    [ObservableProperty] private string _firmwareFindMatchText = "";

    // Console & Diagnostics
    [ObservableProperty] private bool _serialShowTimestamps;
    [ObservableProperty] private string _toastMessage = "";
    [ObservableProperty] private bool _isToastVisible;

    public ObservableCollection<DiagnosticNetRowVm> DiagnosticsNetRows { get; } = [];
    public ObservableCollection<DiagnosticComponentRowVm> DiagnosticsComponentRows { get; } = [];
    public ObservableCollection<CompilerLineVm> CompilerDiagnosticLines { get; } = [];
    public ObservableCollection<AiActivityRowVm> AiActivityFeed { get; } = [];
    public ObservableCollection<ScopeChannelBadgeVm> ScopeChannelBadges { get; } = [];

    // Command Palette (Ctrl+K)
    [ObservableProperty] private bool _isCommandPaletteOpen;
    [ObservableProperty] private string _commandPaletteQuery = "";
    [ObservableProperty] private CommandPaletteItemVm? _selectedCommandPaletteItem;
    public ObservableCollection<CommandPaletteItemVm> FilteredCommandPaletteItems { get; } = [];

    // Speed presets
    public ObservableCollection<double> SpeedPresets { get; } = [0.25, 0.5, 1.0, 2.0, 4.0];

    // Events for View hooks
    public event Action? OpenImportStudioRequested;
    public event Action? InspectSelected3DRequested;
    public event Action<string>? InspectType3DRequested;
    public event Action? Attach3DModelRequested;
    public event Action? BrowseFirmwareRequested;
    public event Action? OpenFilePickerRequested;
    public event Action? SaveFilePickerRequested;
    public event Action? FocusCommandPaletteRequested;

    partial void OnScopeVoltsPerDivChanged(double value) => RenderSettingsChanged?.Invoke();
    partial void OnScopeMsPerDivChanged(double value) => RenderSettingsChanged?.Invoke();
    partial void OnScopeTriggerVoltsChanged(double value) => RenderSettingsChanged?.Invoke();
    partial void OnScopeFrozenChanged(bool value) => RenderSettingsChanged?.Invoke();

    public IBrush SimBeaconBrush => HasSimFault
        ? BrushFault
        : (IsSimRunning ? BrushNominal : BrushAmber);

    private void InitializeWorkspaceExtensions()
    {
        Layout.OpenImportStudioRequested += () => OpenImportStudioRequested?.Invoke();
        Layout.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(WorkspaceLayoutViewModel.ActiveActivityMode) or nameof(WorkspaceLayoutViewModel.LibraryQuickFilter))
                RebuildPaletteGroups();
            if (e.PropertyName == nameof(WorkspaceLayoutViewModel.IsBottomConsoleExpanded))
                IsBottomDrawerExpanded = Layout.IsBottomConsoleExpanded;
        };
        IsBottomDrawerExpanded = Layout.IsBottomConsoleExpanded;

        FirmwareCompilerBackendText = !string.IsNullOrEmpty(ArduinoCompilerService.FindArduinoCli())
            ? "arduino-cli + Built-in AVR"
            : "Built-in AVR Core";

        AiAssistant.AuditLog.EntryAdded += OnAiAuditEntryAdded;
        RebuildCommandPaletteBase();
        UpdateFirmwareLineMetrics();
        RefreshCircuitSummaryCounts();
        RefreshCompilerDiagnosticLines();
        RefreshScopeChannelBadges(null);
    }

    partial void OnIsSimRunningChanged(bool value) => OnPropertyChanged(nameof(SimBeaconBrush));
    partial void OnHasSimFaultChanged(bool value) => OnPropertyChanged(nameof(SimBeaconBrush));

    partial void OnCommandPaletteQueryChanged(string value) => FilterCommandPaletteItems();
    partial void OnFirmwareFindQueryChanged(string value) => UpdateFirmwareFindMatches();

    public void UpdateCursorWorldPosition(Point2D worldPt)
    {
        var snapped = SnapToGrid ? LogicalGrid.Snap(worldPt) : worldPt;
        CursorCoordsText = $"X: {(int)Math.Round(snapped.X),4}  Y: {(int)Math.Round(snapped.Y),4}";
    }

    [RelayCommand]
    private void ToggleSnapToGrid() => SnapToGrid = !SnapToGrid;

    [RelayCommand]
    private void ToggleShowGrid() => ShowGrid = !ShowGrid;

    [RelayCommand]
    private void CycleSimulationSpeed()
    {
        double[] steps = [0.25, 0.5, 1.0, 2.0, 4.0];
        int idx = Array.FindIndex(steps, s => Math.Abs(s - SimulationSpeed) < 0.05);
        SimulationSpeed = steps[(idx + 1) % steps.Length];
        ShowToast($"Simulation speed set to {SimulationSpeed:0.##}x");
    }

    [RelayCommand]
    private void OpenImportStudio() => OpenImportStudioRequested?.Invoke();

    [RelayCommand]
    private void InspectSelected3D()
    {
        if (SelectedComponent is not null)
            InspectSelected3DRequested?.Invoke();
        else
            OpenImportStudioRequested?.Invoke();
    }

    [RelayCommand]
    private void InspectType3D(string? typeId)
    {
        if (string.IsNullOrWhiteSpace(typeId)) return;
        InspectType3DRequested?.Invoke(typeId);
    }

    [RelayCommand]
    private void OpenAiCopilot() => Layout.OpenRightTabCommand.Execute(2);

    [RelayCommand]
    private void SwitchToInspectorTab() => Layout.OpenRightTabCommand.Execute(0);

    [RelayCommand]
    private void SwitchToFirmwareTab() => Layout.OpenRightTabCommand.Execute(1);

    [RelayCommand]
    private void OpenAiSettings()
    {
        Layout.OpenRightTabCommand.Execute(2);
        AiAssistant.IsSettingsOpen = true;
    }

    [RelayCommand]
    private void OpenScopeConsole() => Layout.OpenConsoleTabCommand.Execute(0);

    [RelayCommand]
    private void OpenCompilerConsole() => Layout.OpenConsoleTabCommand.Execute(2);

    [RelayCommand]
    private void Attach3DModel() => Attach3DModelRequested?.Invoke();

    [RelayCommand]
    private void BrowseFirmware() => BrowseFirmwareRequested?.Invoke();

    [RelayCommand]
    private void OpenSchematicFile() => OpenFilePickerRequested?.Invoke();

    [RelayCommand]
    private void SaveSchematicFile() => SaveFilePickerRequested?.Invoke();

    [RelayCommand]
    private void LoadQuickDemo(string? demoName)
    {
        if (string.IsNullOrWhiteSpace(demoName)) return;
        SelectedDemo = demoName;
        LoadDemoByName(demoName);
    }

    [RelayCommand]
    private void SendSerialInput()
    {
        if (string.IsNullOrEmpty(SerialTxInput)) return;
        SendSerialText(SerialTxInput);
        SerialTxInput = "";
    }

    [RelayCommand]
    private void ToggleSerialTimestamps() => SerialShowTimestamps = !SerialShowTimestamps;

    [RelayCommand]
    private async Task AskAiAboutSelectedAsync()
    {
        Layout.OpenRightTabCommand.Execute(2);
        string prompt = SelectedComponent is not null
            ? $"Explain {SelectedComponent.Designator} ({SelectedComponent.DisplayName}), its pin connections, properties, and live simulation behavior."
            : "Explain the active circuit schematic, power/ground connections, and simulation telemetry.";
        await AiAssistant.ExecuteAgentPromptAsync(prompt);
    }

    [RelayCommand]
    private void OpenDiagnosticsConsole()
    {
        Layout.OpenConsoleTabCommand.Execute(3);
    }

    [RelayCommand]
    private void ToggleFirmwareFind()
    {
        IsFirmwareFindVisible = !IsFirmwareFindVisible;
        UpdateFirmwareFindMatches();
    }

    [RelayCommand]
    private void OpenCommandPalette()
    {
        CommandPaletteQuery = "";
        RebuildCommandPaletteBase();
        FilterCommandPaletteItems();
        IsCommandPaletteOpen = true;
        FocusCommandPaletteRequested?.Invoke();
    }

    [RelayCommand]
    private void CloseCommandPalette() => IsCommandPaletteOpen = false;

    [RelayCommand]
    private void ExecuteCommandPaletteItem(CommandPaletteItemVm? item)
    {
        item ??= SelectedCommandPaletteItem ?? FilteredCommandPaletteItems.FirstOrDefault();
        if (item is null) return;
        IsCommandPaletteOpen = false;

        switch (item.ActionKind)
        {
            case "Command":
                ExecuteNamedCommand(item.Id);
                break;
            case "Component":
                if (!string.IsNullOrEmpty(item.Payload))
                    PlaceComponentCommand.Execute(item.Payload);
                break;
            case "Demo":
                if (!string.IsNullOrEmpty(item.Payload))
                {
                    SelectedDemo = item.Payload;
                    LoadDemoByName(item.Payload);
                }
                break;
            case "RecentFile":
                if (!string.IsNullOrEmpty(item.Payload) && File.Exists(item.Payload))
                    LoadDocumentFromPath(item.Payload);
                break;
            case "AskAi":
                Layout.OpenRightTabCommand.Execute(2);
                _ = AiAssistant.ExecuteAgentPromptAsync(item.Payload ?? "Explain the active circuit.");
                break;
        }
    }

    private void ExecuteNamedCommand(string id)
    {
        switch (id)
        {
            case "sim.play": PlayPauseCommand.Execute(null); break;
            case "sim.step": StepSimulationCommand.Execute(null); break;
            case "sim.reset": ResetSimulationCommand.Execute(null); break;
            case "tool.select": IsSelectTool = true; break;
            case "tool.wire": IsWireTool = true; break;
            case "tool.probe": IsProbeTool = true; break;
            case "view.fit": ZoomToFitCommand.Execute(null); break;
            case "view.grid": ShowGrid = !ShowGrid; break;
            case "view.snap": SnapToGrid = !SnapToGrid; break;
            case "view.settings": ToggleSettingsCommand.Execute(null); break;
            case "panel.left": Layout.ToggleLeftSidebarCommand.Execute(null); break;
            case "panel.right": Layout.ToggleRightSidebarCommand.Execute(null); break;
            case "panel.console": Layout.ToggleBottomConsoleCommand.Execute(null); break;
            case "tab.inspector": Layout.OpenRightTabCommand.Execute(0); break;
            case "tab.firmware": Layout.OpenRightTabCommand.Execute(1); break;
            case "tab.ai": Layout.OpenRightTabCommand.Execute(2); break;
            case "console.scope": Layout.OpenConsoleTabCommand.Execute(0); break;
            case "console.serial": Layout.OpenConsoleTabCommand.Execute(1); break;
            case "console.compiler": Layout.OpenConsoleTabCommand.Execute(2); break;
            case "console.diagnostics": Layout.OpenConsoleTabCommand.Execute(3); break;
            case "console.ai": Layout.OpenConsoleTabCommand.Execute(4); break;
            case "file.new": NewCircuitCommand.Execute(null); break;
            case "file.open": OpenFilePickerRequested?.Invoke(); break;
            case "file.save": SaveFilePickerRequested?.Invoke(); break;
            case "studio.import": OpenImportStudioRequested?.Invoke(); break;
            case "fw.compile": _ = CompileAndUploadAsync(); break;
            case "ai.settings":
                Layout.OpenRightTabCommand.Execute(2);
                AiAssistant.IsSettingsOpen = true;
                break;
        }
    }

    private void RebuildCommandPaletteBase()
    {
        _baseCommandItems.Clear();
        _baseCommandItems.AddRange([
            new("sim.play", IsSimRunning ? "Simulation: Pause" : "Simulation: Run", "Simulation", "Space / Click", "Command"),
            new("sim.step", "Simulation: Single Step (100 µs)", "Simulation", "", "Command"),
            new("sim.reset", "Simulation: Reset & Restore Burned LEDs", "Simulation", "", "Command"),
            new("fw.compile", "Firmware: Compile & Load into Virtual Arduino", "Firmware", "", "Command"),
            new("tool.select", "Tool: Select & Interact", "Canvas", "", "Command"),
            new("tool.wire", "Tool: Orthogonal Wire Router", "Canvas", "Tab", "Command"),
            new("tool.probe", "Tool: Oscilloscope Probe", "Canvas", "", "Command"),
            new("view.fit", "View: Zoom to Fit Circuit", "View", "", "Command"),
            new("view.grid", "View: Toggle Canvas Dot Grid", "View", "", "Command"),
            new("view.snap", "View: Toggle 10px Grid Snap", "View", "", "Command"),
            new("tab.inspector", "Panel: Switch to Inspector", "Workspace", "", "Command"),
            new("tab.firmware", "Panel: Switch to Firmware IDE", "Workspace", "", "Command"),
            new("tab.ai", "Panel: Switch to EmbedSense AI Copilot", "Workspace", "", "Command"),
            new("ai.settings", "EmbedSense AI: Open Provider & API Key Settings", "AI", "", "Command"),
            new("console.scope", "Console: Virtual Oscilloscope", "Console", "", "Command"),
            new("console.serial", "Console: Serial Monitor (Simulated UART)", "Console", "", "Command"),
            new("console.compiler", "Console: Compiler Output", "Console", "", "Command"),
            new("console.diagnostics", "Console: Simulation Diagnostics", "Console", "", "Command"),
            new("console.ai", "Console: AI Activity Feed", "Console", "", "Command"),
            new("panel.left", "Workspace: Toggle Left Hardware Library", "Workspace", "", "Command"),
            new("panel.right", "Workspace: Toggle Right Contextual Workspace", "Workspace", "", "Command"),
            new("panel.console", "Workspace: Toggle Bottom Engineering Console", "Workspace", "", "Command"),
            new("studio.import", "Studio: Open Component Import & 3D Package Studio", "Studio", "", "Command"),
            new("file.new", "Project: New Empty Schematic", "File", "", "Command"),
            new("file.open", "Project: Open .eflow Schematic", "File", "", "Command"),
            new("file.save", "Project: Save .eflow Schematic", "File", "", "Command"),
            new("view.settings", "Settings: Workspace & Motion Preferences", "Settings", "", "Command")
        ]);

        foreach (var demo in DemoNames)
            _baseCommandItems.Add(new($"demo.{demo}", $"Load Demo: {demo.Replace('_', ' ')}", "Demos", "", "Demo", demo));

        foreach (var item in _allPaletteItems)
            _baseCommandItems.Add(new($"part.{item.TypeId}", $"Place Component: {item.DisplayName}", $"Part · {item.Category}", item.PinCountBadge, "Component", item.TypeId));
    }

    private void FilterCommandPaletteItems()
    {
        string q = CommandPaletteQuery?.Trim() ?? "";
        FilteredCommandPaletteItems.Clear();

        var matches = string.IsNullOrEmpty(q)
            ? _baseCommandItems.Take(24)
            : _baseCommandItems.Where(i =>
                i.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                i.Category.Contains(q, StringComparison.OrdinalIgnoreCase));

        foreach (var m in matches.Take(28))
            FilteredCommandPaletteItems.Add(m);

        if (!string.IsNullOrWhiteSpace(q))
        {
            FilteredCommandPaletteItems.Add(new(
                "ai.ask_query",
                $"Ask EmbedSense AI: \"{q}\"",
                "AI Copilot",
                "Enter",
                "AskAi",
                q));
        }

        SelectedCommandPaletteItem = FilteredCommandPaletteItems.FirstOrDefault();
    }

    public void RefreshCircuitSummaryCounts()
    {
        PartsCount = Document.Components.Count;
        WiresCount = Document.Wires.Count;
        try
        {
            var netlist = NetlistCompiler.Compile(Document);
            NetsCount = netlist.Nets.Count;
            var net0 = netlist.Nets.FirstOrDefault(n => n.IsGround);
            GroundStatusText = net0 is not null
                ? $"Net_0 Ground ({net0.ConnectedPins.Count} pins)"
                : "No explicit Net_0 Ground";
        }
        catch
        {
            NetsCount = 0;
            GroundStatusText = "Netlist pending";
        }
        CircuitCountsText = $"{PartsCount} PARTS · {NetsCount} NETS";
        var uno = Document.Components.FirstOrDefault(c => c.TypeId == "arduino_uno");
        ActiveMcuTargetText = uno is not null
            ? $"TARGET: {uno.Designator} ATmega328P (Virtual)"
            : "TARGET: Analog / SpiceSharp";
    }

    private void UpdateFirmwareLineMetrics()
    {
        string code = SketchCode ?? "";
        int lineCount = Math.Max(1, code.Replace("\r\n", "\n").Split('\n').Length);
        var sb = new System.Text.StringBuilder(lineCount * 4);
        for (int i = 1; i <= lineCount; i++)
        {
            if (i > 1) sb.Append('\n');
            sb.Append(i.ToString(CultureInfo.InvariantCulture));
        }
        FirmwareLineNumbersText = sb.ToString();
        FirmwareLineCountText = $"{lineCount} line{(lineCount == 1 ? "" : "s")}";
        UpdateFirmwareFindMatches();
    }

    private void UpdateFirmwareFindMatches()
    {
        if (string.IsNullOrWhiteSpace(FirmwareFindQuery))
        {
            FirmwareFindMatchText = "";
            return;
        }
        var lines = (SketchCode ?? "").Replace("\r\n", "\n").Split('\n');
        var matchedLines = new List<int>();
        for (int i = 0; i < lines.Length; i++)
        {
            if (lines[i].Contains(FirmwareFindQuery, StringComparison.OrdinalIgnoreCase))
                matchedLines.Add(i + 1);
        }
        FirmwareFindMatchText = matchedLines.Count == 0
            ? "0 matches"
            : $"{matchedLines.Count} match(es) @ Ln {string.Join(", ", matchedLines.Take(6))}";
    }

    private void RefreshCompilerDiagnosticLines()
    {
        CompilerDiagnosticLines.Clear();
        var rawLines = (CompilerLog ?? "").Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < rawLines.Length; i++)
        {
            string line = rawLines[i].Trim();
            bool isErr = line.Contains("error", StringComparison.OrdinalIgnoreCase) || line.Contains("failed", StringComparison.OrdinalIgnoreCase);
            bool isWarn = line.Contains("warning", StringComparison.OrdinalIgnoreCase);
            bool isOk = line.Contains("succeeded", StringComparison.OrdinalIgnoreCase)
                     || line.Contains("compiled ok", StringComparison.OrdinalIgnoreCase)
                     || line.Contains("build passed", StringComparison.OrdinalIgnoreCase)
                     || line.Contains("uploaded", StringComparison.OrdinalIgnoreCase);
            string sev = isErr ? "ERR" : (isWarn ? "WARN" : (isOk ? "OK" : "INFO"));
            var brush = isErr ? BrushFault : (isWarn ? BrushAmber : (isOk ? BrushNominal : BrushMuted));
            CompilerDiagnosticLines.Add(new CompilerLineVm(i + 1, sev, line, brush));
        }

        if (IsCompilingFirmware)
        {
            FirmwareBuildStatusBadge = "COMPILING";
            FirmwareBuildStatusBrush = BrushCyan;
        }
        else if (CompilerDiagnosticLines.Any(l => l.Severity == "ERR"))
        {
            FirmwareBuildStatusBadge = "BUILD ERROR";
            FirmwareBuildStatusBrush = BrushFault;
        }
        else if (CompilerDiagnosticLines.Any(l => l.Severity == "OK"))
        {
            FirmwareBuildStatusBadge = "VERIFIED";
            FirmwareBuildStatusBrush = BrushNominal;
        }
        else
        {
            FirmwareBuildStatusBadge = "READY";
            FirmwareBuildStatusBrush = BrushMuted;
        }
    }

    private void RefreshDiagnosticsTables(SimSnapshot snap)
    {
        var now = DateTime.UtcNow;
        if ((now - _lastDiagnosticsRefreshUtc).TotalMilliseconds < 120 && !HasSimFault)
            return;
        _lastDiagnosticsRefreshUtc = now;

        DiagnosticsNetRows.Clear();
        foreach (var kv in snap.NetVoltages.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            bool isGnd = string.Equals(kv.Key, "Net_0", StringComparison.Ordinal);
            DiagnosticsNetRows.Add(new DiagnosticNetRowVm(
                kv.Key,
                $"{kv.Value:0.000} V",
                isGnd ? "GND" : (Math.Abs(kv.Value) >= 3.0 ? "HIGH" : "SIGNAL"),
                isGnd ? BrushMuted : (Math.Abs(kv.Value) >= 3.0 ? BrushCyan : BrushNominal)));
        }

        DiagnosticsComponentRows.Clear();
        foreach (var comp in Document.Components)
        {
            double amps = snap.ComponentCurrents.GetValueOrDefault(comp.Id);
            string stateStr = "Active";
            IBrush stateBrush = BrushNominal;

            if (snap.States.TryGetValue(comp.Id, out var st))
            {
                if (st.IsBurnedOut)
                {
                    stateStr = "BURNED OUT (>40 mA)";
                    stateBrush = BrushFault;
                }
                else if (comp.TypeId.StartsWith("led_", StringComparison.OrdinalIgnoreCase))
                {
                    stateStr = $"Vf={st.VoltageDrop:0.00}V · {st.Brightness * 100:0}%";
                    stateBrush = st.Brightness > 0.05 ? BrushCyan : BrushMuted;
                }
                else if (comp.TypeId == "servo_sg90")
                {
                    stateStr = $"Angle {st.ServoAngleDeg:0.0}°";
                    stateBrush = BrushCyan;
                }
                else if (comp.TypeId == "arduino_uno")
                {
                    stateStr = $"PWR={(st.PowerLedOn ? "ON" : "OFF")} D13={(st.Pin13LedOn ? "HIGH" : "LOW")}";
                    stateBrush = st.PowerLedOn ? BrushNominal : BrushMuted;
                }
            }

            DiagnosticsComponentRows.Add(new DiagnosticComponentRowVm(
                comp.Designator,
                comp.DisplayName,
                $"{amps * 1000.0:0.00} mA",
                stateStr,
                stateBrush));
        }

        FaultBannerText = snap.FaultMessage ?? "";
    }

    public void RefreshScopeChannelBadges(Func<int, string>? readoutProvider)
    {
        ScopeChannelBadges.Clear();
        for (int ch = 0; ch < 4; ch++)
        {
            var probe = Document.Probes.FirstOrDefault(p => p.ChannelIndex == ch);
            string readout = readoutProvider?.Invoke(ch) ?? "";
            if (string.IsNullOrWhiteSpace(readout))
                readout = probe is null ? "Unassigned" : $"{probe.Label} Connected";
            ScopeChannelBadges.Add(new ScopeChannelBadgeVm(
                ch,
                probe?.Label ?? $"CH{ch + 1}",
                readout,
                probe is not null,
                ScopeChannelBrushes[ch]));
        }
    }

    private void OnAiAuditEntryAdded(AiAuditEntry entry)
    {
        void Add()
        {
            AiActivityFeed.Insert(0, new AiActivityRowVm(
                entry.Timestamp.ToLocalTime().ToString("HH:mm:ss"),
                entry.Action,
                entry.Actor,
                entry.Detail,
                entry.Allowed ? BrushPurple : BrushFault));
            while (AiActivityFeed.Count > 120)
                AiActivityFeed.RemoveAt(AiActivityFeed.Count - 1);
        }

        if (Avalonia.Application.Current is null || Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
            Add();
        else
            Avalonia.Threading.Dispatcher.UIThread.Post(Add);
    }

    private void UpdateSelectedHeroAndTelemetryCards(SimSnapshot snap)
    {
        if (SelectedComponent is null)
        {
            SelectedComponentThumbnail = null;
            SelectedVoltageReadout = "— V";
            SelectedCurrentReadout = "— mA";
            SelectedPowerReadout = "No selection";
            return;
        }

        SelectedComponentThumbnail = ComponentVisualRegistry.Shared.GetThumbnail(SelectedComponent);
        double amps = snap.ComponentCurrents.GetValueOrDefault(SelectedComponent.Id);
        SelectedCurrentReadout = $"{amps * 1000.0:0.00} mA";

        double vDrop = 0.0;
        if (snap.States.TryGetValue(SelectedComponent.Id, out var st) && Math.Abs(st.VoltageDrop) > 1e-6)
            vDrop = st.VoltageDrop;
        else if (SelectedComponent.Pins.Count >= 2)
        {
            double v0 = snap.PinVoltages.GetValueOrDefault($"{SelectedComponent.Id}:{SelectedComponent.Pins[0].Name}");
            double v1 = snap.PinVoltages.GetValueOrDefault($"{SelectedComponent.Id}:{SelectedComponent.Pins[1].Name}");
            vDrop = Math.Abs(v0 - v1);
        }
        else if (SelectedComponent.Pins.Count == 1)
        {
            vDrop = snap.PinVoltages.GetValueOrDefault($"{SelectedComponent.Id}:{SelectedComponent.Pins[0].Name}");
        }

        SelectedVoltageReadout = $"{vDrop:0.00} V";
        if (snap.States.TryGetValue(SelectedComponent.Id, out var state))
        {
            if (state.IsBurnedOut) SelectedPowerReadout = "BURNED OUT";
            else if (SelectedComponent.TypeId == "servo_sg90") SelectedPowerReadout = $"{state.ServoAngleDeg:0.0}°";
            else if (SelectedComponent.TypeId == "arduino_uno") SelectedPowerReadout = state.PowerLedOn ? "5V ACTIVE" : "STANDBY";
            else SelectedPowerReadout = $"{Math.Abs(vDrop * amps) * 1000.0:0.0} mW";
        }
        else
        {
            SelectedPowerReadout = $"{Math.Abs(vDrop * amps) * 1000.0:0.0} mW";
        }
    }

    private void ShowToast(string message)
    {
        ToastMessage = message;
        IsToastVisible = true;
    }

    [RelayCommand]
    private void DismissToast() => IsToastVisible = false;

    private static (string SpecLine, string FilterBucket) GetComponentSpecMeta(ComponentTemplate t)
    {
        string spec = t.TypeId switch
        {
            "arduino_uno" => "ATmega328P · 16 MHz · 20 I/O",
            "dc_source" => "5.0 V Regulated DC Supply",
            "ground" => "0 V Reference Node (Net_0)",
            "resistor" => "220 Ω Axial · Color Bands",
            "capacitor" => "100 µF Polarized Electrolytic",
            "npn_2n2222" => "NPN BJT · hFE 200 · TO-92",
            "led_red" => "Vf 1.85 V · 40 mA Max",
            "led_green" => "Vf 2.15 V · 40 mA Max",
            "led_blue" => "Vf 3.05 V · 40 mA Max",
            "led_yellow" => "Vf 2.05 V · 40 mA Max",
            "push_button" => "Momentary Tactile NO",
            "toggle_switch" => "SPST Latching Contact",
            "potentiometer" => "1 kΩ 3-Pin Rotary Wiper",
            "servo_sg90" => "50 Hz PWM · 0°–180°",
            "lcd_16x2" => "HD44780 16×2 Backlit",
            _ => $"{(string.IsNullOrWhiteSpace(t.PackageFootprint) ? "Custom" : t.PackageFootprint)} · {t.Pins.Count}P"
        };

        string bucket = t.TypeId switch
        {
            "arduino_uno" => "MCU",
            "push_button" or "toggle_switch" or "servo_sg90" or "lcd_16x2" or "led_red" or "led_green" or "led_blue" or "led_yellow" => "IO",
            _ => t.Category is "Microcontrollers" ? "MCU" : (t.Category is "Indicators" or "Inputs" or "Actuators" or "Displays" ? "IO" : "Analog")
        };

        return (spec, bucket);
    }
}
