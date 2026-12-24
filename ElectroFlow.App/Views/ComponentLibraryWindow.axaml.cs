using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using ElectroFlow.App.ViewModels;
using ElectroFlow.Core.Catalog;
using ElectroFlow.Core.Import;

namespace ElectroFlow.App.Views;

public partial class ComponentLibraryWindow : Window
{
    private ComponentLibraryViewModel? _vm;

    public ComponentLibraryWindow()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Closed += (_, _) => Preview3D.Dispose();
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_vm is not null)
        {
            _vm.MeshUpdated -= OnMeshUpdated;
            _vm.RequestClose -= Close;
        }

        _vm = DataContext as ComponentLibraryViewModel;
        if (_vm is null) return;

        _vm.MeshUpdated += OnMeshUpdated;
        _vm.RequestClose += Close;
        Sync3DViewer(_vm.CurrentMesh);
    }

    private void OnMeshUpdated(Model3DMesh mesh) => Sync3DViewer(mesh);

    private void Sync3DViewer(Model3DMesh mesh)
    {
        if (_vm is null) return;
        Preview3D.Mesh = mesh;
        Preview3D.AutoRotate = _vm.AutoRotate3D;
        Preview3D.WireframeOnly = _vm.Wireframe3D;
    }

    private void OnTitleBarPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is Avalonia.Visual v && v.GetVisualAncestors().OfType<Button>().Any())
            return;
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            BeginMoveDrag(e);
    }

    private void OnCloseClicked(object? sender, RoutedEventArgs e) => Close();

    private void On3DOptionChanged(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        Preview3D.AutoRotate = _vm.AutoRotate3D;
        Preview3D.WireframeOnly = _vm.Wireframe3D;
    }

    private void OnReset3DCameraClicked(object? sender, RoutedEventArgs e) => Preview3D.ResetCamera();

    private void OnPinEdited(object? sender, RoutedEventArgs e) => _vm?.RefreshPreviews();

    private void OnPinKindChanged(object? sender, SelectionChangedEventArgs e) => _vm?.RefreshPreviews();

    private async void OnImportLibraryClicked(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Import Proteus, SPICE, KiCad, or EmbedSense Library",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("Electronic Libraries & Packages")
                {
                    Patterns = ["*.lib", "*.idx", "*.mdf", "*.sec", "*.edf", "*.mod", "*.sub", "*.kicad_sym", "*.efcomp", "*.json"]
                },
                new FilePickerFileType("All Files") { Patterns = ["*.*"] }
            ]
        });

        string? path = files.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrEmpty(path))
            _vm.ImportLibraryOrModelFile(path);
    }

    private async void OnImport3DModelClicked(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Import 3D PCB / Component CAD Model",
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
            _vm.Attach3DModelFile(path, createCandidateIfEmpty: true);
    }

    private async void OnAttach3DClicked(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Attach 3D CAD Model to Component",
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
            _vm.Attach3DModelFile(path, createCandidateIfEmpty: false);
    }

    private async void OnImportSvgClicked(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Select Custom Component SVG Symbol",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("SVG Vector Graphic") { Patterns = ["*.svg"] }]
        });

        string? path = files.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrEmpty(path))
            _vm.ImportCustomSvgFile(path);
    }

    private async void OnExportEfcompClicked(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var tmpl = _vm.BuildTemplate();
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export Portable ElectroFlow Component",
            DefaultExtension = "efcomp",
            SuggestedFileName = $"{tmpl.TypeId}.efcomp",
            FileTypeChoices = [new FilePickerFileType("ElectroFlow Component") { Patterns = ["*.efcomp", "*.json"] }]
        });

        string? path = file?.TryGetLocalPath();
        if (!string.IsNullOrEmpty(path))
        {
            UserComponentLibraryStore.ExportEfcomp(tmpl, path);
            _vm.StatusBanner = $"Exported {Path.GetFileName(path)} cleanly.";
        }
    }
}
