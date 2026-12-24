using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ElectroFlow.App.Rendering;
using ElectroFlow.Core.Catalog;
using ElectroFlow.Core.Import;
using ElectroFlow.Core.Models;

namespace ElectroFlow.App.ViewModels;

public sealed partial class EditablePinRow : ObservableObject
{
    [ObservableProperty] private string _name = "P1";
    [ObservableProperty] private string _label = "1";
    [ObservableProperty] private PinKind _kind = PinKind.Passive;

    public IReadOnlyList<PinKind> PinKindOptions => ComponentLibraryViewModel.AllPinKinds;
}

public sealed partial class LibraryCandidateItem : ObservableObject
{
    public required ImportedComponentCandidate Candidate { get; init; }
    public string DisplayName => Candidate.DisplayName;
    public string Subtitle => $"{Candidate.PackageFootprint} • {Candidate.Pins.Count} pins • {Candidate.SourceFormat}";
    public bool IsSavedCustom { get; init; }
}

public sealed partial class ComponentLibraryViewModel : ObservableObject
{
    public static IReadOnlyList<PinKind> AllPinKinds { get; } = Enum.GetValues<PinKind>();

    private readonly List<LibraryCandidateItem> _allCandidates = [];
    private Model3DMesh _currentMesh = new();
    private Bitmap? _preview2DBitmap;

    [ObservableProperty] private string _filterText = "";
    [ObservableProperty] private ObservableCollection<LibraryCandidateItem> _filteredCandidates = [];
    [ObservableProperty] private LibraryCandidateItem? _selectedCandidate;

    // Editable component specification
    [ObservableProperty] private string _typeId = "custom_ic_555";
    [ObservableProperty] private string _displayName = "NE555 Timer IC";
    [ObservableProperty] private string _selectedCategory = "Custom Parts";
    [ObservableProperty] private string _designatorPrefix = "U";
    [ObservableProperty] private string _packageFootprint = "DIP-8";
    [ObservableProperty] private PackageLayoutStyle _layoutStyle = PackageLayoutStyle.DualInLineIc;
    [ObservableProperty] private string _selectedSimBehavior = "ic_passthrough";
    [ObservableProperty] private string _defaultParamValue = "1000";
    [ObservableProperty] private string _accentColorHex = "#38BDF8";
    [ObservableProperty] private string _model3DPath = "";
    [ObservableProperty] private string _customSvgPath = "";
    [ObservableProperty] private string _statusBanner = "Import a Proteus .LIB/.IDX/.EDF/.MOD, SPICE .SUB, 3D model (.STEP/.OBJ/.STL/.WRL), or design your own part.";
    [ObservableProperty] private string _previewDimensionsText = "140 x 100 px (10px Grid)";
    [ObservableProperty] private bool _autoRotate3D = true;
    [ObservableProperty] private bool _wireframe3D;
    [ObservableProperty] private bool _canDeleteSaved;

    public ObservableCollection<EditablePinRow> PinRows { get; } = [];

    public IReadOnlyList<string> CategoryOptions { get; } =
        ["Custom Parts", "Microcontrollers", "Sources", "Passives", "Indicators", "Inputs", "Actuators", "Displays"];

    public ObservableCollection<string> FootprintOptions { get; } =
        ["DIP-8", "DIP-14", "DIP-16", "DIP-28", "SOIC-8", "SOIC-16", "SOT-23", "TO-220", "TO-92", "AXIAL-0.4", "RADIAL-5MM", "LED-5MM", "HEADER", "CUSTOM"];

    public IReadOnlyList<PackageLayoutStyle> LayoutOptions { get; } =
        [PackageLayoutStyle.DualInLineIc, PackageLayoutStyle.TwoPinHorizontal, PackageLayoutStyle.ThreePinVertical, PackageLayoutStyle.SingleHeader];

    public IReadOnlyList<string> SimBehaviorOptions { get; } =
        ["ic_passthrough", "dht11", "dht22", "hdc1080", "lm7805", "resistor", "capacitor", "dc_source", "led", "switch"];

    public IReadOnlyList<string> AccentColors { get; } =
        ["#38BDF8", "#F59E0B", "#22C55E", "#EF4444", "#A855F7", "#EC4899"];

    public Bitmap? Preview2DBitmap
    {
        get => _preview2DBitmap;
        private set
        {
            if (ReferenceEquals(_preview2DBitmap, value)) return;
            var old = _preview2DBitmap;
            _preview2DBitmap = value;
            OnPropertyChanged();
            old?.Dispose();
        }
    }

    public Model3DMesh CurrentMesh => _currentMesh;

    private SymbolGeometry? _geometry;
    private string _source = "";
    private string _notice = "";

    internal static string ArtworkNotice(IReadOnlyDictionary<string, string> properties, string? svg)
    {
        if (properties.TryGetValue(ComponentPropertyKeys.ArtworkNotice, out var note)) return note;
        // Legacy generated symbols predate the saved provenance field.
        if (svg?.Contains("id=\"pkgBody\"", StringComparison.Ordinal) == true)
            return "Generated symbol • verify pinout against source";
        return "";
    }

    private bool UseTabPackage => _geometry == null && _notice.Length == 0 && string.IsNullOrWhiteSpace(CustomSvgOverrideMarkup)
        && ProceduralSvgGenerator.IsThreeLeadTab(PackageFootprint, PinRows.Count);

    private string CurrentNotice => _notice.Length > 0 ? _notice
        : UseTabPackage ? "Generated TO-220 front view • verify pin order"
        : string.IsNullOrWhiteSpace(CustomSvgOverrideMarkup) ? "Generated symbol • verify pinout" : "";
    public string? CustomSvgOverrideMarkup { get; private set; }

    public event Action<Model3DMesh>? MeshUpdated;
    public event Action<string>? LibraryUpdated;
    public event Action<string>? PlaceComponentRequested;
    public event Action? RequestClose;

    public ComponentLibraryViewModel()
    {
        LoadSavedUserParts();
        CreateBlankCustomPart();
    }

    public void LoadSavedUserParts()
    {
        _allCandidates.Clear();
        foreach (var tmpl in ComponentCatalog.CustomAll)
        {
            var cand = new ImportedComponentCandidate
            {
                TypeId = tmpl.TypeId,
                DisplayName = tmpl.DisplayName,
                Category = tmpl.Category,
                DesignatorPrefix = tmpl.DesignatorPrefix,
                PackageFootprint = string.IsNullOrWhiteSpace(tmpl.PackageFootprint)
                    ? tmpl.DefaultProperties.GetValueOrDefault(ComponentPropertyKeys.PackageFootprint, "DIP-8")
                    : tmpl.PackageFootprint,
                SimBehavior = tmpl.DefaultProperties.GetValueOrDefault(ComponentPropertyKeys.SimBehavior, "ic_passthrough"),
                SourceFormat = tmpl.DefaultProperties.GetValueOrDefault(ComponentPropertyKeys.SourceLibrary, "Saved Custom Library"),
                Model3DPath = string.IsNullOrWhiteSpace(tmpl.Model3DPath)
                    ? tmpl.DefaultProperties.GetValueOrDefault(ComponentPropertyKeys.Model3DPath)
                    : tmpl.Model3DPath,
                Geometry = new(tmpl.Width, tmpl.Height, tmpl.OriginX, tmpl.OriginY, tmpl.Pins.ToList()),
                CustomSvgMarkup = tmpl.CustomSvgMarkup,
                DefaultProperties = new Dictionary<string, string>(tmpl.DefaultProperties, StringComparer.OrdinalIgnoreCase),
                Pins = tmpl.Pins.Select(p => new ImportedPinCandidate { Name = p.Name, Label = p.Label, Kind = p.Kind }).ToList()
            };
            _allCandidates.Add(new LibraryCandidateItem { Candidate = cand, IsSavedCustom = true });
        }
        ApplyFilter();
    }

    public void InspectExistingComponent(ElectronicComponent comp)
    {
        TypeId = comp.TypeId;
        DisplayName = comp.DisplayName;
        SelectedCategory = ComponentCatalog.Get(comp.TypeId)?.Category ?? "Custom Parts";
        DesignatorPrefix = new string(comp.Designator.TakeWhile(char.IsLetter).ToArray());
        if (string.IsNullOrWhiteSpace(DesignatorPrefix)) DesignatorPrefix = "U";
        PackageFootprint = comp.GetString(ComponentPropertyKeys.PackageFootprint, "");
        if (string.IsNullOrWhiteSpace(PackageFootprint))
        {
            PackageFootprint = comp.TypeId switch
            {
                "arduino_uno" => "UNO-R3",
                "lcd_16x2" => "LCD-16X2",
                "servo_sg90" => "SG90",
                "resistor" => "AXIAL-0.4",
                "capacitor" => "RADIAL-5MM",
                "npn_2n2222" => "TO-92",
                _ when comp.TypeId.StartsWith("led_", StringComparison.Ordinal) => "LED-5MM",
                _ => comp.Pins.Count <= 2 ? "AXIAL-0.4" : "DIP-8"
            };
        }
        SelectedSimBehavior = ImportedModels.Resolve(comp) is { Length: > 0 } model ? model : "ic_passthrough";
        Model3DPath = comp.GetString(ComponentPropertyKeys.Model3DPath, "");
        _geometry = new(comp.Width, comp.Height, comp.OriginX, comp.OriginY, comp.Pins.ToList());
        CustomSvgOverrideMarkup = comp.GetString(ComponentPropertyKeys.CustomSvgMarkup, "");
        if (string.IsNullOrWhiteSpace(CustomSvgOverrideMarkup))
            CustomSvgOverrideMarkup = ComponentCatalog.Get(comp.TypeId)?.CustomSvgMarkup;

        if (string.IsNullOrWhiteSpace(CustomSvgOverrideMarkup) && ComponentCatalog.All.Any(t => t.TypeId == comp.TypeId))
        {
            string path = Path.Combine(ComponentVisualRegistry.Shared.AssetsDirectory, $"{comp.TypeId}.svg");
            if (File.Exists(path)) CustomSvgOverrideMarkup = File.ReadAllText(path);
        }
        _notice = ArtworkNotice(comp.Properties, CustomSvgOverrideMarkup);
        _source = comp.GetString(ComponentPropertyKeys.SourceLibrary, "Custom part");
        PinRows.Clear();
        foreach (var p in comp.Pins)
            PinRows.Add(new EditablePinRow { Name = p.Name, Label = p.Label, Kind = p.Kind });

        CanDeleteSaved = ComponentCatalog.IsCustom(comp.TypeId);
        StatusBanner = string.IsNullOrWhiteSpace(Model3DPath)
            ? $"Inspecting {comp.Designator} ({comp.DisplayName}) 3D PCB package."
            : $"Inspecting {comp.Designator} with 3D model: {Path.GetFileName(Model3DPath)}";

        RefreshPreviews();
    }

    public void ImportLibraryOrModelFile(string filePath)
    {
        try
        {
            if (Model3DParser.IsSupportedExtension(filePath))
            {
                Attach3DModelFile(filePath, createCandidateIfEmpty: true);
                return;
            }

            var items = ProteusLibraryImporter.ImportFromFile(filePath);
            if (items.Count == 0)
            {
                StatusBanner = $"No supported component definitions in {Path.GetFileName(filePath)}. The previous preview is unchanged.";
                return;
            }

            FilterText = "";
            // Keep saved custom items + prepend newly imported candidates
            _allCandidates.RemoveAll(c => !c.IsSavedCustom);
            for (int i = items.Count - 1; i >= 0; i--)
                _allCandidates.Insert(0, new LibraryCandidateItem { Candidate = items[i], IsSavedCustom = false });

            ApplyFilter();
            SelectedCandidate = FilteredCandidates.FirstOrDefault();
            StatusBanner = $"Imported {items.Count} part(s) from {Path.GetFileName(filePath)}. Customize pins, footprint, or 3D model, then click Save to Library.";
        }
        catch (Exception ex)
        {
            StatusBanner = $"Import failed: {ex.Message}";
        }
    }

    public void Attach3DModelFile(string filePath, bool createCandidateIfEmpty = false)
    {
        try
        {
            var mesh = Model3DParser.LoadFromFile(filePath);
            Model3DPath = filePath;
            _currentMesh = mesh;
            MeshUpdated?.Invoke(mesh);

            if (createCandidateIfEmpty)
            {
                var cand = ProteusLibraryImporter.CreateFrom3DModel(Path.GetFileNameWithoutExtension(filePath), filePath, mesh);
                _allCandidates.Insert(0, new LibraryCandidateItem { Candidate = cand, IsSavedCustom = false });
                ApplyFilter();
                SelectedCandidate = FilteredCandidates.FirstOrDefault();
            }

            StatusBanner = $"Loaded 3D CAD model: {Path.GetFileName(filePath)} ({mesh.FormatLabel}, {mesh.Triangles.Count} tris).";
        }
        catch (Exception ex)
        {
            StatusBanner = $"3D CAD parse error: {ex.Message}";
        }
    }

    public void ImportCustomSvgFile(string svgPath)
    {
        try
        {
            string svg = File.ReadAllText(svgPath);
            CustomSvgOverrideMarkup = svg;
            _notice = "Custom SVG • verify alignment with pins";
            CustomSvgPath = svgPath;
            RefreshPreviews();
            StatusBanner = $"Loaded custom SVG graphic from {Path.GetFileName(svgPath)}.";
        }
        catch (Exception ex)
        {
            StatusBanner = $"SVG load failed: {ex.Message}";
        }
    }

    partial void OnFilterTextChanged(string value) => ApplyFilter();

    partial void OnSelectedCandidateChanged(LibraryCandidateItem? value)
    {
        if (value is null) return;
        ApplyCandidate(value.Candidate, value.IsSavedCustom);
    }

    partial void OnPackageFootprintChanging(string value)
    {
        // Keep source identifiers (e.g. KiCad's qualified footprints) selectable.
        if (!string.IsNullOrWhiteSpace(value) && !FootprintOptions.Contains(value))
            FootprintOptions.Add(value);
    }

    partial void OnPackageFootprintChanged(string value) => RefreshPreviews();
    partial void OnLayoutStyleChanged(PackageLayoutStyle value) => RefreshPreviews();
    partial void OnDisplayNameChanged(string value) => RefreshPreviews();
    partial void OnSelectedSimBehaviorChanged(string value) => RefreshPreviews();
    partial void OnAccentColorHexChanged(string value) => RefreshPreviews();

    partial void OnWireframe3DChanged(bool value) => MeshUpdated?.Invoke(_currentMesh);

    private void ApplyCandidate(ImportedComponentCandidate c, bool isSaved)
    {
        TypeId = c.TypeId;
        DisplayName = c.DisplayName;
        SelectedCategory = CategoryOptions.Contains(c.Category) ? c.Category : "Custom Parts";
        DesignatorPrefix = string.IsNullOrWhiteSpace(c.DesignatorPrefix) ? "U" : c.DesignatorPrefix;
        PackageFootprint = c.PackageFootprint;
        LayoutStyle = c.LayoutStyle;
        string model = c.Geometry == null ? c.SimBehavior : ImportedModels.Resolve(c.TypeId, c.SimBehavior, c.Geometry.Pins);
        SelectedSimBehavior = SimBehaviorOptions.Contains(model) ? model : "ic_passthrough";
        Model3DPath = c.Model3DPath ?? "";
        _geometry = c.Geometry;
        CustomSvgOverrideMarkup = c.CustomSvgMarkup;
        _notice = ArtworkNotice(c.DefaultProperties, c.CustomSvgMarkup);
        _source = c.DefaultProperties.GetValueOrDefault(ComponentPropertyKeys.SourceLibrary, c.SourceFormat);
        CustomSvgPath = "";
        CanDeleteSaved = isSaved;

        if (c.DefaultProperties.TryGetValue(ComponentPropertyKeys.ResistanceOhms, out var r)) DefaultParamValue = r;
        else if (c.DefaultProperties.TryGetValue(ComponentPropertyKeys.VoltageVolts, out var v)) DefaultParamValue = v;
        else if (c.DefaultProperties.TryGetValue(ComponentPropertyKeys.ForwardVoltage, out var vf)) DefaultParamValue = vf;
        else if (c.DefaultProperties.TryGetValue(ComponentPropertyKeys.CapacitanceFarads, out var cf) &&
                 double.TryParse(cf, NumberStyles.Float, CultureInfo.InvariantCulture, out double fVal))
            DefaultParamValue = (fVal * 1e6).ToString("G6", CultureInfo.InvariantCulture);

        PinRows.Clear();
        foreach (var p in c.Pins)
            PinRows.Add(new EditablePinRow { Name = p.Name, Label = p.Label, Kind = p.Kind });

        RefreshPreviews();
    }

    private void ApplyFilter()
    {
        string q = FilterText?.Trim() ?? "";
        var list = string.IsNullOrEmpty(q)
            ? _allCandidates
            : _allCandidates.Where(i =>
                i.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                i.Candidate.PackageFootprint.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                i.Candidate.TypeId.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();

        FilteredCandidates = new ObservableCollection<LibraryCandidateItem>(list);
    }

    [RelayCommand]
    private void CreateBlankCustomPart()
    {
        var blank = new ImportedComponentCandidate
        {
            TypeId = $"custom_ic_{DateTime.Now:HHmmss}",
            DisplayName = "Custom IC / Module",
            Category = "Custom Parts",
            DesignatorPrefix = "U",
            PackageFootprint = "DIP-8",
            SimBehavior = "ic_passthrough",
            SourceFormat = "User Custom Designer",
            LayoutStyle = PackageLayoutStyle.DualInLineIc,
            Pins = ProteusLibraryImporter.BuildDefaultPinsForFootprint("DIP-8")
        };
        ApplyCandidate(blank, isSaved: false);
    }

    [RelayCommand]
    private void AddPin()
    {
        if (_geometry != null) RegenerateSymbolFromPins();
        int nextIdx = PinRows.Count + 1;
        PinRows.Add(new EditablePinRow { Name = $"P{nextIdx}", Label = $"{nextIdx}", Kind = PinKind.Passive });
        RefreshPreviews();
    }

    [RelayCommand]
    private void RemoveLastPin()
    {
        if (PinRows.Count <= 1) return;
        if (_geometry != null) RegenerateSymbolFromPins();
        PinRows.RemoveAt(PinRows.Count - 1);
        RefreshPreviews();
    }

    [RelayCommand]
    private void RegenerateSymbolFromPins()
    {
        _geometry = null;
        _notice = "";
        CustomSvgOverrideMarkup = null;
        CustomSvgPath = "";
        RefreshPreviews();
        StatusBanner = "Regenerated 10px-grid SVG schematic symbol from active pinout.";
    }

    [RelayCommand]
    private void SaveToLibrary()
    {
        var tmpl = BuildTemplate();
        UserComponentLibraryStore.SaveOrUpdate(tmpl);
        ComponentVisualRegistry.Shared.RefreshCustomVisual(tmpl.TypeId);
        LoadSavedUserParts();
        CanDeleteSaved = true;
        LibraryUpdated?.Invoke(tmpl.TypeId);
        StatusBanner = $"Saved '{tmpl.DisplayName}' ({tmpl.TypeId}) to ElectroFlow User Library.";
    }

    [RelayCommand]
    private void SaveAndPlace()
    {
        var tmpl = BuildTemplate();
        UserComponentLibraryStore.SaveOrUpdate(tmpl);
        ComponentVisualRegistry.Shared.RefreshCustomVisual(tmpl.TypeId);
        LibraryUpdated?.Invoke(tmpl.TypeId);
        PlaceComponentRequested?.Invoke(tmpl.TypeId);
        RequestClose?.Invoke();
    }

    [RelayCommand]
    private void DeleteSavedPart()
    {
        if (!ComponentCatalog.IsCustom(TypeId)) return;
        string removed = TypeId;
        UserComponentLibraryStore.Remove(removed);
        LoadSavedUserParts();
        LibraryUpdated?.Invoke(removed);
        CreateBlankCustomPart();
        StatusBanner = $"Removed custom component '{removed}' from User Library.";
    }

    private (double, double, double, double, List<PinDefinition>) BuildLayout(List<(string Name, string Label, PinKind Kind)> specs)
    {
        if (UseTabPackage)
            return (120, 160, 60, 80, specs.Select((p, i) => new PinDefinition
            {
                Name = p.Name, Label = p.Label, Kind = p.Kind, LocalX = 40 + i * 20, LocalY = 150
            }).ToList());
        if (_geometry is not { } g || g.Pins.Count != specs.Count)
            return ProceduralSvgGenerator.BuildAlignedPinLayout(specs, LayoutStyle);

        var pins = specs.Select((p, i) => new PinDefinition
        {
            Name = p.Name, Label = p.Label, Kind = p.Kind,
            LocalX = g.Pins[i].LocalX, LocalY = g.Pins[i].LocalY,
            ArduinoPinNumber = g.Pins[i].ArduinoPinNumber
        }).ToList();
        return (g.Width, g.Height, g.OriginX, g.OriginY, pins);
    }

    private string ResolveArtwork(double w, double h, List<PinDefinition> pins)
    {
        if (!string.IsNullOrWhiteSpace(CustomSvgOverrideMarkup)) return CustomSvgOverrideMarkup;
        if (UseTabPackage) return ProceduralSvgGenerator.GenerateTabPackage(DisplayName, pins);
        return ProceduralSvgGenerator.GenerateSvg(DisplayName, PackageFootprint, SelectedSimBehavior, w, h, pins, AccentColorHex);
    }

    public ComponentTemplate BuildTemplate()
    {
        string cleanId = ProteusLibraryImporter.SanitizeTypeId(TypeId);
        if (ComponentCatalog.All.Any(t => string.Equals(t.TypeId, cleanId, StringComparison.OrdinalIgnoreCase)))
            cleanId = $"{cleanId}_custom";

        var specs = PinRows
            .Select(p => (
                string.IsNullOrWhiteSpace(p.Name) ? "PIN" : p.Name.Trim(),
                string.IsNullOrWhiteSpace(p.Label) ? "PIN" : p.Label.Trim(),
                p.Kind))
            .ToList();

        var (w, h, ox, oy, pins) = BuildLayout(specs);
        string svg = ResolveArtwork(w, h, pins);

        var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [ComponentPropertyKeys.SimBehavior] = SelectedSimBehavior,
            [ComponentPropertyKeys.PackageFootprint] = PackageFootprint,
            [ComponentPropertyKeys.SourceLibrary] = _source
        };
        if (CurrentNotice.Length > 0) props[ComponentPropertyKeys.ArtworkNotice] = CurrentNotice;

        if (!string.IsNullOrWhiteSpace(Model3DPath))
            props[ComponentPropertyKeys.Model3DPath] = Model3DPath;

        if (double.TryParse(DefaultParamValue, NumberStyles.Float, CultureInfo.InvariantCulture, out double numVal))
        {
            switch (SelectedSimBehavior)
            {
                case "resistor":
                    props[ComponentPropertyKeys.ResistanceOhms] = Math.Max(0.01, numVal).ToString("G10", CultureInfo.InvariantCulture);
                    break;
                case "capacitor":
                    props[ComponentPropertyKeys.CapacitanceFarads] = Math.Max(1e-12, numVal * 1e-6).ToString("G10", CultureInfo.InvariantCulture);
                    break;
                case "dc_source":
                    props[ComponentPropertyKeys.VoltageVolts] = numVal.ToString("G10", CultureInfo.InvariantCulture);
                    break;
                case "led":
                    props[ComponentPropertyKeys.ForwardVoltage] = Math.Clamp(numVal, 0.5, 5.5).ToString("G10", CultureInfo.InvariantCulture);
                    props[ComponentPropertyKeys.MaxCurrentMa] = "40";
                    props[ComponentPropertyKeys.Color] = "Red";
                    break;
                case "switch":
                    props[ComponentPropertyKeys.IsClosed] = "true";
                    break;
            }
        }

        return new ComponentTemplate
        {
            TypeId = cleanId,
            DisplayName = string.IsNullOrWhiteSpace(DisplayName) ? cleanId : DisplayName.Trim(),
            Category = string.IsNullOrWhiteSpace(SelectedCategory) ? "Custom Parts" : SelectedCategory,
            DesignatorPrefix = string.IsNullOrWhiteSpace(DesignatorPrefix) ? "U" : DesignatorPrefix.Trim(),
            Width = w,
            Height = h,
            OriginX = ox,
            OriginY = oy,
            Pins = pins,
            DefaultProperties = props,
            CustomSvgMarkup = svg,
            PackageFootprint = PackageFootprint,
            Model3DPath = Model3DPath,
            IsUserCustom = true
        };
    }

    public void RefreshPreviews()
    {
        var specs = PinRows
            .Select(p => (
                string.IsNullOrWhiteSpace(p.Name) ? "PIN" : p.Name.Trim(),
                string.IsNullOrWhiteSpace(p.Label) ? "PIN" : p.Label.Trim(),
                p.Kind))
            .ToList();

        var (w, h, _, _, pins) = BuildLayout(specs);
        PreviewDimensionsText = $"{w:0} x {h:0} px  |  {pins.Count} pins"
            + (CurrentNotice.Length > 0 ? $" • {CurrentNotice}" : "")
            + (SelectedSimBehavior == "ic_passthrough" ? " • pin loads only" : "");

        string svg = ResolveArtwork(w, h, pins);

        Preview2DBitmap = ComponentVisualRegistry.RenderPreviewBitmapFromMarkup(svg, 240, 140);
        if (Preview2DBitmap == null && Avalonia.Application.Current != null)
            PreviewDimensionsText += " • artwork could not be rendered";

        // Load external 3D CAD file if valid, otherwise render procedural 3D PCB package
        if (!string.IsNullOrWhiteSpace(Model3DPath) && File.Exists(Model3DPath))
        {
            try
            {
                _currentMesh = Model3DParser.LoadFromFile(Model3DPath);
                MeshUpdated?.Invoke(_currentMesh);
                return;
            }
            catch
            {
                // Fall back to procedural 3D package preview below
            }
        }

        _currentMesh = Model3DMesh.CreatePackageMesh(DisplayName, PackageFootprint, pins, TypeId);
        MeshUpdated?.Invoke(_currentMesh);
    }
}
