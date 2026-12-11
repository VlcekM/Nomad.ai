using Avalonia.Input.Platform;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Nomad.App.ViewModels;

namespace Nomad.App.Views;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
    }

    #region Search

    /// <summary>
    /// Filters the pages by the view model's <see cref="SettingsViewModel.SearchText"/>.
    /// </summary>
    private readonly SettingsSearch _search = new();

    /// <summary>
    /// The view model whose search is followed.
    /// </summary>
    private SettingsViewModel? _searched;

    /// <summary>
    /// The settings opened: a search from before is gone, and typing goes into the search field.
    /// </summary>
    public void FocusSearch()
    {
        if (DataContext is SettingsViewModel vm) vm.SearchText = "";

        SearchBox.Focus();
    }

    /// <summary>
    /// Follows the new view model's search, and shows the pages for it.
    /// </summary>
    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_searched is not null) _searched.PropertyChanged -= OnViewModelChanged;

        _searched = DataContext as SettingsViewModel;
        if (_searched is not null) _searched.PropertyChanged += OnViewModelChanged;

        ApplySearch();
    }

    /// <summary>
    /// The search changed: the pages show its matches.
    /// </summary>
    private void OnViewModelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsViewModel.SearchText)) ApplySearch();
    }

    /// <summary>
    /// Shows the pages' matches for the current search (the current page whole without one), from the top.
    /// </summary>
    private void ApplySearch()
    {
        var query = _searched?.IsSearching == true ? _searched.SearchText : "";
        var any = _search.Apply(Pages, query);

        Pages.Classes.Set("searching", query.Length > 0);
        NoMatches.IsVisible = !any;
        PageScroll.Offset = default;
    }

    /// <summary>
    /// Ctrl+F goes to the search field; Esc in it clears a search before it closes the settings. Returns whether the key was used.
    /// </summary>
    private bool HandleSearchKey(KeyEventArgs e)
    {
        if (e.Key == Key.F && e.KeyModifiers == KeyModifiers.Control)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            return true;
        }

        if (e.Key == Key.Escape && _searched is { IsSearching: true } vm)
        {
            vm.SearchText = "";
            return true;
        }

        return false;
    }

    #endregion

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();

    private async void OnCopyDeviceCodeClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: AgentAccountViewModel agent } || string.IsNullOrEmpty(agent.DeviceCode))
        {
            return;
        }

        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(agent.DeviceCode);
            agent.NotifyCodeCopied();
        }
    }

    private async void OnCopyPhoneLinkClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SettingsViewModel { Hub: { PhoneLink: { Length: > 0 } link } hub })
        {
            return;
        }

        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(link);
            hub.NotifyLinkCopied();
        }
    }

    private async void OnCopyDeviceLinkClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SettingsViewModel { Hub: { NewDeviceLink: { Length: > 0 } link } hub })
        {
            return;
        }

        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(link);
            hub.NotifyDeviceLinkCopied();
        }
    }

    // A theme color's swatch: opens its picker.
    private void OnSwatchPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control swatch && e.GetCurrentPoint(swatch).Properties.IsLeftButtonPressed)
        {
            e.Handled = true;
            Avalonia.Controls.Primitives.FlyoutBase.ShowAttachedFlyout(swatch);
        }
    }

    private async void OnAddPhoneFolderClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SettingsViewModel vm || TopLevel.GetTopLevel(this) is not { } top)
        {
            return;
        }

        var result = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Folder the phone can start sessions in",
            AllowMultiple = false,
        });

        if (result.Count > 0 && result[0].TryGetLocalPath() is { } path)
        {
            vm.AddPhoneFolder(path);
        }
    }

    private static readonly FilePickerFileType PromptFiles = new("Text") { Patterns = ["*.txt", "*.md"] };

    private async void OnAddNoNewChatFolderClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SettingsViewModel vm || TopLevel.GetTopLevel(this) is not { } top)
        {
            return;
        }

        var folders = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Folder without new-chat suggestions",
            AllowMultiple = false,
        });

        if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } folder)
        {
            vm.AddNoNewChatFolder(folder);
        }
    }

    // A folder, then the text file that becomes the system prompt there.
    private async void OnAddFolderSystemPromptClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SettingsViewModel vm || TopLevel.GetTopLevel(this) is not { } top)
        {
            return;
        }

        var folders = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Folder the system prompt is for",
            AllowMultiple = false,
        });

        if (folders.Count == 0 || folders[0].TryGetLocalPath() is not { } folder)
        {
            return;
        }

        if (await PickPromptAsync(top, "System prompt for " + Path.GetFileName(folder.TrimEnd('\\', '/'))) is { } file)
        {
            vm.SetFolderSystemPrompt(folder, file);
        }
    }

    /// <summary>
    /// One agent's file for a listed folder (the button's Tag names the agent).
    /// </summary>
    private async void OnChooseSystemPromptClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SettingsViewModel vm || TopLevel.GetTopLevel(this) is not { } top) return;
        if (sender is not Button { DataContext: FolderSystemPromptRow row, Tag: string agent }) return;

        var codex = agent == "codex";
        var title = (codex ? "Codex" : "Claude Code") + " system prompt for " + Path.GetFileName(row.Folder);
        if (await PickPromptAsync(top, title) is { } file)
        {
            vm.SetFolderSystemPrompt(row.Folder, file, claude: !codex, codex: codex);
        }
    }

    /// <summary>
    /// Asks for the text file that becomes a system prompt; null when the picker is cancelled.
    /// </summary>
    private static async Task<string?> PickPromptAsync(TopLevel top, string title)
    {
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter = [PromptFiles, FilePickerFileTypes.All],
        });

        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    private static readonly FilePickerFileType ThemeFiles = new("Nomad.ai theme") { Patterns = ["*.json"] };

    private async void OnImportThemeClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SettingsViewModel vm || TopLevel.GetTopLevel(this) is not { } top)
        {
            return;
        }

        var result = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Import a theme",
            AllowMultiple = false,
            FileTypeFilter = [ThemeFiles, FilePickerFileTypes.All],
        });
        if (result.Count == 0)
        {
            return;
        }

        try
        {
            await using var stream = await result[0].OpenReadAsync();
            using var reader = new StreamReader(stream);
            vm.ImportTheme(await reader.ReadToEndAsync(), result[0].Name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            vm.ThemeFileProblem = $"Couldn't read {result[0].Name}: {ex.Message}";
        }
    }

    private async void OnExportThemeClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SettingsViewModel vm || TopLevel.GetTopLevel(this) is not { } top)
        {
            return;
        }

        var (fileName, json) = vm.ExportSelectedTheme();
        var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export the theme",
            SuggestedFileName = fileName,
            DefaultExtension = "json",
            FileTypeChoices = [ThemeFiles],
            ShowOverwritePrompt = true,
        });
        if (file is null)
        {
            return;
        }

        try
        {
            await using var stream = await file.OpenWriteAsync();
            if (stream.CanSeek)
            {
                stream.SetLength(0);
            }

            await using var writer = new StreamWriter(stream);
            await writer.WriteAsync(json);
            vm.ThemeFileProblem = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            vm.ThemeFileProblem = $"Couldn't export to {file.Name}: {ex.Message}";
        }
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        // Rebinding the Chat / Files key: the next key pressed (with its modifiers) is the new one; Esc keeps the old.
        if (DataContext is SettingsViewModel { IsCapturingFilesKey: true } vm)
        {
            e.Handled = true;
            if (e.Key == Key.Escape)
            {
                vm.IsCapturingFilesKey = false;
            }
            else if (e.Key is not (Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin))
            {
                vm.SetFilesViewKey(new KeyGesture(e.Key, e.KeyModifiers).ToString());
            }

            return;
        }

        if (HandleSearchKey(e))
        {
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
        }
    }

    private void Close()
    {
        if (TopLevel.GetTopLevel(this)?.DataContext is MainViewModel main)
        {
            main.CloseSettingsCommand.Execute(null);
        }
    }
}
