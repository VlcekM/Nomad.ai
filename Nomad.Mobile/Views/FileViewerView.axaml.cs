using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Nomad.Mobile.ViewModels;

namespace Nomad.Mobile.Views;

public partial class FileViewerView : UserControl
{
    public FileViewerView()
    {
        InitializeComponent();
    }

    private async void OnCopyClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is FileViewerViewModel { CanCopy: true } viewer && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(viewer.CopyText);
            viewer.ShowCopied();
        }
    }
}
