using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace ElectroFlow.App.Controls;

public partial class TitleBar : UserControl
{
    public TitleBar()
    {
        InitializeComponent();
    }

    public event Action? MinimizeRequested;
    public event Action? MaximizeRestoreRequested;
    public event Action? FullscreenRequested;
    public event Action? CloseRequested;
    public event Action<PointerPressedEventArgs>? DragMoveRequested;

    public void SyncCaptionIcons(WindowState state)
    {
        if (WinMaxIconPath is not null &&
            Application.Current?.TryFindResource(state == WindowState.Maximized ? "IconWinRestore" : "IconWinMax", out var maxRes) == true &&
            maxRes is Geometry maxGeom)
        {
            WinMaxIconPath.Data = maxGeom;
        }

        if (WinFullscreenIconPath is not null &&
            Application.Current?.TryFindResource(state == WindowState.FullScreen ? "IconWinExitFullscreen" : "IconWinFullscreen", out var fsRes) == true &&
            fsRes is Geometry fsGeom)
        {
            WinFullscreenIconPath.Data = fsGeom;
        }
    }

    private void OnTitleBarBackgroundPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        // Strictly ignore clicks inside ANY button, search box, or interactive pill
        if (e.Source is Visual v &&
            (v.GetVisualAncestors().OfType<Button>().Any() ||
             v.GetVisualAncestors().OfType<TextBox>().Any() ||
             v is Button or TextBox))
        {
            return;
        }

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        if (e.ClickCount == 2)
        {
            MaximizeRestoreRequested?.Invoke();
            e.Handled = true;
            return;
        }

        DragMoveRequested?.Invoke(e);
    }

    private void OnMinimizeClicked(object? sender, RoutedEventArgs e) => MinimizeRequested?.Invoke();
    private void OnMaximizeRestoreClicked(object? sender, RoutedEventArgs e) => MaximizeRestoreRequested?.Invoke();
    private void OnFullscreenClicked(object? sender, RoutedEventArgs e) => FullscreenRequested?.Invoke();
    private void OnCloseClicked(object? sender, RoutedEventArgs e) => CloseRequested?.Invoke();
}
