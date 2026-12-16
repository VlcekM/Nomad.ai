using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Nomad.Mobile.Markdown;
using Nomad.Mobile.ViewModels;

namespace Nomad.Mobile.Views;

public partial class ChatView : UserControl
{
    private ChatViewModel? _chat;

    // A chat just opened follows its first page to the end; after that only while the reader is near the end.
    private bool _firstPage = true;
    private bool _scrollPending;
    private bool _seekingEnd;

    /// <summary>
    /// How much of the transcript stays in view above a card, however long the card is.
    /// </summary>
    private const double TranscriptKept = 140;

    /// <summary>
    /// The least a card is given, even on a screen too short to keep that much transcript (the keyboard up on a small phone).
    /// </summary>
    private const double CardLeast = 180;

    public ChatView()
    {
        InitializeComponent();
        ComposerBar.SizeChanged += (_, _) => CapCardHeight();
        Scroller.ScrollChanged += OnScrollChanged;
        AddHandler(KeyDownEvent, OnViewKeyDown, RoutingStrategies.Tunnel);
        if (OperatingSystem.IsBrowser())
        {
            Composer.AddHandler(KeyDownEvent, OnBrowserComposerKeyDown, RoutingStrategies.Tunnel);
        }
        else
        {
            Nomad.App.Controls.MarkdownEditing.SetContinueOnEnter(Composer, true);
        }
    }

    /// <summary>In the browser app, Enter sends the message and Shift+Enter inserts a new line.</summary>
    private void OnBrowserComposerKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None && _chat is { } chat)
        {
            e.Handled = true;
            if (chat.SendCommand.CanExecute(null))
            {
                chat.SendCommand.Execute(null);
            }
        }
    }

    private void OnViewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _chat is { } chat)
        {
            if (chat.FileViewer is not null)
            {
                chat.CloseFileViewer();
                e.Handled = true;
            }
            else if (chat.SettingsPanel is not null)
            {
                chat.CloseSettings();
                e.Handled = true;
            }
        }
    }

    /// <summary>
    /// The screen changed size (turned, the keyboard opened or closed): the card's cap with it.
    /// </summary>
    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        CapCardHeight();
    }

    /// <summary>
    /// Caps the card waiting on an answer to what the top bar, the composer and a strip of transcript leave: a long question scrolls
    /// inside it instead of pushing the transcript off the screen.
    /// </summary>
    private void CapCardHeight()
    {
        var composer = ComposerBar.Bounds.Height + ComposerBar.Margin.Top + ComposerBar.Margin.Bottom;
        var left = Bounds.Height - TopBar.Bounds.Height - composer - TranscriptKept;
        CardHost.MaxHeight = Math.Max(CardLeast, left);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        if (_chat is not null)
        {
            _chat.EntriesAppended -= OnEntriesAppended;
        }

        _chat = DataContext as ChatViewModel;
        _firstPage = true;
        _scrollPending = false;
        _seekingEnd = false;
        if (_chat is not null)
        {
            _chat.EntriesAppended += OnEntriesAppended;
            if (_chat.Entries.Count > 0)
            {
                _firstPage = false;
                ScrollToEndSoon();
            }
        }

        base.OnDataContextChanged(e);
    }

    private bool AtBottom() => Scroller.Offset.Y >= Scroller.Extent.Height - Scroller.Viewport.Height - 2;

    private void OnScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (!_seekingEnd)
        {
            return;
        }

        if (AtBottom())
        {
            _seekingEnd = false;
            return;
        }

        // If the user scrolled away while extent didn't change, stop chasing the end.
        if (Math.Abs(e.OffsetDelta.Y) > 0.5 && e.ExtentDelta.Y == 0)
        {
            _seekingEnd = false;
            return;
        }

        // Virtualized items realized near the end can shift the extent: keep chasing until really at the bottom.
        ScrollToEndSoon();
    }

    /// <summary>New entries at the end: follow them, unless the user has scrolled up to read.</summary>
    private void OnEntriesAppended()
    {
        var scroller = Scroller;
        var nearEnd = scroller.Offset.Y >= scroller.Extent.Height - scroller.Viewport.Height - 120;
        if (nearEnd || _firstPage)
        {
            _firstPage = false;
            ScrollToEndSoon();
        }
    }

    private void ScrollToEndSoon()
    {
        if (_scrollPending)
        {
            return;
        }

        _scrollPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _scrollPending = false;
            if (!AtBottom())
            {
                _seekingEnd = true;
                Scroller.ScrollToEnd();
                if (AtBottom())
                {
                    _seekingEnd = false;
                }
            }
            else
            {
                _seekingEnd = false;
            }
        }, DispatcherPriority.Loaded);
    }

    /// <summary>The + beside the message box: the phone's own file picker, any number of files; they attach to the message.</summary>
    private async void OnAttachClick(object? sender, RoutedEventArgs e)
    {
        if (_chat is not { } chat || TopLevel.GetTopLevel(this)?.StorageProvider is not { CanOpen: true } storage)
        {
            return;
        }

        try
        {
            var picked = await storage.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Attach files", AllowMultiple = true });
            var files = new List<PickedFile>();
            var seen = new HashSet<Uri>();
            foreach (var file in picked)
            {
                // Some Android pickers put a single selection in both Intent.Data and Intent.ClipData, so Avalonia hands it back twice.
                if (file.Path is { } path && !seen.Add(path))
                {
                    continue;
                }

                long? size = null;
                try
                {
                    size = (long?)(await file.GetBasicPropertiesAsync()).Size;
                }
                catch (Exception)
                {
                    // Not every source says; the hub checks it anyway.
                }

                files.Add(new PickedFile(file.Name, size, file.OpenReadAsync));
            }

            chat.AddFiles(files);
        }
        catch (Exception ex)
        {
            chat.ShowProblem("Couldn't open the files: " + ex.Message);
        }
    }

    /// <summary>Hold a message, Copy text: its whole text, since the text itself isn't selectable (a drag on it scrolls).</summary>
    private async void OnCopyEntryClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: EntryViewModel entry } && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(entry.IsCard ? entry.CardText : entry.Text);
        }
    }

    /// <summary>Hold a message: below Copy text, an Open item for each web or mail link in it, the same as tapping the link.</summary>
    private void OnEntryMenuOpening(object? sender, EventArgs e)
    {
        if (sender is not MenuFlyout { Target.DataContext: EntryViewModel entry } menu)
        {
            return;
        }

        foreach (var old in menu.Items.OfType<MenuItem>().Where(i => i.Tag is string).ToList())
        {
            menu.Items.Remove(old);
        }

        foreach (var url in MarkdownBlock.LinksIn(entry.IsCard ? entry.CardText : entry.Text).Take(5))
        {
            var item = new MenuItem { Header = "Open " + Shortened(url), Tag = url };
            item.Click += async (_, _) => await OpenLinkAsync(url);
            menu.Items.Add(item);
        }
    }

    private static string Shortened(string url)
    {
        var shown = url.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) ? url[7..] : url.Replace("https://", "").Replace("http://", "");
        return shown.Length > 40 ? shown[..39] + "…" : shown;
    }

    private async Task OpenLinkAsync(string url)
    {
        if (!await MarkdownBlock.OpenAsync(this, url))
        {
            _chat?.ShowProblem("Couldn't open " + url);
        }
    }
}
