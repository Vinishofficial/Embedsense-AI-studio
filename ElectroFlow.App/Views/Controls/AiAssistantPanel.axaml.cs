using System.Collections.Specialized;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using ElectroFlow.App.ViewModels;

namespace ElectroFlow.App.Views.Controls;

public partial class AiAssistantPanel : UserControl
{
    private AiAssistantViewModel? _vm;

    public AiAssistantPanel()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_vm is not null)
            _vm.ChatTurns.CollectionChanged -= OnChatTurnsChanged;

        _vm = DataContext as AiAssistantViewModel;
        if (_vm is not null)
            _vm.ChatTurns.CollectionChanged += OnChatTurnsChanged;
    }

    private void OnChatTurnsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        ChatScrollViewer?.ScrollToEnd();
    }

    private void OnPromptInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift) && _vm is not null && !_vm.IsBusy)
        {
            _vm.SendPromptCommand.Execute(null);
            e.Handled = true;
        }
    }

    private async void OnImportDocClicked(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null) return;

        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Import Technical Datasheet or Document",
            AllowMultiple = true,
            FileTypeFilter =
            [
                new FilePickerFileType("Datasheets & Manuals")
                {
                    Patterns = ["*.pdf", "*.txt", "*.md", "*.csv", "*.json", "*.lib", "*.sub", "*.mod"]
                }
            ]
        });

        foreach (var file in files)
        {
            string? path = file.TryGetLocalPath();
            if (!string.IsNullOrEmpty(path))
                await _vm.ImportDocumentAsync(path);
        }
    }

    private void OnRemoveDocClicked(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        if (sender is Button { Tag: string docId })
            _vm.RemoveDocumentCommand.Execute(docId);
    }
}
