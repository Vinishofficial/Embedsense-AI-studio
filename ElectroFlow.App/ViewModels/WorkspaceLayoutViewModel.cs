using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using System.Text.Json;
using Avalonia.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ElectroFlow.App.ViewModels;

public sealed record WorkspaceLayoutState
{
    public double LeftSidebarWidth { get; init; } = 268;
    public bool IsLeftSidebarExpanded { get; init; } = true;
    public double RightSidebarWidth { get; init; } = 376;
    public bool IsRightSidebarExpanded { get; init; } = true;
    public double BottomConsoleHeight { get; init; } = 220;
    public bool IsBottomConsoleExpanded { get; init; } = true;
    public string ActiveActivityMode { get; init; } = "Components";
    public int ActiveRightTabIndex { get; init; } = 0;
    public int ActiveConsoleTabIndex { get; init; } = 0;
    public bool? ReduceMotionOverride { get; init; }
    public List<string> RecentFiles { get; init; } = [];
}

public sealed partial class WorkspaceLayoutViewModel : ObservableObject
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _storageDir;
    private bool _suppressPersist;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, out bool pvParam, uint fWinIni);

    private const uint SpiGetClientAreaAnimation = 0x1042;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LeftSidebarGridWidth))]
    private double _leftSidebarWidth = 268;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LeftSidebarGridWidth))]
    private bool _isLeftSidebarExpanded = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RightSidebarGridWidth))]
    private double _rightSidebarWidth = 376;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RightSidebarGridWidth))]
    private bool _isRightSidebarExpanded = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BottomConsoleGridHeight))]
    private double _bottomConsoleHeight = 220;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BottomConsoleGridHeight))]
    private bool _isBottomConsoleExpanded = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsComponentsRailActive))]
    [NotifyPropertyChangedFor(nameof(IsUserLibRailActive))]
    [NotifyPropertyChangedFor(nameof(IsDemosRailActive))]
    [NotifyPropertyChangedFor(nameof(IsSearchRailActive))]
    private string _activeActivityMode = "Components";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsInspectorTabActive))]
    [NotifyPropertyChangedFor(nameof(IsFirmwareTabActive))]
    [NotifyPropertyChangedFor(nameof(IsAiTabActive))]
    private int _activeRightTabIndex;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsScopeConsoleActive))]
    [NotifyPropertyChangedFor(nameof(IsSerialConsoleActive))]
    [NotifyPropertyChangedFor(nameof(IsCompilerConsoleActive))]
    [NotifyPropertyChangedFor(nameof(IsDiagnosticsConsoleActive))]
    [NotifyPropertyChangedFor(nameof(IsAiActivityConsoleActive))]
    private int _activeConsoleTabIndex;

    [ObservableProperty]
    private bool _reduceMotion;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAllFilter))]
    [NotifyPropertyChangedFor(nameof(IsMcuFilter))]
    [NotifyPropertyChangedFor(nameof(IsAnalogFilter))]
    [NotifyPropertyChangedFor(nameof(IsIoFilter))]
    private string _libraryQuickFilter = "All";

    public ObservableCollection<string> RecentFiles { get; } = [];

    public event Action? FocusLibrarySearchRequested;
    public event Action? OpenImportStudioRequested;
    public event Action<bool>? ReduceMotionChanged;

    public WorkspaceLayoutViewModel(string? storageDirectory = null)
    {
        _storageDir = storageDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ElectroFlow",
            "UI");
        Load();
    }

    public string LayoutFilePath => Path.Combine(_storageDir, "workspace_layout.json");

    public GridLength LeftSidebarGridWidth => IsLeftSidebarExpanded
        ? new GridLength(Math.Clamp(LeftSidebarWidth, 215, 360), GridUnitType.Pixel)
        : new GridLength(0, GridUnitType.Pixel);

    public GridLength RightSidebarGridWidth => IsRightSidebarExpanded
        ? new GridLength(Math.Clamp(RightSidebarWidth, 320, 520), GridUnitType.Pixel)
        : new GridLength(0, GridUnitType.Pixel);

    public GridLength BottomConsoleGridHeight => IsBottomConsoleExpanded
        ? new GridLength(Math.Clamp(BottomConsoleHeight, 145, 420), GridUnitType.Pixel)
        : new GridLength(0, GridUnitType.Pixel);

    public bool IsComponentsRailActive => ActiveActivityMode == "Components";
    public bool IsUserLibRailActive => ActiveActivityMode == "UserLibrary";
    public bool IsDemosRailActive => ActiveActivityMode == "Demos";
    public bool IsSearchRailActive => ActiveActivityMode == "Search";

    public bool IsInspectorTabActive
    {
        get => ActiveRightTabIndex == 0;
        set { if (value) ActiveRightTabIndex = 0; }
    }

    public bool IsFirmwareTabActive
    {
        get => ActiveRightTabIndex == 1;
        set { if (value) ActiveRightTabIndex = 1; }
    }

    public bool IsAiTabActive
    {
        get => ActiveRightTabIndex == 2;
        set { if (value) ActiveRightTabIndex = 2; }
    }

    public bool IsScopeConsoleActive
    {
        get => ActiveConsoleTabIndex == 0;
        set
        {
            if (!value) return;
            ActiveConsoleTabIndex = 0;
            IsBottomConsoleExpanded = true;
        }
    }

    public bool IsSerialConsoleActive
    {
        get => ActiveConsoleTabIndex == 1;
        set
        {
            if (!value) return;
            ActiveConsoleTabIndex = 1;
            IsBottomConsoleExpanded = true;
        }
    }

    public bool IsCompilerConsoleActive
    {
        get => ActiveConsoleTabIndex == 2;
        set
        {
            if (!value) return;
            ActiveConsoleTabIndex = 2;
            IsBottomConsoleExpanded = true;
        }
    }

    public bool IsDiagnosticsConsoleActive
    {
        get => ActiveConsoleTabIndex == 3;
        set
        {
            if (!value) return;
            ActiveConsoleTabIndex = 3;
            IsBottomConsoleExpanded = true;
        }
    }

    public bool IsAiActivityConsoleActive
    {
        get => ActiveConsoleTabIndex == 4;
        set
        {
            if (!value) return;
            ActiveConsoleTabIndex = 4;
            IsBottomConsoleExpanded = true;
        }
    }

    public bool IsAllFilter
    {
        get => LibraryQuickFilter == "All";
        set { if (value) LibraryQuickFilter = "All"; }
    }

    public bool IsMcuFilter
    {
        get => LibraryQuickFilter == "MCU";
        set { if (value) LibraryQuickFilter = "MCU"; }
    }

    public bool IsAnalogFilter
    {
        get => LibraryQuickFilter == "Analog";
        set { if (value) LibraryQuickFilter = "Analog"; }
    }

    public bool IsIoFilter
    {
        get => LibraryQuickFilter == "IO";
        set { if (value) LibraryQuickFilter = "IO"; }
    }

    partial void OnLeftSidebarWidthChanged(double value) => Save();
    partial void OnIsLeftSidebarExpandedChanged(bool value) => Save();
    partial void OnRightSidebarWidthChanged(double value) => Save();
    partial void OnIsRightSidebarExpandedChanged(bool value) => Save();
    partial void OnBottomConsoleHeightChanged(double value) => Save();
    partial void OnIsBottomConsoleExpandedChanged(bool value) => Save();
    partial void OnActiveActivityModeChanged(string value) => Save();
    partial void OnActiveRightTabIndexChanged(int value) => Save();
    partial void OnActiveConsoleTabIndexChanged(int value) => Save();

    partial void OnReduceMotionChanged(bool value)
    {
        ReduceMotionChanged?.Invoke(value);
        Save();
    }

    [RelayCommand]
    private void SelectActivity(string? mode)
    {
        if (string.IsNullOrWhiteSpace(mode)) return;
        if (mode == "ImportStudio")
        {
            OpenImportStudioRequested?.Invoke();
            return;
        }

        if (IsLeftSidebarExpanded && string.Equals(ActiveActivityMode, mode, StringComparison.Ordinal) && mode != "Search")
        {
            IsLeftSidebarExpanded = false;
            return;
        }

        ActiveActivityMode = mode;
        IsLeftSidebarExpanded = true;
        if (mode == "Search")
            FocusLibrarySearchRequested?.Invoke();
    }

    [RelayCommand]
    private void ToggleLeftSidebar() => IsLeftSidebarExpanded = !IsLeftSidebarExpanded;

    [RelayCommand]
    private void ToggleRightSidebar() => IsRightSidebarExpanded = !IsRightSidebarExpanded;

    [RelayCommand]
    private void ToggleBottomConsole() => IsBottomConsoleExpanded = !IsBottomConsoleExpanded;

    [RelayCommand]
    private void OpenRightTab(int index)
    {
        ActiveRightTabIndex = Math.Clamp(index, 0, 2);
        IsRightSidebarExpanded = true;
    }

    [RelayCommand]
    private void OpenConsoleTab(int index)
    {
        ActiveConsoleTabIndex = Math.Clamp(index, 0, 4);
        IsBottomConsoleExpanded = true;
    }

    public void RecordRecentFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        string full = Path.GetFullPath(filePath);
        int existing = RecentFiles.ToList().FindIndex(f => string.Equals(f, full, StringComparison.OrdinalIgnoreCase));
        if (existing >= 0) RecentFiles.RemoveAt(existing);
        RecentFiles.Insert(0, full);
        while (RecentFiles.Count > 8) RecentFiles.RemoveAt(RecentFiles.Count - 1);
        Save();
    }

    public void UpdateSplitterDimensions(double? leftW, double? rightW, double? bottomH)
    {
        _suppressPersist = true;
        try
        {
            if (leftW.HasValue && IsLeftSidebarExpanded && leftW.Value >= 180)
                LeftSidebarWidth = Math.Clamp(leftW.Value, 215, 360);
            if (rightW.HasValue && IsRightSidebarExpanded && rightW.Value >= 260)
                RightSidebarWidth = Math.Clamp(rightW.Value, 320, 520);
            if (bottomH.HasValue && IsBottomConsoleExpanded && bottomH.Value >= 120)
                BottomConsoleHeight = Math.Clamp(bottomH.Value, 145, 420);
        }
        finally
        {
            _suppressPersist = false;
        }
        Save();
    }

    private void Load()
    {
        _suppressPersist = true;
        try
        {
            bool osPrefersReduced = DetectOsReducedMotion();
            if (!File.Exists(LayoutFilePath))
            {
                ReduceMotion = osPrefersReduced;
                return;
            }

            var loaded = JsonSerializer.Deserialize<WorkspaceLayoutState>(File.ReadAllText(LayoutFilePath), JsonOpts);
            if (loaded is null) return;

            LeftSidebarWidth = Math.Clamp(loaded.LeftSidebarWidth, 215, 360);
            IsLeftSidebarExpanded = loaded.IsLeftSidebarExpanded;
            RightSidebarWidth = Math.Clamp(loaded.RightSidebarWidth, 320, 520);
            IsRightSidebarExpanded = loaded.IsRightSidebarExpanded;
            BottomConsoleHeight = Math.Clamp(loaded.BottomConsoleHeight, 145, 420);
            IsBottomConsoleExpanded = loaded.IsBottomConsoleExpanded;
            ActiveActivityMode = string.IsNullOrWhiteSpace(loaded.ActiveActivityMode) ? "Components" : loaded.ActiveActivityMode;
            ActiveRightTabIndex = Math.Clamp(loaded.ActiveRightTabIndex, 0, 2);
            ActiveConsoleTabIndex = Math.Clamp(loaded.ActiveConsoleTabIndex, 0, 4);
            ReduceMotion = loaded.ReduceMotionOverride ?? osPrefersReduced;

            RecentFiles.Clear();
            foreach (var rf in loaded.RecentFiles.Where(f => !string.IsNullOrWhiteSpace(f)).Take(8))
                RecentFiles.Add(rf);
        }
        catch
        {
            // Keep clean defaults if corrupt layout JSON
        }
        finally
        {
            _suppressPersist = false;
        }
    }

    public void Save()
    {
        if (_suppressPersist) return;
        try
        {
            Directory.CreateDirectory(_storageDir);
            var state = new WorkspaceLayoutState
            {
                LeftSidebarWidth = LeftSidebarWidth,
                IsLeftSidebarExpanded = IsLeftSidebarExpanded,
                RightSidebarWidth = RightSidebarWidth,
                IsRightSidebarExpanded = IsRightSidebarExpanded,
                BottomConsoleHeight = BottomConsoleHeight,
                IsBottomConsoleExpanded = IsBottomConsoleExpanded,
                ActiveActivityMode = ActiveActivityMode,
                ActiveRightTabIndex = ActiveRightTabIndex,
                ActiveConsoleTabIndex = ActiveConsoleTabIndex,
                ReduceMotionOverride = ReduceMotion,
                RecentFiles = RecentFiles.ToList()
            };
            File.WriteAllText(LayoutFilePath, JsonSerializer.Serialize(state, JsonOpts));
        }
        catch
        {
            // Ignore transient IO failures
        }
    }

    private static bool DetectOsReducedMotion()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            if (SystemParametersInfoW(SpiGetClientAreaAnimation, 0, out bool animEnabled, 0))
                return !animEnabled;
        }
        catch
        {
            // Fallback gracefully
        }
        return false;
    }
}
