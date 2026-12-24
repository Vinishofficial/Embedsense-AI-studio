using Avalonia.Controls;
using Avalonia.Input;
using ElectroFlow.App.ViewModels;
using ElectroFlow.SimEngine.Models;

namespace ElectroFlow.App.Controls;

public partial class EngineeringConsole : UserControl
{
    public EngineeringConsole()
    {
        InitializeComponent();
    }

    public OscilloscopeControl Scope => ScopeControl;

    public void AppendScopeBatch(ScopeSampleBatch batch) => ScopeControl.AppendBatch(batch);

    public void InvalidateScope() => ScopeControl.InvalidateVisual();

    public void ClearScopeSamples() => ScopeControl.ClearSamples();

    public string GetChannelReadout(int channel) => ScopeControl.GetChannelReadout(channel);

    public void ScrollSerialToEnd()
    {
        if (SerialLogBox is not null)
            SerialLogBox.CaretIndex = SerialLogBox.Text?.Length ?? 0;
    }

    private void OnSerialTxKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is MainWindowViewModel vm)
        {
            vm.SendSerialInputCommand.Execute(null);
            e.Handled = true;
        }
    }
}
