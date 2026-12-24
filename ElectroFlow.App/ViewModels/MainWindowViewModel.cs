using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ElectroFlow.App.Rendering;
using ElectroFlow.App.Services.AI.Context;
using ElectroFlow.Core.Catalog;
using ElectroFlow.Core.Editing;
using ElectroFlow.Core.Geometry;
using ElectroFlow.Core.Models;
using ElectroFlow.Core.Persistence;
using ElectroFlow.SimEngine.Arduino;
using ElectroFlow.SimEngine.Models;
using ElectroFlow.SimEngine.Services;

namespace ElectroFlow.App.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject, IDisposable
{
    private static readonly string[] CategoryOrder =
    [
        "Custom Parts",
        "Microcontrollers",
        "Sources",
        "Passives",
        "Indicators",
        "Inputs",
        "Actuators",
        "Displays"
    ];

    private readonly UndoRedoManager _undoRedo = new();
    private readonly List<ComponentPaletteItem> _allPaletteItems;
    private readonly SimulationService _simService = new();
    private readonly McuCoSimulationHost _mcuHost = new();
    private long _documentVersion;
    private long _snapshotDocumentVersion;

    public AiAssistantViewModel AiAssistant { get; }

    [ObservableProperty] private SchematicDocument _document = new();
    [ObservableProperty] private string _searchQuery = "";
    [ObservableProperty] private ObservableCollection<ComponentPaletteGroup> _paletteGroups = [];

    [ObservableProperty] private bool _isSelectTool = true;
    [ObservableProperty] private bool _isWireTool;
    [ObservableProperty] private bool _isProbeTool;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlayPauseText))]
    [NotifyPropertyChangedFor(nameof(SimStateLabel))]
    private bool _isSimRunning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SimStateLabel))]
    private bool _hasSimFault;

    public string PlayPauseText => IsSimRunning ? "Pause" : "Run";
    public string SimStateLabel => HasSimFault ? "FAULT" : (IsSimRunning ? "RUNNING" : "PAUSED");

    [ObservableProperty] private double _simulationSpeed = 1.0;
    [ObservableProperty] private string _simTimeText = "000.0 ms";
    [ObservableProperty] private string _zoomPercentText = "100%";
    [ObservableProperty] private string _statusText = "Ready — drag a component onto the canvas or click a pin to wire";

    // Workspace & canvas rendering settings
    [ObservableProperty] private bool _isSettingsExpanded;
    [ObservableProperty] private bool _showGrid = true;
    [ObservableProperty] private bool _snapToGrid = true;
    [ObservableProperty] private bool _showVoltageColors = true;
    [ObservableProperty] private bool _showCurrentFlow = true;
    [ObservableProperty] private bool _showGlowEffects = true;
    [ObservableProperty] private bool _showComponentTelemetry = true;
    [ObservableProperty] private bool _showPinNamesOnHover = true;
    [ObservableProperty] private bool _scopePhosphorGlow = true;

    [ObservableProperty] private ElectronicComponent? _selectedComponent;
    [ObservableProperty] private string _selectedDesignator = "";
    [ObservableProperty] private string _selectedTypeName = "No selection";
    [ObservableProperty] private string _selectedTelemetryText = "";
    [ObservableProperty] private string _selectedFootprintText = "Package: —";
    [ObservableProperty] private string _selectedModel3DText = "3D Model: Procedural PCB";
    [ObservableProperty] private bool _showSensorInputs;
    [ObservableProperty] private string _sensorDescription = "";
    [ObservableProperty] private bool _showUnmodeled;
    [ObservableProperty] private string _artworkWarning = "";
    [ObservableProperty] private string _temperatureInput = "";
    [ObservableProperty] private string _humidityInput = "";
    [ObservableProperty] private string _resistanceInput = "220";
    [ObservableProperty] private string _voltageInput = "5";
    [ObservableProperty] private string _capacitanceInput = "100";
    [ObservableProperty] private string _ledForwardVoltageInput = "1.85";
    [ObservableProperty] private string _ledMaxCurrentMaInput = "40";
    [ObservableProperty] private string _selectedLedColor = "Red";
    [ObservableProperty] private string _selectedLcdColor = "Green";
    [ObservableProperty] private string _transistorBetaInput = "200";
    [ObservableProperty] private double _potPosition = 0.5;
    [ObservableProperty] private bool _isSwitchClosed;
    [ObservableProperty] private string _firmwarePath = "";

    [ObservableProperty] private bool _hasSelection;
    [ObservableProperty] private bool _showResistance;
    [ObservableProperty] private bool _showVoltage;
    [ObservableProperty] private bool _showCapacitance;
    [ObservableProperty] private bool _showLedOptions;
    [ObservableProperty] private bool _showLcdOptions;
    [ObservableProperty] private bool _showBeta;
    [ObservableProperty] private bool _showPotentiometer;
    [ObservableProperty] private bool _showSwitch;
    [ObservableProperty] private bool _showArduino;

    public ObservableCollection<string> LedColorOptions { get; } = ["Red", "Green", "Blue", "Yellow"];
    public ObservableCollection<string> LcdColorOptions { get; } = ["Green", "Blue"];

    [ObservableProperty] private bool _isSketchEditorExpanded = true;
    [ObservableProperty] private bool _isBottomDrawerExpanded = true;
    [ObservableProperty] private string _sketchCode = ComponentCatalog.DefaultBlinkSketch;
    [ObservableProperty] private string _compilerLog = "Compiler ready. Edit Arduino sketch and click Compile & Upload.";
    [ObservableProperty] private string _serialTerminalText = "";
    [ObservableProperty] private string _serialTxInput = "";
    [ObservableProperty] private int _selectedBaudRate = 9600;
    [ObservableProperty] private bool _serialAutoScroll = true;

    [ObservableProperty] private double _scopeVoltsPerDiv = 1.0;
    [ObservableProperty] private double _scopeMsPerDiv = 5.0;
    [ObservableProperty] private double _scopeTriggerVolts = 2.5;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ScopeTriggerEdgeLabel))]
    private bool _scopeTriggerRising = true;
    [ObservableProperty] private bool _scopeFrozen;

    public string ScopeTriggerEdgeLabel => ScopeTriggerRising ? "Edge: Rising" : "Edge: Falling";

    public ObservableCollection<double> ScopeVoltsOptions { get; } = [0.5, 1.0, 2.0, 5.0];
    public ObservableCollection<double> ScopeMsOptions { get; } = [1.0, 2.0, 5.0, 10.0, 25.0, 50.0];

    [ObservableProperty] private string? _selectedDemo;

    public ObservableCollection<string> DemoNames { get; } =
    [
        "01_LED_Interactive_And_Burnout",
        "02_Arduino_Uno_Blink",
        "03_Arduino_Servo_LCD_Scope"
    ];

    public ObservableCollection<int> BaudRates { get; } = [9600, 19200, 38400, 57600, 115200];

    public event Action<SchematicDocument>? DocumentReplaced;
    public event Action? CanvasRefreshRequested;
    public event Action? ZoomToFitRequested;
    public event Action<string>? ToolModeChanged;
    public event Action<string?>? PendingPlacementRequested;
    public event Action? SimulationToggleRequested;
    public event Action? SimulationStepRequested;
    public event Action? SimulationResetRequested;
    public event Action<ScopeSampleBatch>? ScopeBatchArrived;
    public event Action? ScopeMetadataChanged;
    public event Action? RenderSettingsChanged;
    public event Action<double>? ZoomStepRequested;
    public event Action? RotateSelectedRequested;
    public event Action? DeleteSelectedRequested;
    public event Action? ScopeClearSamplesRequested;

    public MainWindowViewModel()
    {
        UserComponentLibraryStore.LoadAndRegisterAll();
        ComponentVisualRegistry.Shared.PreloadAll();
        _allPaletteItems = [];
        ReloadPaletteCatalog();
        _simService.AttachMcuHost(_mcuHost);
        _simService.SnapshotPublished += _ => Interlocked.Exchange(ref _snapshotDocumentVersion, Interlocked.Read(ref _documentVersion));
        _simService.UartOutputReceived += OnUartOutputReceived;
        _simService.ScopeSamplesPublished += batch => ScopeBatchArrived?.Invoke(batch);
        LoadDefaultWorkspaceCircuit();
        _simService.SetDocument(Document, resetBurnoutAndTime: true);
        AiAssistant = new AiAssistantViewModel(new MainWindowWorkspaceAccessor(this));
        InitializeWorkspaceExtensions();
    }

    public void ReloadPaletteCatalog()
    {
        _allPaletteItems.Clear();
        foreach (var t in ComponentCatalog.GetAllIncludingCustom())
        {
            var (specLine, bucket) = GetComponentSpecMeta(t);
            var notice = ComponentLibraryViewModel.ArtworkNotice(t.DefaultProperties, t.CustomSvgMarkup);
            if (notice.Length > 0) specLine = notice;
            _allPaletteItems.Add(new ComponentPaletteItem
            {
                TypeId = t.TypeId,
                DisplayName = t.DisplayName,
                Category = t.Category,
                Subtitle = t.IsUserCustom
                    ? $"{(string.IsNullOrWhiteSpace(t.PackageFootprint) ? "CUSTOM" : t.PackageFootprint)} • {t.Pins.Count} pins"
                    : GetPaletteSubtitle(t.TypeId),
                SpecLine = specLine,
                PinCountBadge = $"{t.Pins.Count}P",
                IsCustomPart = t.IsUserCustom,
                Has3DModel = !string.IsNullOrWhiteSpace(t.Model3DPath) || !t.IsUserCustom,
                FilterBucket = bucket,
                Thumbnail = ComponentVisualRegistry.Shared.GetThumbnail(t.TypeId)
            });
        }
        RebuildPaletteGroups();
    }

    private void OnUartOutputReceived(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            string entry = SerialShowTimestamps
                ? $"[{DateTime.Now:HH:mm:ss}] {text}"
                : text;
            string combined = SerialTerminalText + entry;
            if (combined.Length > 12000)
                combined = combined[^10000..];
            SerialTerminalText = combined;
        });
    }

    public SimulationService Simulation => _simService;
    public SimSnapshot LatestSnapshot => _simService.LatestSnapshot;
    public long DocumentVersion => Interlocked.Read(ref _documentVersion);
    public long SnapshotDocumentVersion => Interlocked.Read(ref _snapshotDocumentVersion);

    public void RequestCanvasRefresh()
    {
        CanvasRefreshRequested?.Invoke();
        ScopeMetadataChanged?.Invoke();
    }

    public void SetSimulationRunning(bool run)
    {
        if (run && !_simService.IsRunning)
        {
            _simService.SetDocument(Document, resetBurnoutAndTime: false);
            _simService.Start();
            IsSimRunning = true;
            StatusText = "Simulation running (100 µs transient co-sim)";
            SimulationToggleRequested?.Invoke();
        }
        else if (!run && _simService.IsRunning)
        {
            _simService.Pause();
            IsSimRunning = false;
            StatusText = "Simulation paused";
            SimulationToggleRequested?.Invoke();
        }
    }

    public SimSnapshot StepSimulationOnce()
    {
        StepSimulation();
        return LatestSnapshot;
    }

    public void ResetSimulationState() => ResetSimulation();

    public void UploadFirmwareToMcu(string componentId, string? intelHexText, string? firmwarePath)
    {
        _mcuHost.UploadCompiledFirmware(componentId, intelHexText, firmwarePath);
        _simService.Reset();
        SerialTerminalText = "";
        UpdateFromSnapshot(_simService.LatestSnapshot);
        SimulationResetRequested?.Invoke();
    }

    public bool CanUndo => _undoRedo.CanUndo;
    public bool CanRedo => _undoRedo.CanRedo;

    partial void OnSearchQueryChanged(string value) => RebuildPaletteGroups();

    partial void OnIsSelectToolChanged(bool value)
    {
        if (!value) return;
        IsWireTool = false;
        IsProbeTool = false;
        ToolModeChanged?.Invoke("Select");
    }

    partial void OnIsWireToolChanged(bool value)
    {
        if (!value) return;
        IsSelectTool = false;
        IsProbeTool = false;
        ToolModeChanged?.Invoke("Wire");
    }

    partial void OnIsProbeToolChanged(bool value)
    {
        if (!value) return;
        IsSelectTool = false;
        IsWireTool = false;
        ToolModeChanged?.Invoke("Probe");
    }

    public void CaptureUndoSnapshot()
    {
        _undoRedo.PushUndoState(Document);
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
    }

    public void RefreshUndoRedoState()
    {
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
    }

    public void SetSelectedComponent(ElectronicComponent? component)
    {
        SelectedComponent = component;
        HasSelection = component is not null;

        if (component is null)
        {
            SelectedTypeName = "No selection";
            SelectedDesignator = "";
            SelectedTelemetryText = "";
            ArtworkWarning = "";
            ShowSensorInputs = ShowUnmodeled = false;
            SensorDescription = "";
            ShowResistance = ShowVoltage = ShowCapacitance = ShowLedOptions = ShowLcdOptions = ShowBeta = ShowPotentiometer = ShowSwitch = ShowArduino = false;
            return;
        }

        SelectedTypeName = component.DisplayName;
        SelectedDesignator = component.Designator;

        string behavior = component.GetString(ComponentPropertyKeys.SimBehavior, "").ToLowerInvariant();
        ArtworkWarning = ComponentLibraryViewModel.ArtworkNotice(component.Properties, component.GetString(ComponentPropertyKeys.CustomSvgMarkup));
        string model = ImportedModels.Resolve(component);
        ShowSensorInputs = model is "dht11" or "dht22" or "hdc1080";
        ShowUnmodeled = model == "ic_passthrough";
        SensorDescription = model switch
        {
            "dht11" => "Simulated DHT11 • 0–50 °C, 20–90% RH (whole numbers)",
            "dht22" => "Simulated DHT22 • −40–80 °C, 0–100% RH",
            "hdc1080" => "Simulated HDC1080 • −40–125 °C, 0–100% RH. Built-in Wire only, A4/A5, address 0x40.",
            "lm7805" => "Simulated 5 V regulator • 2 V dropout. No thermal or current limiting.",
            _ => ""
        };
        if (ShowSensorInputs)
        {
            var sample = EnvironmentSample.Read(component);
            TemperatureInput = (sample.TemperatureTenths / 10.0).ToString(CultureInfo.InvariantCulture);
            HumidityInput = (sample.HumidityTenths / 10.0).ToString(CultureInfo.InvariantCulture);
        }
        ShowResistance = component.TypeId is "resistor" or "potentiometer" || behavior == "resistor";
        ShowVoltage = component.TypeId is "dc_source" || behavior == "dc_source";
        ShowCapacitance = component.TypeId is "capacitor" || behavior == "capacitor";
        ShowLedOptions = component.TypeId is "led_red" or "led_green" or "led_blue" or "led_yellow" || behavior == "led";
        ShowLcdOptions = component.TypeId is "lcd_16x2";
        ShowBeta = component.TypeId is "npn_2n2222";
        ShowPotentiometer = component.TypeId is "potentiometer";
        ShowSwitch = component.TypeId is "toggle_switch" or "push_button" || behavior == "switch";
        ShowArduino = component.TypeId is "arduino_uno";

        string fp = component.GetString(ComponentPropertyKeys.PackageFootprint, "");
        if (string.IsNullOrWhiteSpace(fp))
            fp = ComponentCatalog.Get(component.TypeId)?.PackageFootprint ?? $"{component.Pins.Count}-Pin";
        SelectedFootprintText = string.IsNullOrWhiteSpace(fp) ? "Package: Standard" : $"Package: {fp}";

        string m3d = component.GetString(ComponentPropertyKeys.Model3DPath, "");
        SelectedModel3DText = string.IsNullOrWhiteSpace(m3d)
            ? "3D Model: Procedural PCB"
            : $"3D: {Path.GetFileName(m3d)}";

        if (ShowResistance)
            ResistanceInput = component.GetDouble(ComponentPropertyKeys.ResistanceOhms, 220).ToString("G10", CultureInfo.InvariantCulture);
        if (ShowVoltage)
            VoltageInput = component.GetDouble(ComponentPropertyKeys.VoltageVolts, 5).ToString("G10", CultureInfo.InvariantCulture);
        if (ShowCapacitance)
            CapacitanceInput = (component.GetDouble(ComponentPropertyKeys.CapacitanceFarads, 0.0001) * 1e6).ToString("G10", CultureInfo.InvariantCulture);
        if (ShowLedOptions)
        {
            SelectedLedColor = component.GetString(ComponentPropertyKeys.Color, "Red");
            LedForwardVoltageInput = component.GetDouble(ComponentPropertyKeys.ForwardVoltage, 1.85).ToString("G10", CultureInfo.InvariantCulture);
            LedMaxCurrentMaInput = component.GetDouble(ComponentPropertyKeys.MaxCurrentMa, 40.0).ToString("G10", CultureInfo.InvariantCulture);
        }
        if (ShowLcdOptions)
            SelectedLcdColor = component.GetString(ComponentPropertyKeys.Color, "Green");
        if (ShowBeta)
            TransistorBetaInput = component.GetDouble(ComponentPropertyKeys.Beta, 200.0).ToString("G10", CultureInfo.InvariantCulture);
        if (ShowPotentiometer)
            PotPosition = component.GetDouble(ComponentPropertyKeys.PotentiometerPosition, 0.5);
        if (ShowSwitch)
            IsSwitchClosed = component.GetBool(ComponentPropertyKeys.IsClosed, component.TypeId == "toggle_switch");
        if (ShowArduino)
        {
            FirmwarePath = component.GetString(ComponentPropertyKeys.FirmwarePath);
            var code = component.GetString(ComponentPropertyKeys.SketchCode);
            if (!string.IsNullOrWhiteSpace(code))
                SketchCode = code;
        }

        UpdateSelectedTelemetry(_simService.LatestSnapshot);
    }

    partial void OnShowGridChanged(bool value) => RenderSettingsChanged?.Invoke();
    partial void OnSnapToGridChanged(bool value) => RenderSettingsChanged?.Invoke();
    partial void OnShowVoltageColorsChanged(bool value) => RenderSettingsChanged?.Invoke();
    partial void OnShowCurrentFlowChanged(bool value) => RenderSettingsChanged?.Invoke();
    partial void OnShowGlowEffectsChanged(bool value) => RenderSettingsChanged?.Invoke();
    partial void OnShowComponentTelemetryChanged(bool value) => RenderSettingsChanged?.Invoke();
    partial void OnShowPinNamesOnHoverChanged(bool value) => RenderSettingsChanged?.Invoke();
    partial void OnScopePhosphorGlowChanged(bool value) => RenderSettingsChanged?.Invoke();
    partial void OnSelectedBaudRateChanged(int value) => StatusText = $"Serial Monitor baud rate set to {value} bps";

    public void UpdateZoomPercent(double zoom)
    {
        ZoomPercentText = $"{Math.Round(zoom * 100.0):0}%";
    }

    partial void OnSimulationSpeedChanged(double value)
    {
        _simService.SpeedMultiplier = value;
    }

    partial void OnPotPositionChanged(double value)
    {
        if (SelectedComponent?.TypeId != "potentiometer") return;
        SelectedComponent.SetDouble(ComponentPropertyKeys.PotentiometerPosition, Math.Clamp(value, 0.0, 1.0));
        _simService.NotifyInteractiveControlChanged();
        CanvasRefreshRequested?.Invoke();
    }

    partial void OnIsSwitchClosedChanged(bool value)
    {
        if (SelectedComponent is null) return;
        bool isSwitch = SelectedComponent.TypeId is "toggle_switch" or "push_button" ||
                        string.Equals(SelectedComponent.GetString(ComponentPropertyKeys.SimBehavior), "switch", StringComparison.OrdinalIgnoreCase);
        if (!isSwitch) return;
        SelectedComponent.SetBool(ComponentPropertyKeys.IsClosed, value);
        _simService.NotifyInteractiveControlChanged();
        CanvasRefreshRequested?.Invoke();
    }

    partial void OnSketchCodeChanged(string value)
    {
        var uno = SelectedComponent?.TypeId == "arduino_uno"
            ? SelectedComponent
            : Document.Components.FirstOrDefault(c => c.TypeId == "arduino_uno");
        uno?.SetString(ComponentPropertyKeys.SketchCode, value);
        UpdateFirmwareLineMetrics();
    }

    partial void OnCompilerLogChanged(string value) => RefreshCompilerDiagnosticLines();

    [RelayCommand]
    private void ApplyInspectorProperties()
    {
        if (SelectedComponent is null) return;
        double temperature = 0, humidity = 0;
        var model = ImportedModels.Resolve(SelectedComponent);
        if (ShowSensorInputs && (!double.TryParse(TemperatureInput, NumberStyles.Float, CultureInfo.InvariantCulture, out temperature)
            || !double.TryParse(HumidityInput, NumberStyles.Float, CultureInfo.InvariantCulture, out humidity)
            || !double.IsFinite(temperature) || !double.IsFinite(humidity)
            || (model == "dht11" ? temperature is < 0 or > 50 || humidity is < 20 or > 90
                || temperature != Math.Truncate(temperature) || humidity != Math.Truncate(humidity)
                : temperature < -40 || temperature > (model == "dht22" ? 80 : 125) || humidity is < 0 or > 100
                || temperature != Math.Round(temperature, 1) || humidity != Math.Round(humidity, 1))))
        {
            StatusText = "Check the simulated values and ranges. Use at most one decimal for DHT22 and HDC1080.";
            return;
        }
        CaptureUndoSnapshot();
        if (ShowSensorInputs)
        {
            SelectedComponent.SetDouble(Dht11Settings.TemperatureKey, temperature);
            SelectedComponent.SetDouble(Dht11Settings.HumidityKey, humidity);
        }

        if (!string.IsNullOrWhiteSpace(SelectedDesignator))
            SelectedComponent.Designator = SelectedDesignator.Trim();

        if (ShowResistance && double.TryParse(ResistanceInput, NumberStyles.Float, CultureInfo.InvariantCulture, out double ohms) && ohms > 0)
            SelectedComponent.SetDouble(ComponentPropertyKeys.ResistanceOhms, ohms);

        if (ShowVoltage && double.TryParse(VoltageInput, NumberStyles.Float, CultureInfo.InvariantCulture, out double volts))
            SelectedComponent.SetDouble(ComponentPropertyKeys.VoltageVolts, volts);

        if (ShowCapacitance && double.TryParse(CapacitanceInput, NumberStyles.Float, CultureInfo.InvariantCulture, out double uF) && uF > 0)
            SelectedComponent.SetDouble(ComponentPropertyKeys.CapacitanceFarads, uF * 1e-6);

        if (ShowLedOptions)
        {
            SelectedComponent.SetString(ComponentPropertyKeys.Color, SelectedLedColor);
            if (double.TryParse(LedForwardVoltageInput, NumberStyles.Float, CultureInfo.InvariantCulture, out double vf) && vf is >= 0.5 and <= 6.0)
                SelectedComponent.SetDouble(ComponentPropertyKeys.ForwardVoltage, vf);
            if (double.TryParse(LedMaxCurrentMaInput, NumberStyles.Float, CultureInfo.InvariantCulture, out double maxMa) && maxMa is >= 1.0 and <= 500.0)
                SelectedComponent.SetDouble(ComponentPropertyKeys.MaxCurrentMa, maxMa);
            if (!ComponentCatalog.IsCustom(SelectedComponent.TypeId))
            {
                SelectedComponent.TypeId = $"led_{SelectedLedColor.ToLowerInvariant()}";
                SelectedComponent.DisplayName = $"{SelectedLedColor} LED";
                SelectedTypeName = SelectedComponent.DisplayName;
            }
        }

        if (ShowLcdOptions)
            SelectedComponent.SetString(ComponentPropertyKeys.Color, SelectedLcdColor);

        if (ShowBeta && double.TryParse(TransistorBetaInput, NumberStyles.Float, CultureInfo.InvariantCulture, out double beta) && beta is >= 10 and <= 2000)
            SelectedComponent.SetDouble(ComponentPropertyKeys.Beta, beta);

        Interlocked.Increment(ref _documentVersion);
        _simService.NotifyTopologyOrValueChanged();
        CanvasRefreshRequested?.Invoke();
        StatusText = $"Updated {SelectedComponent.Designator}";
    }

    [RelayCommand]
    private void ToggleSettings() => IsSettingsExpanded = !IsSettingsExpanded;

    [RelayCommand]
    private void ResetSettings()
    {
        ShowGrid = true;
        SnapToGrid = true;
        ShowVoltageColors = true;
        ShowCurrentFlow = true;
        ShowGlowEffects = true;
        ShowComponentTelemetry = true;
        ShowPinNamesOnHover = true;
        ScopePhosphorGlow = true;
        SimulationSpeed = 1.0;
        StatusText = "Restored default workspace & simulation settings";
    }

    [RelayCommand]
    private void ZoomIn() => ZoomStepRequested?.Invoke(1.2);

    [RelayCommand]
    private void ZoomOut() => ZoomStepRequested?.Invoke(1.0 / 1.2);

    [RelayCommand]
    private void RotateSelected() => RotateSelectedRequested?.Invoke();

    [RelayCommand]
    private void DeleteSelected() => DeleteSelectedRequested?.Invoke();

    [RelayCommand]
    private void ToggleTriggerEdge()
    {
        ScopeTriggerRising = !ScopeTriggerRising;
        RenderSettingsChanged?.Invoke();
    }

    [RelayCommand]
    private void AutoScaleScope()
    {
        ScopeVoltsPerDiv = 1.0;
        ScopeMsPerDiv = 5.0;
        ScopeTriggerVolts = 2.5;
        ScopeTriggerRising = true;
        ScopeFrozen = false;
        RenderSettingsChanged?.Invoke();
        StatusText = "Oscilloscope auto-scaled (1 V/div, 5 ms/div, Rising 2.5V)";
    }

    [RelayCommand]
    private void ClearScopeSamples()
    {
        ScopeClearSamplesRequested?.Invoke();
        StatusText = "Cleared oscilloscope capture buffer";
    }

    [RelayCommand]
    private void Undo()
    {
        var prev = _undoRedo.Undo(Document);
        if (prev is null) return;
        Document = prev;
        Interlocked.Increment(ref _documentVersion);
        SetSelectedComponent(null);
        DocumentReplaced?.Invoke(Document);
        _simService.SetDocument(Document, resetBurnoutAndTime: false);
        RefreshUndoRedoState();
        StatusText = "Undid last edit";
    }

    [RelayCommand]
    private void Redo()
    {
        var next = _undoRedo.Redo(Document);
        if (next is null) return;
        Document = next;
        Interlocked.Increment(ref _documentVersion);
        SetSelectedComponent(null);
        DocumentReplaced?.Invoke(Document);
        _simService.SetDocument(Document, resetBurnoutAndTime: false);
        RefreshUndoRedoState();
        StatusText = "Redid edit";
    }

    [RelayCommand]
    private void NewCircuit()
    {
        CaptureUndoSnapshot();
        Document = new SchematicDocument { Title = "New Circuit" };
        Interlocked.Increment(ref _documentVersion);
        SetSelectedComponent(null);
        DocumentReplaced?.Invoke(Document);
        _simService.SetDocument(Document, resetBurnoutAndTime: true);
        ZoomToFitRequested?.Invoke();
        StatusText = "Created empty schematic";
    }

    [RelayCommand]
    private void ZoomToFit() => ZoomToFitRequested?.Invoke();

    [RelayCommand]
    private void PlaceComponent(string? typeId)
    {
        if (string.IsNullOrEmpty(typeId)) return;
        IsSelectTool = true;
        PendingPlacementRequested?.Invoke(typeId);
        StatusText = $"Click on canvas to place {ComponentCatalog.Get(typeId)?.DisplayName ?? typeId} (Esc to cancel)";
    }

    [RelayCommand]
    private void PlayPause()
    {
        if (_simService.IsRunning)
        {
            _simService.Pause();
            IsSimRunning = false;
            StatusText = "Simulation paused";
        }
        else
        {
            _simService.SetDocument(Document, resetBurnoutAndTime: false);
            _simService.Start();
            IsSimRunning = true;
            StatusText = "Simulation running (100 µs transient co-sim)";
        }
        SimulationToggleRequested?.Invoke();
    }

    [RelayCommand]
    private void StepSimulation()
    {
        if (_simService.IsRunning)
        {
            _simService.Pause();
            IsSimRunning = false;
        }
        _simService.SetDocument(Document, resetBurnoutAndTime: false);
        var snap = _simService.StepOnce();
        UpdateFromSnapshot(snap);
        SimulationStepRequested?.Invoke();
    }

    [RelayCommand]
    private void ResetSimulation()
    {
        _simService.Reset();
        IsSimRunning = _simService.IsRunning;
        UpdateFromSnapshot(_simService.LatestSnapshot);
        StatusText = "Simulation reset";
        SimulationResetRequested?.Invoke();
    }

    public void UpdateFromSnapshot(SimSnapshot snap)
    {
        double ms = snap.SimTimeSeconds * 1000.0;
        SimTimeText = ms >= 1000.0 ? $"{snap.SimTimeSeconds:0.00} s" : $"{ms:000.0} ms";
        HasSimFault = !string.IsNullOrEmpty(snap.FaultMessage);

        if (IsSimRunning != _simService.IsRunning)
            IsSimRunning = _simService.IsRunning;

        if (HasSimFault)
            StatusText = snap.FaultMessage!;

        UpdateSelectedTelemetry(snap);
        UpdateSelectedHeroAndTelemetryCards(snap);
        RefreshDiagnosticsTables(snap);
    }

    private void UpdateSelectedTelemetry(SimSnapshot snap)
    {
        UpdateSelectedHeroAndTelemetryCards(snap);
        if (SelectedComponent is null)
        {
            SelectedTelemetryText = "";
            return;
        }

        if (snap.States.TryGetValue(SelectedComponent.Id, out var st))
        {
            if (SelectedComponent.TypeId.StartsWith("led_", StringComparison.OrdinalIgnoreCase))
            {
                SelectedTelemetryText = st.IsBurnedOut
                    ? $"BURNED OUT • Overcurrent fault!"
                    : $"I = {st.CurrentAmps * 1000.0:0.0} mA  |  Vf = {st.VoltageDrop:0.00} V  |  P = {st.PowerWatts * 1000.0:0.0} mW";
                return;
            }
            if (SelectedComponent.TypeId == "servo_sg90")
            {
                SelectedTelemetryText = $"Angle = {st.ServoAngleDeg:0.0}°  |  I = {(snap.ComponentCurrents.GetValueOrDefault(SelectedComponent.Id) * 1000.0):0.0} mA";
                return;
            }
            if (SelectedComponent.TypeId == "arduino_uno")
            {
                SelectedTelemetryText = $"PWR: {(st.PowerLedOn ? "ON" : "OFF")}  |  D13: {(st.Pin13LedOn ? "HIGH" : "LOW")}  |  TX/RX: {(st.TxLedOn || st.RxLedOn ? "ACTIVE" : "IDLE")}";
                return;
            }
        }

        if (snap.ComponentCurrents.TryGetValue(SelectedComponent.Id, out double amps))
        {
            SelectedTelemetryText = $"Current = {amps * 1000.0:0.00} mA";
        }
        else
        {
            SelectedTelemetryText = "Idle / Connected";
        }
    }

    private static string GetPaletteSubtitle(string typeId) => typeId switch
    {
        "arduino_uno" => "ATmega328P • 16 MHz • UART/PWM",
        "dc_source" => "Regulated DC Supply",
        "ground" => "0 V Reference (Net_0)",
        "resistor" => "Axial • Color Bands",
        "capacitor" => "Polarized • Transient IC",
        "npn_2n2222" => "NPN BJT • Beta 200",
        "led_red" => "Vf 1.85 V • Max 40 mA",
        "led_green" => "Vf 2.15 V • Max 40 mA",
        "led_blue" => "Vf 3.05 V • Max 40 mA",
        "led_yellow" => "Vf 2.05 V • Max 40 mA",
        "push_button" => "Momentary NO Tactile",
        "toggle_switch" => "SPST Latching Switch",
        "potentiometer" => "3-Pin Rotary Wiper",
        "servo_sg90" => "50 Hz PWM • 0°–180°",
        "lcd_16x2" => "HD44780 4/8-Bit Backlit",
        _ => "Electronic Part"
    };

    public void NotifyCircuitEdited()
    {
        Interlocked.Increment(ref _documentVersion);
        HasUnsavedChanges = true;
        _simService.SetDocument(Document, resetBurnoutAndTime: false);
        RefreshCircuitSummaryCounts();
        RefreshUndoRedoState();
    }

    public void NotifyInteractiveControlChanged(ElectronicComponent comp)
    {
        if (SelectedComponent is not null && string.Equals(SelectedComponent.Id, comp.Id, StringComparison.Ordinal))
        {
            if (comp.TypeId == "potentiometer")
                PotPosition = comp.GetDouble(ComponentPropertyKeys.PotentiometerPosition, 0.5);
            else if (comp.TypeId is "toggle_switch" or "push_button")
                IsSwitchClosed = comp.GetBool(ComponentPropertyKeys.IsClosed, false);
        }
        _simService.NotifyInteractiveControlChanged();
    }

    [RelayCommand]
    private void ToggleSketchEditor() => IsSketchEditorExpanded = !IsSketchEditorExpanded;

    [RelayCommand]
    private void ToggleBottomDrawer()
    {
        IsBottomDrawerExpanded = !IsBottomDrawerExpanded;
        Layout.IsBottomConsoleExpanded = IsBottomDrawerExpanded;
    }

    [RelayCommand]
    private async Task CompileAndUploadAsync()
    {
        var uno = SelectedComponent?.TypeId == "arduino_uno"
            ? SelectedComponent
            : Document.Components.FirstOrDefault(c => c.TypeId == "arduino_uno");

        if (uno is null)
        {
            CompilerLog = "No Arduino Uno R3 found in the active schematic.";
            return;
        }

        uno.SetString(ComponentPropertyKeys.SketchCode, SketchCode);
        uno.SetString(ComponentPropertyKeys.FirmwarePath, "");
        FirmwarePath = "";
        IsCompilingFirmware = true;
        CompilerLog = "Compiling sketch for virtual ATmega328P (Arduino Uno R3)...";
        RefreshCompilerDiagnosticLines();

        try
        {
            var result = await ArduinoCompilerService.CompileSketchAsync(SketchCode);
            CompilerLog = result.LogOutput;
            if (!result.Success) return;

            bool wasRunning = _simService.IsRunning;
            if (wasRunning) _simService.Pause();

            _mcuHost.UploadCompiledFirmware(uno.Id, result.IntelHexText, result.FirmwareFilePath);
            _simService.Reset();
            SerialTerminalText = "";
            if (wasRunning || !_simService.IsRunning)
            {
                _simService.Start();
                IsSimRunning = true;
                SimulationToggleRequested?.Invoke();
            }
            StatusText = $"Loaded compiled firmware into virtual {uno.Designator} ({(result.UsedArduinoCli ? "arduino-cli" : "Built-in AVR")})";
        }
        finally
        {
            IsCompilingFirmware = false;
            RefreshCompilerDiagnosticLines();
        }
    }

    public void ToggleOrAttachProbe(ProbeTargetKind kind, string targetId, Point2D worldPos)
    {
        var existing = Document.Probes.FirstOrDefault(p => p.TargetKind == kind && string.Equals(p.TargetId, targetId, StringComparison.Ordinal));
        CaptureUndoSnapshot();
        if (existing is not null)
        {
            Document.Probes.Remove(existing);
            StatusText = $"Removed probe {existing.Label}";
        }
        else
        {
            var used = Document.Probes.Select(p => p.ChannelIndex).ToHashSet();
            int ch = 0;
            while (used.Contains(ch) && ch < 4) ch++;
            if (ch >= 4) ch = Document.Probes.Count % 4;
            Document.Probes.RemoveAll(p => p.ChannelIndex == ch);

            string[] hexColors = ["#38BDF8", "#F59E0B", "#34D399", "#F472B6"];
            var probe = new Probe
            {
                ChannelIndex = ch,
                Label = $"CH{ch + 1}",
                TargetKind = kind,
                TargetId = targetId,
                ColorHex = hexColors[ch],
                WorldX = worldPos.X,
                WorldY = worldPos.Y
            };
            Document.Probes.Add(probe);
            IsBottomDrawerExpanded = true;
            StatusText = $"Attached {probe.Label} oscilloscope probe";
        }
        CanvasRefreshRequested?.Invoke();
        ScopeMetadataChanged?.Invoke();
        RefreshUndoRedoState();
    }

    [RelayCommand]
    private void ClearProbes()
    {
        if (Document.Probes.Count == 0) return;
        CaptureUndoSnapshot();
        Document.Probes.Clear();
        CanvasRefreshRequested?.Invoke();
        ScopeMetadataChanged?.Invoke();
        RefreshUndoRedoState();
        StatusText = "Cleared oscilloscope probes";
    }

    public void SendSerialText(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        _mcuHost.EnqueueUartInput(text + "\n");
    }

    public void NotifyFirmwareFileSelected(ElectronicComponent uno, string path)
    {
        uno.SetString(ComponentPropertyKeys.FirmwarePath, path);
        FirmwarePath = path;
        _mcuHost.UploadCompiledFirmware(uno.Id, null, path);
        _simService.Reset();
        CompilerLog = $"Loaded external firmware: {Path.GetFileName(path)}";
        StatusText = $"Firmware loaded onto {uno.Designator}";
    }

    [RelayCommand]
    private void ClearSerial() => SerialTerminalText = "";

    public void Attach3DModelToSelectedComponent(string path)
    {
        if (SelectedComponent is null) return;
        CaptureUndoSnapshot();
        SelectedComponent.SetString(ComponentPropertyKeys.Model3DPath, path);
        SelectedModel3DText = $"3D: {Path.GetFileName(path)}";
        RefreshUndoRedoState();
        StatusText = $"Attached 3D model {Path.GetFileName(path)} to {SelectedComponent.Designator}";
    }

    public void LoadDocument(SchematicDocument doc, string status)
    {
        _undoRedo.Clear();
        bool loadedEmbeddedCustom = false;
        foreach (var comp in doc.Components)
        {
            if (ComponentCatalog.Get(comp.TypeId) is null)
            {
                string svg = comp.GetString(ComponentPropertyKeys.CustomSvgMarkup);
                if (!string.IsNullOrWhiteSpace(svg))
                {
                    ComponentCatalog.RegisterCustom(new ComponentTemplate
                    {
                        TypeId = comp.TypeId,
                        DisplayName = string.IsNullOrWhiteSpace(comp.DisplayName) ? comp.TypeId : comp.DisplayName,
                        Category = "Custom Parts",
                        DesignatorPrefix = new string(comp.Designator.TakeWhile(char.IsLetter).ToArray()) is { Length: > 0 } pfx ? pfx : "U",
                        Width = comp.Width,
                        Height = comp.Height,
                        OriginX = comp.OriginX,
                        OriginY = comp.OriginY,
                        Pins = comp.Pins,
                        DefaultProperties = comp.Properties,
                        CustomSvgMarkup = svg,
                        PackageFootprint = comp.GetString(ComponentPropertyKeys.PackageFootprint),
                        Model3DPath = comp.GetString(ComponentPropertyKeys.Model3DPath),
                        IsUserCustom = true
                    });
                    ComponentVisualRegistry.Shared.RefreshCustomVisual(comp.TypeId);
                    loadedEmbeddedCustom = true;
                }
            }
        }
        if (loadedEmbeddedCustom) ReloadPaletteCatalog();

        Document = doc;
        Interlocked.Increment(ref _documentVersion);
        HasUnsavedChanges = false;
        SetSelectedComponent(null);
        var uno = doc.Components.FirstOrDefault(c => c.TypeId == "arduino_uno");
        if (uno is not null)
        {
            var code = uno.GetString(ComponentPropertyKeys.SketchCode);
            if (!string.IsNullOrWhiteSpace(code)) SketchCode = code;
            FirmwarePath = uno.GetString(ComponentPropertyKeys.FirmwarePath);
        }
        DocumentReplaced?.Invoke(Document);
        _simService.SetDocument(Document, resetBurnoutAndTime: true);
        RefreshCircuitSummaryCounts();
        ScopeMetadataChanged?.Invoke();
        RefreshUndoRedoState();
        ZoomToFitRequested?.Invoke();
        StatusText = status;
    }

    public void SaveDocumentToPath(string path)
    {
        SchematicSerializer.SaveToFile(Document, path);
        HasUnsavedChanges = false;
        Layout.RecordRecentFile(path);
        StatusText = $"Saved schematic to {Path.GetFileName(path)}";
    }

    public void LoadDocumentFromPath(string path)
    {
        var doc = SchematicSerializer.LoadFromFile(path);
        Layout.RecordRecentFile(path);
        LoadDocument(doc, $"Loaded {Path.GetFileName(path)}");
    }

    public void LoadDemoByName(string? demoName)
    {
        if (string.IsNullOrWhiteSpace(demoName)) return;
        string path = Path.Combine(AppContext.BaseDirectory, "Assets", "Demos", $"{demoName}.eflow");
        if (File.Exists(path))
        {
            LoadDocumentFromPath(path);
        }
        else
        {
            StatusText = $"Demo '{demoName}' will be loaded once bundled.";
        }
    }

    private void LoadDefaultWorkspaceCircuit()
    {
        string demo1 = Path.Combine(AppContext.BaseDirectory, "Assets", "Demos", "01_LED_Interactive_And_Burnout.eflow");
        if (File.Exists(demo1))
        {
            SelectedDemo = "01_LED_Interactive_And_Burnout";
            LoadDocumentFromPath(demo1);
            return;
        }

        // Starter interactive schematic for immediate visual feedback
        var doc = new SchematicDocument { Title = "EmbedSense Starter Circuit" };
        var v1 = ComponentCatalog.Create("dc_source", "V1", 100, 140);
        var sw1 = ComponentCatalog.Create("toggle_switch", "SW1", 200, 110);
        var r1 = ComponentCatalog.Create("resistor", "R1", 320, 120);
        var d1 = ComponentCatalog.Create("led_red", "D1", 460, 110);
        var gnd = ComponentCatalog.Create("ground", "GND1", 120, 260);
        doc.Components.AddRange([v1, sw1, r1, d1, gnd]);

        doc.Wires.Add(new Wire
        {
            StartPin = new PinRef(v1.Id, "POS"),
            EndPin = new PinRef(sw1.Id, "1"),
            Points = [v1.TryGetPinWorldPosition("POS")!.Value, new(140, 140), sw1.TryGetPinWorldPosition("1")!.Value]
        });
        doc.Wires.Add(new Wire
        {
            StartPin = new PinRef(sw1.Id, "2"),
            EndPin = new PinRef(r1.Id, "1"),
            Points = [sw1.TryGetPinWorldPosition("2")!.Value, r1.TryGetPinWorldPosition("1")!.Value]
        });
        doc.Wires.Add(new Wire
        {
            StartPin = new PinRef(r1.Id, "2"),
            EndPin = new PinRef(d1.Id, "A"),
            Points = [r1.TryGetPinWorldPosition("2")!.Value, d1.TryGetPinWorldPosition("A")!.Value]
        });
        doc.Wires.Add(new Wire
        {
            StartPin = new PinRef(d1.Id, "K"),
            EndPin = new PinRef(v1.Id, "NEG"),
            Points = [d1.TryGetPinWorldPosition("K")!.Value, new(540, 240), new(140, 240), v1.TryGetPinWorldPosition("NEG")!.Value]
        });
        doc.Wires.Add(new Wire
        {
            StartPin = new PinRef(v1.Id, "NEG"),
            EndPin = new PinRef(gnd.Id, "GND"),
            Points = [v1.TryGetPinWorldPosition("NEG")!.Value, gnd.TryGetPinWorldPosition("GND")!.Value]
        });

        Document = doc;
    }

    private void RebuildPaletteGroups()
    {
        string q = SearchQuery?.Trim() ?? "";
        string filterBucket = Layout.LibraryQuickFilter;
        bool userOnly = Layout.ActiveActivityMode == "UserLibrary";

        var filtered = _allPaletteItems.Where(i =>
        {
            if (userOnly && !i.IsCustomPart) return false;
            if (filterBucket != "All" && !string.Equals(i.FilterBucket, filterBucket, StringComparison.OrdinalIgnoreCase))
                return false;
            if (string.IsNullOrEmpty(q)) return true;
            return i.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                   i.Category.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                   i.TypeId.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                   i.SpecLine.Contains(q, StringComparison.OrdinalIgnoreCase);
        }).ToList();

        var groups = new ObservableCollection<ComponentPaletteGroup>();
        foreach (string cat in CategoryOrder)
        {
            var items = filtered.Where(i => string.Equals(i.Category, cat, StringComparison.OrdinalIgnoreCase)).ToList();
            if (items.Count > 0)
                groups.Add(new ComponentPaletteGroup { Category = cat, Items = items });
        }
        PaletteGroups = groups;
    }

    public void Dispose()
    {
        AiAssistant.Dispose();
        _simService.Dispose();
    }
}
