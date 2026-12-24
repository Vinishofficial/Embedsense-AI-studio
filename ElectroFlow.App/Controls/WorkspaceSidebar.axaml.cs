using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using ElectroFlow.App.ViewModels;

namespace ElectroFlow.App.Controls;

public partial class WorkspaceSidebar : UserControl
{
    public WorkspaceSidebar()
    {
        InitializeComponent();
    }

    public void FocusSearch()
    {
        LibrarySearchBox?.Focus();
    }

    private async void OnSpecCardPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        // Do not start placement/drag when clicking the nested 3D peek button
        if (e.Source is Avalonia.Visual v && v.GetVisualAncestors().OfType<Button>().Any())
            return;

        if (sender is not Control { DataContext: ComponentPaletteItem item } || DataContext is not MainWindowViewModel vm)
            return;

        vm.PlaceComponentCommand.Execute(item.TypeId);

        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            var transfer = new DataTransfer();
            transfer.Add(DataTransferItem.CreateText(item.TypeId));
            await DragDrop.DoDragDropAsync(e, transfer, DragDropEffects.Copy);
        }
    }

    private void OnPeek3DClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string typeId } && DataContext is MainWindowViewModel vm)
        {
            vm.InspectType3DCommand.Execute(typeId);
            e.Handled = true;
        }
    }

    private void OnLoadDemoClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string demoName } && DataContext is MainWindowViewModel vm)
        {
            vm.SelectedDemo = demoName;
            vm.LoadDemoByName(demoName);
        }
    }

    private void OnLoadRecentClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string path } && DataContext is MainWindowViewModel vm && File.Exists(path))
        {
            vm.LoadDocumentFromPath(path);
        }
    }
}
