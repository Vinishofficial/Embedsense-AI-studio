using Avalonia.Controls;
using Avalonia.Input;
using ElectroFlow.App.ViewModels;

namespace ElectroFlow.App.Controls;

public partial class FirmwarePanel : UserControl
{
    public FirmwarePanel()
    {
        InitializeComponent();
        KeyDown += OnPanelKeyDown;
    }

    private void OnPanelKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && e.KeyModifiers.HasFlag(KeyModifiers.Control) &&
            DataContext is MainWindowViewModel vm)
        {
            vm.ToggleFirmwareFindCommand.Execute(null);
            if (vm.IsFirmwareFindVisible)
                FirmwareFindBox.Focus();
            e.Handled = true;
        }
    }
}
