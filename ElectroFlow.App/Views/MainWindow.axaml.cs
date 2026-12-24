using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ElectroFlow.App.Controls;
using ElectroFlow.App.ViewModels;
using ElectroFlow.Core.Catalog;
using SkiaSharp;
using Svg.Skia;

namespace ElectroFlow.App.Views;

public partial class MainWindow : Window
{
    private MainWindowViewModel? _vm;
    private readonly DispatcherTimer _uiRefreshTimer;
    private readonly DispatcherTimer _toastTimer;
    private WindowState _preFullscreenState = WindowState.Normal;

    public MainWindow()
    {
        InitializeComponent();
        if (Screens.Primary is { } screen)
        {
            Width = Math.Clamp(screen.WorkingArea.Width / screen.Scaling - 32, MinWidth, Width);
            Height = Math.Clamp(screen.WorkingArea.Height / screen.Scaling - 32, MinHeight, Height);
        }
        TryAssignBrandWindowIcon();

        _uiRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _uiRefreshTimer.Tick += OnUiRefreshTick;

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.2) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            if (_vm is not null) _vm.IsToastVisible = false;
        };

        WireTitleBarAndSplitters();
        DataContextChanged += OnDataContextChanged;
        Closed += (_, _) =>
        {
            _uiRefreshTimer.Stop();
            _toastTimer.Stop();
            SchematicCanvas.Dispose();
            ConsoleDeck.Scope.Dispose();
        };
        SyncWindowChromeVisuals();
    }

    private void TryAssignBrandWindowIcon()
    {
        try
        {
            string svgPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Brand", "embedsense_logo.svg");
            if (!File.Exists(svgPath)) return;

            using var svg = new SKSvg();
            svg.Load(svgPath);
            if (svg.Picture is null) return;

            const int size = 64;
            using var bitmap = new SKBitmap(size, size, SKColorType.Bgra8888, SKAlphaType.Premul);
            using (var canvas = new SKCanvas(bitmap))
            {
                canvas.Clear(SKColors.Transparent);
                var bounds = svg.Picture.CullRect;
                if (bounds.Width > 0 && bounds.Height > 0)
                {
                    canvas.Scale(size / bounds.Width, size / bounds.Height);
                    canvas.DrawPicture(svg.Picture);
                }
            }

            using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            if (data is null) return;
            using var ms = new MemoryStream(data.ToArray());
            Icon = new WindowIcon(ms);
        }
        catch
        {
            // Non-fatal fallback if SVG rasterizer is unavailable
        }
    }

    private void WireTitleBarAndSplitters()
    {
        AppTitleBar.MinimizeRequested += () => WindowState = WindowState.Minimized;
        AppTitleBar.MaximizeRestoreRequested += ToggleMaximizeRestore;
        AppTitleBar.FullscreenRequested += ToggleFullscreen;
        AppTitleBar.CloseRequested += Close;
        AppTitleBar.DragMoveRequested += e =>
        {
            if (WindowState != WindowState.FullScreen)
                BeginMoveDrag(e);
        };

        LeftSplitter.DragCompleted += (_, _) =>
            _vm?.Layout.UpdateSplitterDimensions(MainColumnsGrid.ColumnDefinitions[1].ActualWidth, null, null);
        RightSplitter.DragCompleted += (_, _) =>
            _vm?.Layout.UpdateSplitterDimensions(null, MainColumnsGrid.ColumnDefinitions[5].ActualWidth, null);
        BottomConsoleSplitter.DragCompleted += (_, _) =>
            _vm?.Layout.UpdateSplitterDimensions(null, null, WorkspaceAreaGrid.RowDefinitions[2].ActualHeight);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == WindowStateProperty || change.Property == OffScreenMarginProperty)
            SyncWindowChromeVisuals();
    }

    private void SyncWindowChromeVisuals()
    {
        if (RootFrame is not null)
            RootFrame.Margin = WindowState == WindowState.Maximized ? OffScreenMargin : default;
        AppTitleBar?.SyncCaptionIcons(WindowState);
    }

    private void ToggleMaximizeRestore()
    {
        if (WindowState == WindowState.FullScreen)
        {
            WindowState = _preFullscreenState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            return;
        }
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void ToggleFullscreen()
    {
        if (WindowState == WindowState.FullScreen)
        {
            WindowState = _preFullscreenState == WindowState.FullScreen ? WindowState.Normal : _preFullscreenState;
        }
        else
        {
            _preFullscreenState = WindowState == WindowState.Minimized ? WindowState.Normal : WindowState;
            WindowState = WindowState.FullScreen;
        }
    }

    private void OnUiRefreshTick(object? sender, EventArgs e)
    {
        if (_vm is null) return;
        var snap = _vm.LatestSnapshot;
        SchematicCanvas.IsSimulationRunning = _vm.IsSimRunning;
        SchematicCanvas.UpdateSnapshot(snap);
        _vm.UpdateFromSnapshot(snap);
        ConsoleDeck.InvalidateScope();
        _vm.RefreshScopeChannelBadges(ch => ConsoleDeck.GetChannelReadout(ch));
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        DetachVmEvents();
        _vm = DataContext as MainWindowViewModel;
        if (_vm is null) return;

        SchematicCanvas.Document = _vm.Document;
        AttachVmEvents();
        SyncWorkspaceDimensionsFromLayout();
        ApplyMotionPreference(_vm.Layout.ReduceMotion);
    }

    private void DetachVmEvents()
    {
        if (_vm is null) return;
        _vm.DocumentReplaced -= OnDocumentReplaced;
        _vm.CanvasRefreshRequested -= OnCanvasRefreshRequested;
        _vm.ZoomToFitRequested -= OnZoomToFitRequested;
        _vm.ToolModeChanged -= OnToolModeChanged;
        _vm.PendingPlacementRequested -= OnPendingPlacementRequested;
        _vm.SimulationToggleRequested -= OnSimulationToggleRequested;
        _vm.SimulationStepRequested -= OnSimulationStepRequested;
        _vm.SimulationResetRequested -= OnSimulationResetRequested;
        _vm.ScopeBatchArrived -= OnScopeBatchArrived;
        _vm.ScopeMetadataChanged -= SyncScopeChannels;
        _vm.RenderSettingsChanged -= ApplyRenderSettings;
        _vm.ZoomStepRequested -= OnZoomStepRequested;
        _vm.RotateSelectedRequested -= OnRotateSelectedRequested;
        _vm.DeleteSelectedRequested -= OnDeleteSelectedRequested;
        _vm.ScopeClearSamplesRequested -= OnScopeClearSamplesRequested;
        _vm.OpenImportStudioRequested -= OnOpenImportStudioRequested;
        _vm.InspectSelected3DRequested -= OnInspectSelected3DRequested;
        _vm.InspectType3DRequested -= OnInspectType3DRequested;
        _vm.Attach3DModelRequested -= OnAttach3DModelRequested;
        _vm.BrowseFirmwareRequested -= OnBrowseFirmwareRequested;
        _vm.OpenFilePickerRequested -= OnOpenFilePickerRequested;
        _vm.SaveFilePickerRequested -= OnSaveFilePickerRequested;
        _vm.FocusCommandPaletteRequested -= OnFocusCommandPaletteRequested;
        _vm.PropertyChanged -= OnViewModelPropertyChanged;
        _vm.Layout.PropertyChanged -= OnLayoutPropertyChanged;
        _vm.Layout.FocusLibrarySearchRequested -= OnFocusLibrarySearchRequested;
        _vm.Layout.ReduceMotionChanged -= ApplyMotionPreference;
    }

    private void AttachVmEvents()
    {
        if (_vm is null) return;

        SchematicCanvas.SelectedComponentChanged -= OnCanvasSelectedComponentChanged;
        SchematicCanvas.SelectedComponentChanged += OnCanvasSelectedComponentChanged;
        SchematicCanvas.BeforeDocumentMutated -= OnCanvasBeforeDocumentMutated;
        SchematicCanvas.BeforeDocumentMutated += OnCanvasBeforeDocumentMutated;
        SchematicCanvas.DocumentMutated -= OnCanvasDocumentMutated;
        SchematicCanvas.DocumentMutated += OnCanvasDocumentMutated;
        SchematicCanvas.InteractiveComponentAdjusted -= OnCanvasInteractiveAdjusted;
        SchematicCanvas.InteractiveComponentAdjusted += OnCanvasInteractiveAdjusted;
        SchematicCanvas.ProbeRequested -= OnCanvasProbeRequested;
        SchematicCanvas.ProbeRequested += OnCanvasProbeRequested;
        SchematicCanvas.PendingPlacementCompleted -= OnCanvasPlacementCompleted;
        SchematicCanvas.PendingPlacementCompleted += OnCanvasPlacementCompleted;
        SchematicCanvas.StatusHintChanged -= OnCanvasStatusHintChanged;
        SchematicCanvas.StatusHintChanged += OnCanvasStatusHintChanged;
        SchematicCanvas.ZoomChanged -= OnCanvasZoomChanged;
        SchematicCanvas.ZoomChanged += OnCanvasZoomChanged;
        SchematicCanvas.CursorWorldMoved -= OnCanvasCursorWorldMoved;
        SchematicCanvas.CursorWorldMoved += OnCanvasCursorWorldMoved;

        _vm.DocumentReplaced += OnDocumentReplaced;
        _vm.CanvasRefreshRequested += OnCanvasRefreshRequested;
        _vm.ZoomToFitRequested += OnZoomToFitRequested;
        _vm.ToolModeChanged += OnToolModeChanged;
        _vm.PendingPlacementRequested += OnPendingPlacementRequested;
        _vm.SimulationToggleRequested += OnSimulationToggleRequested;
        _vm.SimulationStepRequested += OnSimulationStepRequested;
        _vm.SimulationResetRequested += OnSimulationResetRequested;
        _vm.ScopeBatchArrived += OnScopeBatchArrived;
        _vm.ScopeMetadataChanged += SyncScopeChannels;
        _vm.RenderSettingsChanged += ApplyRenderSettings;
        _vm.ZoomStepRequested += OnZoomStepRequested;
        _vm.RotateSelectedRequested += OnRotateSelectedRequested;
        _vm.DeleteSelectedRequested += OnDeleteSelectedRequested;
        _vm.ScopeClearSamplesRequested += OnScopeClearSamplesRequested;
        _vm.OpenImportStudioRequested += OnOpenImportStudioRequested;
        _vm.InspectSelected3DRequested += OnInspectSelected3DRequested;
        _vm.InspectType3DRequested += OnInspectType3DRequested;
        _vm.Attach3DModelRequested += OnAttach3DModelRequested;
        _vm.BrowseFirmwareRequested += OnBrowseFirmwareRequested;
        _vm.OpenFilePickerRequested += OnOpenFilePickerRequested;
        _vm.SaveFilePickerRequested += OnSaveFilePickerRequested;
        _vm.FocusCommandPaletteRequested += OnFocusCommandPaletteRequested;
        _vm.PropertyChanged += OnViewModelPropertyChanged;
        _vm.Layout.PropertyChanged += OnLayoutPropertyChanged;
        _vm.Layout.FocusLibrarySearchRequested += OnFocusLibrarySearchRequested;
        _vm.Layout.ReduceMotionChanged += ApplyMotionPreference;

        ApplyRenderSettings();
        SyncScopeChannels();
        _uiRefreshTimer.Start();
        Loaded += (_, _) =>
        {
            SchematicCanvas.ZoomToFit();
            SchematicCanvas.UpdateSnapshot(_vm.LatestSnapshot);
            _vm.UpdateZoomPercent(SchematicCanvas.Document.ViewportZoom);
        };
    }

    private void ApplyMotionPreference(bool reduceMotion)
    {
        Classes.Set("reduce-motion", reduceMotion);
    }

    private void OnLayoutPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(WorkspaceLayoutViewModel.IsLeftSidebarExpanded)
            or nameof(WorkspaceLayoutViewModel.IsRightSidebarExpanded)
            or nameof(WorkspaceLayoutViewModel.IsBottomConsoleExpanded))
        {
            SyncWorkspaceDimensionsFromLayout();
        }
    }

    private void SyncWorkspaceDimensionsFromLayout()
    {
        if (_vm is null) return;
        MainColumnsGrid.ColumnDefinitions[1].Width = _vm.Layout.IsLeftSidebarExpanded
            ? new GridLength(Math.Clamp(_vm.Layout.LeftSidebarWidth, 215, 360), GridUnitType.Pixel)
            : new GridLength(0, GridUnitType.Pixel);
        MainColumnsGrid.ColumnDefinitions[2].Width = _vm.Layout.IsLeftSidebarExpanded
            ? new GridLength(4, GridUnitType.Pixel)
            : new GridLength(0, GridUnitType.Pixel);

        MainColumnsGrid.ColumnDefinitions[5].Width = _vm.Layout.IsRightSidebarExpanded
            ? new GridLength(Math.Clamp(_vm.Layout.RightSidebarWidth, 320, 540), GridUnitType.Pixel)
            : new GridLength(0, GridUnitType.Pixel);
        MainColumnsGrid.ColumnDefinitions[4].Width = _vm.Layout.IsRightSidebarExpanded
            ? new GridLength(4, GridUnitType.Pixel)
            : new GridLength(0, GridUnitType.Pixel);

        WorkspaceAreaGrid.RowDefinitions[2].Height = _vm.Layout.IsBottomConsoleExpanded
            ? new GridLength(Math.Clamp(_vm.Layout.BottomConsoleHeight, 145, 440), GridUnitType.Pixel)
            : new GridLength(34, GridUnitType.Pixel);
        WorkspaceAreaGrid.RowDefinitions[1].Height = _vm.Layout.IsBottomConsoleExpanded
            ? new GridLength(4, GridUnitType.Pixel)
            : new GridLength(0, GridUnitType.Pixel);
    }

    private void OnFocusLibrarySearchRequested()
    {
        Dispatcher.UIThread.Post(() => LeftSidebar.FocusSearch());
    }

    private void OnFocusCommandPaletteRequested()
    {
        Dispatcher.UIThread.Post(() => CommandPaletteSearchBox.Focus());
    }

    private void OnCanvasSelectedComponentChanged(Core.Models.ElectronicComponent? comp) => _vm?.SetSelectedComponent(comp);
    private void OnCanvasBeforeDocumentMutated() => _vm?.CaptureUndoSnapshot();
    private void OnCanvasDocumentMutated() => _vm?.NotifyCircuitEdited();
    private void OnCanvasInteractiveAdjusted(Core.Models.ElectronicComponent comp) => _vm?.NotifyInteractiveControlChanged(comp);
    private void OnCanvasProbeRequested(Core.Models.ProbeTargetKind kind, string id, Core.Geometry.Point2D pos) => _vm?.ToggleOrAttachProbe(kind, id, pos);
    private void OnCanvasPlacementCompleted(string? _) { if (_vm is not null) _vm.StatusText = "Ready"; }
    private void OnCanvasStatusHintChanged(string hint) { if (_vm is not null) _vm.StatusText = hint; }
    private void OnCanvasZoomChanged(double zoom) => _vm?.UpdateZoomPercent(zoom);
    private void OnCanvasCursorWorldMoved(Core.Geometry.Point2D worldPt) => _vm?.UpdateCursorWorldPosition(worldPt);

    private void ApplyRenderSettings()
    {
        if (_vm is null) return;
        SchematicCanvas.ShowGrid = _vm.ShowGrid;
        SchematicCanvas.SnapToGrid = _vm.SnapToGrid;
        SchematicCanvas.ShowVoltageColors = _vm.ShowVoltageColors;
        SchematicCanvas.ShowCurrentFlow = _vm.ShowCurrentFlow;
        SchematicCanvas.ShowGlowEffects = _vm.ShowGlowEffects;
        SchematicCanvas.ShowComponentTelemetry = _vm.ShowComponentTelemetry;
        SchematicCanvas.ShowPinNamesOnHover = _vm.ShowPinNamesOnHover;
        ConsoleDeck.Scope.PhosphorGlowEnabled = _vm.ScopePhosphorGlow;
        SchematicCanvas.InvalidateVisual();
        ApplyScopeSettings();
    }

    private void OnZoomStepRequested(double factor) => SchematicCanvas.StepZoom(factor);
    private void OnRotateSelectedRequested() => SchematicCanvas.RotateSelectedComponent();
    private void OnDeleteSelectedRequested() => SchematicCanvas.DeleteSelected();
    private void OnScopeClearSamplesRequested() => ConsoleDeck.ClearScopeSamples();

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_vm is null) return;
        if (e.PropertyName == nameof(MainWindowViewModel.SerialTerminalText) && _vm.SerialAutoScroll)
            ConsoleDeck.ScrollSerialToEnd();
        else if (e.PropertyName == nameof(MainWindowViewModel.IsToastVisible) && _vm.IsToastVisible)
        {
            _toastTimer.Stop();
            _toastTimer.Start();
        }
    }

    private void OnScopeBatchArrived(SimEngine.Models.ScopeSampleBatch batch) => ConsoleDeck.AppendScopeBatch(batch);

    private void SyncScopeChannels()
    {
        if (_vm is null) return;
        ConsoleDeck.ClearScopeSamples();
        for (int ch = 0; ch < OscilloscopeControl.MaxChannels; ch++)
        {
            var probe = _vm.Document.Probes.FirstOrDefault(p => p.ChannelIndex == ch);
            ConsoleDeck.Scope.SetChannelMetadata(ch, probe is not null, probe?.Label ?? $"CH{ch + 1}");
        }
        _vm.RefreshScopeChannelBadges(ch => ConsoleDeck.GetChannelReadout(ch));
    }

    private void ApplyScopeSettings()
    {
        if (_vm is null) return;
        ConsoleDeck.Scope.VoltsPerDiv = _vm.ScopeVoltsPerDiv;
        ConsoleDeck.Scope.MsPerDiv = _vm.ScopeMsPerDiv;
        ConsoleDeck.Scope.TriggerVolts = _vm.ScopeTriggerVolts;
        ConsoleDeck.Scope.RisingTriggerEnabled = _vm.ScopeTriggerRising;
        ConsoleDeck.Scope.IsFrozen = _vm.ScopeFrozen;
        ConsoleDeck.InvalidateScope();
    }

    private void OnSimulationToggleRequested()
    {
        if (_vm is null) return;
        SchematicCanvas.IsSimulationRunning = _vm.IsSimRunning;
        if (_vm.IsSimRunning)
            SchematicCanvas.StartAnimationLoop();
        SchematicCanvas.UpdateSnapshot(_vm.LatestSnapshot);
    }

    private void OnSimulationStepRequested()
    {
        if (_vm is null) return;
        SchematicCanvas.IsSimulationRunning = false;
        SchematicCanvas.UpdateSnapshot(_vm.LatestSnapshot);
    }

    private void OnSimulationResetRequested()
    {
        if (_vm is null) return;
        SchematicCanvas.IsSimulationRunning = _vm.IsSimRunning;
        if (_vm.IsSimRunning)
            SchematicCanvas.StartAnimationLoop();
        SchematicCanvas.UpdateSnapshot(_vm.LatestSnapshot);
    }

    private void OnDocumentReplaced(Core.Models.SchematicDocument doc) => SchematicCanvas.Document = doc;
    private void OnCanvasRefreshRequested() => SchematicCanvas.NotifyDocumentChanged();
    private void OnZoomToFitRequested() => SchematicCanvas.ZoomToFit();
    private void OnPendingPlacementRequested(string? typeId) => SchematicCanvas.PendingPlacementTypeId = typeId;

    private void OnToolModeChanged(string tool)
    {
        SchematicCanvas.ActiveTool = tool switch
        {
            "Wire" => CanvasInteractionTool.Wire,
            "Probe" => CanvasInteractionTool.Probe,
            _ => CanvasInteractionTool.Select
        };
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.F11)
        {
            ToggleFullscreen();
            e.Handled = true;
            return;
        }
        if (_vm is null) return;

        if (e.Key == Key.Escape && _vm.IsCommandPaletteOpen)
        {
            _vm.CloseCommandPaletteCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            if (e.Key == Key.K)
            {
                _vm.OpenCommandPaletteCommand.Execute(null);
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Z)
            {
                _vm.UndoCommand.Execute(null);
                e.Handled = true;
            }
            else if (e.Key == Key.Y)
            {
                _vm.RedoCommand.Execute(null);
                e.Handled = true;
            }
        }
    }

    private void OnCommandPaletteBackdropPressed(object? sender, PointerPressedEventArgs e)
    {
        _vm?.CloseCommandPaletteCommand.Execute(null);
    }

    private void OnCommandPaletteDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (_vm is null) return;
        _vm.ExecuteCommandPaletteItemCommand.Execute(CommandPaletteListBox.SelectedItem as CommandPaletteItemVm);
    }

    private void OnCommandPaletteKeyDown(object? sender, KeyEventArgs e)
    {
        if (_vm is null) return;
        if (e.Key == Key.Escape)
        {
            _vm.CloseCommandPaletteCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            _vm.ExecuteCommandPaletteItemCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Down && _vm.FilteredCommandPaletteItems.Count > 0)
        {
            int idx = _vm.SelectedCommandPaletteItem is null
                ? -1
                : _vm.FilteredCommandPaletteItems.IndexOf(_vm.SelectedCommandPaletteItem);
            idx = Math.Min(_vm.FilteredCommandPaletteItems.Count - 1, idx + 1);
            _vm.SelectedCommandPaletteItem = _vm.FilteredCommandPaletteItems[idx];
            e.Handled = true;
        }
        else if (e.Key == Key.Up && _vm.FilteredCommandPaletteItems.Count > 0)
        {
            int idx = _vm.SelectedCommandPaletteItem is null
                ? 0
                : _vm.FilteredCommandPaletteItems.IndexOf(_vm.SelectedCommandPaletteItem);
            idx = Math.Max(0, idx - 1);
            _vm.SelectedCommandPaletteItem = _vm.FilteredCommandPaletteItems[idx];
            e.Handled = true;
        }
    }

    private void OnDemoSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (_vm is not null && DemoPicker.SelectedItem is string demoName)
            _vm.LoadDemoByName(demoName);
    }

    private async void OnOpenFilePickerRequested()
    {
        if (_vm is null) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open EmbedSense AI Studio Schematic",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("Circuit Schematic (.eflow)") { Patterns = ["*.eflow"] }]
        });
        if (files.Count > 0)
        {
            string? path = files[0].TryGetLocalPath();
            if (!string.IsNullOrEmpty(path))
                _vm.LoadDocumentFromPath(path);
        }
    }

    private async void OnSaveFilePickerRequested()
    {
        if (_vm is null) return;
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save EmbedSense AI Studio Schematic",
            DefaultExtension = "eflow",
            SuggestedFileName = "circuit.eflow",
            FileTypeChoices = [new FilePickerFileType("Circuit Schematic (.eflow)") { Patterns = ["*.eflow"] }]
        });
        string? path = file?.TryGetLocalPath();
        if (!string.IsNullOrEmpty(path))
            _vm.SaveDocumentToPath(path);
    }

    private async void OnBrowseFirmwareRequested()
    {
        if (_vm?.SelectedComponent is null) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Select AVR Firmware (.hex or .elf)",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("AVR Firmware") { Patterns = ["*.hex", "*.elf"] }]
        });
        if (files.Count > 0)
        {
            string? path = files[0].TryGetLocalPath();
            if (!string.IsNullOrEmpty(path))
                _vm.NotifyFirmwareFileSelected(_vm.SelectedComponent, path);
        }
    }

    private async void OnAttach3DModelRequested()
    {
        if (_vm?.SelectedComponent is null) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = $"Attach 3D CAD Model to {_vm.SelectedComponent.Designator}",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("3D CAD Models (STEP, OBJ, STL, VRML)")
                {
                    Patterns = ["*.step", "*.stp", "*.obj", "*.stl", "*.wrl", "*.vrml"]
                }
            ]
        });

        string? path = files.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrEmpty(path))
            _vm.Attach3DModelToSelectedComponent(path);
    }

    private async void OnOpenImportStudioRequested() => await ShowLibraryStudioAsync(inspectComp: null);

    private async void OnInspectSelected3DRequested()
    {
        if (_vm?.SelectedComponent is not null)
            await ShowLibraryStudioAsync(inspectComp: _vm.SelectedComponent);
    }

    private async void OnInspectType3DRequested(string typeId)
    {
        var tmpl = ComponentCatalog.Get(typeId);
        var tempComp = ComponentCatalog.Create(typeId, tmpl?.DesignatorPrefix ?? "U", 0, 0);
        await ShowLibraryStudioAsync(inspectComp: tempComp);
    }

    private async Task ShowLibraryStudioAsync(Core.Models.ElectronicComponent? inspectComp)
    {
        if (_vm is null) return;
        var studioVm = new ComponentLibraryViewModel();
        if (inspectComp is not null)
            studioVm.InspectExistingComponent(inspectComp);

        studioVm.LibraryUpdated += _ => _vm.ReloadPaletteCatalog();
        studioVm.PlaceComponentRequested += typeId => _vm.PlaceComponentCommand.Execute(typeId);

        var win = new ComponentLibraryWindow
        {
            DataContext = studioVm
        };
        await win.ShowDialog(this);
        _vm.ReloadPaletteCatalog();
    }
}
