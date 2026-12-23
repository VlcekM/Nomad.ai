using Avalonia.Input.Platform;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Nomad.App.ViewModels;
using Nomad.Core.Agents;
using Nomad.Core.Files;

namespace Nomad.App.Views;

public partial class SessionView : UserControl
{
    private SessionViewModel? _vm;
    private bool _follow = true;

    /// <summary>
    /// Multi-answer questions have independent checkmarks. Leave single-answer choices to normal button handling.
    /// </summary>
    private static void OnOptionPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is not Control { DataContext: QuestionOption option } source) return;
        if (e.GetCurrentPoint(source).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed) return;

        var button = source as Button ?? source.FindAncestorOfType<Button>();
        if (button?.FindAncestorOfType<ItemsControl>()?.DataContext is not QuestionEntry { MultiSelect: true } question) return;

        Controls.CheckSweep<QuestionOption>.Begin(button, e, option, o => o.IsSelected, question.Pick);
    }

    public SessionView()
    {
        InitializeComponent();
        AddHandler(PointerPressedEvent, OnOptionPressed, RoutingStrategies.Tunnel);
        Whip.Cracked += scripted => _ = Vm?.CrackWhipAsync(scripted);
        AddHandler(Controls.ChatImage.PreviewRequestedEvent, (_, e) =>
        {
            if (e.Source is Controls.ChatImage { Savable: { } image })
            {
                OpenPreview([image], 0);
                e.Handled = true;
            }
        });
        Composer.AddHandler(KeyDownEvent, OnComposerKeyDown, RoutingStrategies.Tunnel);
        Composer.AddHandler(ContextRequestedEvent, OnComposerContextRequested, RoutingStrategies.Tunnel);
        Composer.ContextMenu = BuildComposerMenu();
        Composer.AddHandler(KeyDownEvent, OnComposerCtrlDown, RoutingStrategies.Tunnel, handledEventsToo: true);
        Composer.AddHandler(KeyUpEvent, (_, e) =>
        {
            if (e.Key is Key.LeftCtrl or Key.RightCtrl)
            {
                ShowSendInstantly(false);
            }
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        Composer.LostFocus += (_, _) => ShowSendInstantly(false);
        SendButton.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (e.KeyModifiers == KeyModifiers.Control && e.GetCurrentPoint(SendButton).Properties.IsLeftButtonPressed
                && Vm is { } vm && vm.SendNowFromComposer())
            {
                _follow = true;
                ShowSendInstantly(false);
                e.Handled = true;
            }
        }, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnViewKeyDown, RoutingStrategies.Bubble);
        AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);
        QueueList.AddHandler(KeyDownEvent, OnQueuedEditKeyDown, RoutingStrategies.Tunnel);
        Scroller.ScrollChanged += OnScrollChanged;

        // Chips keep their hover fill while their menu is open, as in the original.
        TrackOpen(ModelChip, ModelChip.Flyout);
        TrackOpen(BackendChip, BackendChip.Flyout);
        TrackOpen(ModeRow, FlyoutBase.GetAttachedFlyout(ModeRow));
        TrackOpen(DefaultAgentRow, FlyoutBase.GetAttachedFlyout(DefaultAgentRow));
        TrackOpen(DefaultModelRow, FlyoutBase.GetAttachedFlyout(DefaultModelRow));
        TrackOpen(FolderChip, FlyoutBase.GetAttachedFlyout(FolderChip));
        TrackOpen(AdditionalFoldersChip, AdditionalFoldersChip.Flyout);
        AdditionalFolderList.ContainerPrepared += (_, e) => Controls.Entrance.Play(e.Container);
        TrackOpen(UsageChip, UsageChip.Flyout);
        if (ModelChip.Flyout is { } models)
        {
            models.Closed += (_, _) => HideModelSubmenus();

            // Models starred or unstarred since it was last open move to (or from) the top now, not under the pointer.
            ((PopupFlyoutBase)models).Opening += (_, _) =>
            {
                if (Vm is { } vm)
                {
                    if (vm.IsOpenCode) vm.LoadCatalog();
                    vm.RebuildOptions();
                }
            };
        }

        // Classic focuses the composer on a blank page click. Chat leaves focus where the user clicked.
        AddHandler(PointerReleasedEvent, OnPageClicked, RoutingStrategies.Bubble, handledEventsToo: true);

        // Below these widths the full row (folder, git, four model chips, effort, ring) would not fit: first the
        // other model chips go, then the branch name and the effort's name.
        SizeChanged += (_, e) =>
        {
            StatusRow.Classes.Set("narrow", e.NewSize.Width < 1100);
            StatusRow.Classes.Set("tight", e.NewSize.Width < 880);
        };
        if (UsageChip.Flyout is { } usage)
        {
            usage.Opened += (_, _) => _ = Vm?.Usage is OpenCodeCostViewModel cost ? cost.OpenAsync() : Vm?.Usage.RefreshAsync();
        }

        // The effort thumb glides while dragged and settles on the nearest stop when let go.
        EffortSlider.Released += (_, _) => Vm?.SnapEffort();
        MenuEffortSlider.Released += (_, _) => Vm?.SnapEffort();

        // New transcript items, attachments and queued prompts fade and slide in; activity lines carry a class
        // so "Show activity" can leave them out. The transcript is virtualized, so its containers are prepared again
        // whenever they scroll into view: only items added since the session was shown animate, once (and not when built
        // out of view only to be measured).
        Transcript.ItemTemplate = new Controls.FreshTemplate(DataTemplates);
        Transcript.ContainerPrepared += (_, e) =>
        {
            e.Container.Classes.Set("activity", e.Container.DataContext is ThinkingItem or ToolGroupItem);
            if (!MeasuringAhead && e.Container.DataContext is { } item && _fresh.Remove(item))
            {
                Controls.Entrance.Play(e.Container);
            }
        };
        // Showing or leaving out activity changes the items' heights, the ones out of view too. (The list's classes also
        // hold its pseudoclasses, :pointerover and the like, which change nothing.)
        Transcript.Classes.CollectionChanged += (_, e) =>
        {
            if (e.NewItems?.Contains("quiet") == true || e.OldItems?.Contains("quiet") == true)
            {
                (Transcript.ItemsPanelRoot as Controls.TranscriptPanel)?.ForgetHeights();
            }
        };
        AttachmentList.ContainerPrepared += (_, e) => Controls.Entrance.Play(e.Container);
        if (PlusButton.Flyout is PopupFlyoutBase plus)
        {
            plus.Opening += (_, _) => Vm?.RefreshSavedWorkflows(); // Saved workflows are listed as the menu opens.
        }

        QueueList.ContainerPrepared += (_, e) => Controls.Entrance.Play(e.Container);

        // The "/" menu is as wide as the composer.
        ComposerBar.SizeChanged += (_, e) => CommandMenu.Width = e.NewSize.Width;

        // Images dropped anywhere on the session are attached; other files go in as their paths.
        DragDrop.SetAllowDrop(this, true);
        // Moving from one of its controls to another leaves the one and enters the next in the same breath, so the
        // hint stays put; leaving the window takes it away.
        AddHandler(DragDrop.DragEnterEvent, OnDragOver);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, (_, _) => ShowDropHint(false));
        AddHandler(DragDrop.DropEvent, OnDrop);

        // Find in the chat (Ctrl+F).
        FindMarks.Source = Transcript;
        FindMarks.Scroller = Scroller;
        FindBox.TextChanged += (_, _) =>
        {
            if (IsFindOpen)
            {
                RunFind(keep: false);
            }
        };
        FindBox.AddHandler(KeyDownEvent, OnFindKeyDown, RoutingStrategies.Tunnel);
        Scroller.ScrollChanged += (_, _) => FindMarks.InvalidateVisual();
        Transcript.LayoutUpdated += (_, _) =>
        {
            if (IsFindOpen)
            {
                FindMarks.InvalidateVisual();
            }
        };
        _findRefresh = new DispatcherTimer(TimeSpan.FromMilliseconds(120), DispatcherPriority.Background, (_, _) =>
        {
            _findRefresh!.Stop();
            if (IsFindOpen && _findItemsChanged)
            {
                RunFind(keep: true);
            }
            else if (IsFindOpen)
            {
                MarkCurrent(glide: false, scroll: false);
            }

            _findItemsChanged = false;
        });

        // Items scrolled into view (the list is virtualized) get their marks.
        Transcript.ContainerPrepared += (_, _) =>
        {
            if (IsFindOpen && !MeasuringAhead && !_findRefresh.IsEnabled)
            {
                _findRefresh.Start();
            }
        };
    }

    // Off while a session's items are first created (history, switching sessions): only new ones animate.
    private bool _animateNew;

    // Transcript items added since, not yet shown: their entrance plays when their container is first prepared.
    private readonly HashSet<object> _fresh = [];

    private static void TrackOpen(Button chip, FlyoutBase? flyout)
    {
        if (flyout is null)
        {
            return;
        }

        flyout.Opened += (_, _) => chip.Classes.Add("open");
        flyout.Closed += (_, _) => chip.Classes.Remove("open");
    }

    private SessionViewModel? Vm => DataContext as SessionViewModel;

    private bool MeasuringAhead => Transcript.ItemsPanelRoot is Controls.TranscriptPanel { IsMeasuringAhead: true };

    // ------------------------------------------------------------------ binding to the session

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        CloseFind(focusComposer: false);
        CloseDocPreview(focusComposer: false);
        ClosePreview(focusComposer: false);
        Attach(VisualRoot is not null ? Vm : null);
        _follow = true;
        ScrollDownButton.IsVisible = false;
        ScrollToEndSoon();
        FocusComposerSoon();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (e.RootVisual is InputElement root)
        {
            root.AddHandler(PointerPressedEvent, OnWindowPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        }

        Attach(Vm);
        FocusComposerSoon();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (e.RootVisual is InputElement root) root.RemoveHandler(PointerPressedEvent, OnWindowPressed);

        base.OnDetachedFromVisualTree(e);
        Attach(null);
    }

    private void Attach(SessionViewModel? vm)
    {
        if (ReferenceEquals(vm, _vm))
        {
            return;
        }

        if (_vm is not null)
        {
            _vm.ContentChanged -= OnContentChanged;
            _vm.RevealRequested -= OnRevealRequested;
            _vm.ComposerEndRequested -= OnComposerEndRequested;
            _vm.Items.CollectionChanged -= OnItemsChanged;
        }

        _vm = vm;
        _animateNew = false;
        _fresh.Clear();
        if (_vm is not null)
        {
            _vm.ContentChanged += OnContentChanged;
            _vm.RevealRequested += OnRevealRequested;
            _vm.ComposerEndRequested += OnComposerEndRequested;
            _vm.Items.CollectionChanged += OnItemsChanged;
            Dispatcher.UIThread.Post(() => _animateNew = true, DispatcherPriority.Background);
        }
    }

    private void OnComposerEndRequested() =>
        Dispatcher.UIThread.Post(() =>
        {
            Composer.Focus();
            Composer.CaretIndex = Composer.Text?.Length ?? 0;
        }, DispatcherPriority.Loaded);

    /// <summary>Brings an item (a workflow's card, from the side panel) into view.</summary>
    private void OnRevealRequested(TranscriptItem item)
    {
        if (_vm?.Items.IndexOf(item) is not (>= 0 and var index))
        {
            return;
        }

        Transcript.ScrollIntoView(index);
        Dispatcher.UIThread.Post(() => Transcript.ContainerFromIndex(index)?.BringIntoView(), DispatcherPriority.Loaded);
    }

    private void OnItemsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
        {
            _fresh.Clear();
        }
        else if (e.OldItems is { } old)
        {
            foreach (var item in old)
            {
                _fresh.Remove(item);
            }
        }

        if (e.NewItems is { } added && _animateNew && Vm is { IsLoadingHistory: false })
        {
            foreach (var item in added)
            {
                _fresh.Add(item);
            }
        }
    }

    // ------------------------------------------------------------------ auto-follow

    private void OnContentChanged()
    {
        // Streamed text replaces its blocks: find the matches again once it settles a moment.
        if (IsFindOpen)
        {
            _findItemsChanged = true;
            if (!_findRefresh.IsEnabled)
            {
                _findRefresh.Start();
            }
        }

        if (_follow)
        {
            ScrollToEndSoon();
        }
    }

    private void OnScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        var atBottom = AtBottom();
        TopFade.Opacity = Scroller.Offset.Y > 4 ? 1 : 0;
        if (_seekingEnd)
        {
            // On the way to the end: the items realized there are seldom as tall as the virtualized list guessed, so
            // the end moves on as it is reached; keep after it until really there.
            _seekingEnd = !atBottom;
            if (_seekingEnd)
            {
                ScrollToEndSoon();
            }
        }
        else if (Math.Abs(e.OffsetDelta.Y) > 0.5)
        {
            // The user moved: follow again only once back at the bottom.
            _follow = atBottom;
        }
        else if ((e.ExtentDelta.Y != 0 || e.ViewportDelta.Y != 0) && _follow && !atBottom)
        {
            ScrollToEndSoon();
        }

        ScrollDownButton.IsVisible = !_follow && !atBottom;
    }

    // Set while ScrollToEnd chases an end that moves as the last items are realized (see OnScrollChanged).
    private bool _seekingEnd;
    private bool _scrollToEndPosted;

    private void ScrollToEndSoon()
    {
        if (_scrollToEndPosted)
        {
            return;
        }

        _scrollToEndPosted = true;
        Dispatcher.UIThread.Post(ScrollToEnd, DispatcherPriority.Loaded);
    }

    private void ScrollToEnd()
    {
        _scrollToEndPosted = false;
        // Already there, nothing moves and no ScrollChanged would end the chase.
        _seekingEnd = !AtBottom();
        Scroller.ScrollToEnd();
    }

    private bool AtBottom() => Scroller.Offset.Y >= Scroller.Extent.Height - Scroller.Viewport.Height - 24;

    private void OnScrollDownClick(object? sender, RoutedEventArgs e)
    {
        _follow = true;
        ScrollToEnd();
        ScrollDownButton.IsVisible = false;
    }

    /// <summary>The status row's git chips (branch, worktree switch), which glide to and from the title bar's.</summary>
    public (Control Branch, Control Worktree) GitChips => (BranchChip, WorktreeToggle);

    public void FocusComposerSoon() =>
        Dispatcher.UIThread.Post(() => Composer.Focus(), DispatcherPriority.Loaded);

    // ------------------------------------------------------------------ find in the chat (Ctrl+F)

    private readonly DispatcherTimer _findRefresh;
    private bool _findItemsChanged;

    /// <summary>Every match in the session's items (the n-th in an item's text), in order, and the current one.</summary>
    private readonly List<(TranscriptItem Item, int Occurrence)> _findHits = [];
    private int _findHit = -1;

    private bool IsFindOpen => FindBar.Classes.Contains("open");

    /// <summary>The find bar's text (searched as it changes).</summary>
    public string? FindText
    {
        get => FindBox.Text;
        set => FindBox.Text = value;
    }

    /// <summary>
    /// <c>--dev-scroll</c>: moves the transcript by this many pixels, negative ones up.
    /// </summary>
    public void ScrollTranscriptBy(double pixels) => Scroller.Offset += new Vector(0, pixels);

    /// <summary>
    /// <c>--dev-whip</c>: the whip is taken off its peg and cracked once.
    /// </summary>
    public void PlayWhipDemo() => Whip.PlayDemo();

    /// <summary>
    /// Opens the find bar (or, open, selects its text again), with the text selected in the transcript if there is a
    /// short one. False when there is no conversation to search.
    /// </summary>
    public bool OpenFind()
    {
        if (Vm is not { IsNew: false, HasOpenSubagent: false })
        {
            return false;
        }

        var selected = Transcript.GetVisualDescendants().OfType<SelectableTextBlock>()
            .Where(b => b.IsEffectivelyVisible)
            .Select(b => b.SelectedText)
            .FirstOrDefault(t => t is { Length: > 0 and <= 100 } && !t.Contains('\n'));
        var wasOpen = IsFindOpen;
        FindBar.Classes.Add("open");
        FindBox.IsEnabled = true;
        FindMarks.Opacity = 1;
        if (selected is not null && selected != FindBox.Text)
        {
            FindBox.Text = selected; // Searches.
        }
        else if (!wasOpen)
        {
            RunFind(keep: false);
        }

        FindBox.Focus();
        FindBox.SelectAll();
        return true;
    }

    private void CloseFind(bool focusComposer = true)
    {
        if (!IsFindOpen)
        {
            return;
        }

        FindBar.Classes.Remove("open");
        FindBox.IsEnabled = false;
        FindMarks.Opacity = 0;
        _findRefresh.Stop();

        // The marks fade out with the bar, then go.
        DispatcherTimer.RunOnce(() =>
        {
            if (!IsFindOpen)
            {
                FindMarks.Clear();
                _findHits.Clear();
                _findHit = -1;
            }
        }, TimeSpan.FromMilliseconds(220));
        if (focusComposer)
        {
            FocusComposerSoon();
        }
    }

    private void OnFindKeyDown(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                CloseFind();
                break;
            case Key.Enter or Key.F3 when e.KeyModifiers == KeyModifiers.Shift:
                FindStep(-1);
                break;
            case Key.Enter or Key.F3 when e.KeyModifiers == KeyModifiers.None:
                FindStep(1);
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    private void OnFindPreviousClick(object? sender, RoutedEventArgs e) => FindStep(-1);

    private void OnFindNextClick(object? sender, RoutedEventArgs e) => FindStep(1);

    private void OnFindCloseClick(object? sender, RoutedEventArgs e) => CloseFind();

    private void FindStep(int delta)
    {
        if (_findHits.Count == 0)
        {
            return;
        }

        _findHit = ((_findHit + delta) % _findHits.Count + _findHits.Count) % _findHits.Count;
        UpdateFindCount();
        MarkCurrent(glide: true, scroll: true);
    }

    /// <summary>The text an item shows, as find searches it (thinking only when it is open and activity shows).</summary>
    private static string? FindableText(TranscriptItem item, bool activity) => item switch
    {
        UserMessageItem user => user.Text,
        AssistantTextItem text => text.Text,
        ThinkingItem { IsNarration: true } thinking when activity => thinking.Text,
        ThinkingItem { IsExpanded: true } thinking when activity => thinking.DisplayText,
        ErrorItem error => error.Message,
        NoticeItem notice => notice.Text,
        SentFilesItem files => files.Caption,
        PermissionItem permission => permission.Detail,
        _ => null,
    };

    /// <summary>
    /// Finds the box's text in every item, not only those the virtualized list has made. A new search starts at the
    /// first match from the top of the view down and glides to it; <paramref name="keep"/> (the text changed while
    /// streaming) stays on the same match without scrolling.
    /// </summary>
    private void RunFind(bool keep)
    {
        var query = FindBox.Text ?? "";
        var previous = _findHit >= 0 && _findHit < _findHits.Count ? _findHits[_findHit] : default;
        var previousIndex = _findHit;
        _findHits.Clear();
        var first = !keep ? FirstVisibleIndex() : 0;
        var firstVisibleHit = -1;
        if (query.Length > 0 && Vm is { } vm)
        {
            for (var itemIndex = 0; itemIndex < vm.Items.Count; itemIndex++)
            {
                var item = vm.Items[itemIndex];
                if (FindableText(item, vm.ShowActivity) is { Length: > 0 } text)
                {
                    var count = Controls.FindHighlights.Count(text, query);
                    if (count > 0 && firstVisibleHit < 0 && itemIndex >= first)
                    {
                        firstVisibleHit = _findHits.Count;
                    }

                    for (var n = 0; n < count; n++)
                    {
                        _findHits.Add((item, n));
                    }
                }
            }
        }

        if (_findHits.Count == 0)
        {
            _findHit = -1;
        }
        else if (keep && previous.Item is not null)
        {
            var same = _findHits.IndexOf(previous);
            _findHit = same >= 0 ? same : Math.Clamp(previousIndex, 0, _findHits.Count - 1);
        }
        else
        {
            _findHit = Math.Max(0, firstVisibleHit);
        }

        UpdateFindCount();
        MarkCurrent(glide: false, scroll: !keep);
    }

    /// <summary>The index of the first item showing at the top of the view.</summary>
    private int FirstVisibleIndex()
    {
        var first = int.MaxValue;
        foreach (var container in Transcript.GetRealizedContainers())
        {
            if (container.TranslatePoint(new Point(0, container.Bounds.Height), Scroller) is { Y: > 0 })
            {
                first = Math.Min(first, Transcript.IndexFromContainer(container));
            }
        }

        return first == int.MaxValue ? 0 : first;
    }

    /// <summary>
    /// Marks the matches in the items there are now and the current one among them; with <paramref name="scroll"/> it
    /// brings that one into view first if its item has not been made yet.
    /// </summary>
    private void MarkCurrent(bool glide, bool scroll)
    {
        var query = FindBox.Text ?? "";
        FindMarks.Search(query);
        if (_findHit < 0 || _findHit >= _findHits.Count || Vm is not { } vm)
        {
            return;
        }

        var (item, occurrence) = _findHits[_findHit];
        var index = vm.Items.IndexOf(item);
        if (index < 0)
        {
            return;
        }

        if (Transcript.ContainerFromIndex(index) is { } container && FindMarks.Pick(container, occurrence, glide))
        {
            if (scroll)
            {
                ScrollToMatch();
            }

            return;
        }

        if (!scroll)
        {
            return;
        }

        Transcript.ScrollIntoView(index);
        Dispatcher.UIThread.Post(() =>
        {
            FindMarks.Search(query);
            if (Transcript.ContainerFromIndex(index) is { } made && FindMarks.Pick(made, occurrence, glide: false))
            {
                ScrollToMatch();
            }
        }, DispatcherPriority.Loaded);
    }

    private void UpdateFindCount() =>
        FindCount.Text = string.IsNullOrEmpty(FindBox.Text) ? "" : _findHits.Count == 0 ? "No results" : $"{_findHit + 1} of {_findHits.Count}";
    /// <summary>Glides the current match into view (and a tool's own scroller, if it is in one), near the middle.</summary>
    private void ScrollToMatch()
    {
        if (FindMarks.Matches.Count == 0 || FindMarks.Current < 0)
        {
            return;
        }

        var block = FindMarks.Matches[FindMarks.Current].Block;
        var movedInner = false;
        for (var visual = block.GetVisualParent(); visual is not null && !ReferenceEquals(visual, Scroller); visual = visual.GetVisualParent())
        {
            if (visual is ScrollViewer inner && FindMarks.CurrentRect(inner) is { } within
                && (within.Top < 0 || within.Bottom > inner.Viewport.Height || within.Left < 0 || within.Right > inner.Viewport.Width))
            {
                inner.Offset = new Vector(
                    Math.Max(0, inner.Offset.X + within.Left - 16),
                    Math.Max(0, inner.Offset.Y + within.Center.Y - (inner.Viewport.Height / 2)));
                movedInner = true;
            }
        }

        if (movedInner)
        {
            Dispatcher.UIThread.Post(ScrollOuterToMatch, DispatcherPriority.Loaded);
        }
        else
        {
            ScrollOuterToMatch();
        }
    }

    private void ScrollOuterToMatch()
    {
        // Clear of the find bar and the fade at the top, and of the bottom edge.
        if (FindMarks.CurrentRect(Scroller) is { } rect && (rect.Top < 56 || rect.Bottom > Scroller.Viewport.Height - 24))
        {
            Controls.SmoothScroll.GlideTo(Scroller, Scroller.Offset.Y + rect.Center.Y - (Scroller.Viewport.Height / 2));
        }
    }

    // ------------------------------------------------------------------ keyboard

    private bool TakeSuggestion()
    {
        if (Vm?.AcceptSuggestion() != true)
        {
            return false;
        }

        Composer.Focus();
        Composer.CaretIndex = Composer.Text?.Length ?? 0;
        return true;
    }

    // A right-click on the empty composer takes the suggestion instead of opening the edit menu.
    private void OnComposerContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (Vm is { HasSuggestion: true } && TakeSuggestion())
        {
            e.Handled = true;
            return;
        }

        // Tunnels in before the menu opens, so its items show what applies right now.
        if (Composer.ContextMenu is { } menu)
        {
            var items = menu.Items.OfType<MenuItem>().ToList();
            items[0].IsEnabled = Composer.CanCut;
            items[1].IsEnabled = Composer.CanCopy;
            items[2].IsEnabled = Composer.CanPaste;
            items[3].IsEnabled = !string.IsNullOrEmpty(Composer.Text);
        }
    }

    // The composer's theme has no edit menu of its own. Paste attaches images like Ctrl+V does.
    private ContextMenu BuildComposerMenu()
    {
        MenuItem Item(string header, string gesture, Action action)
        {
            var item = new MenuItem { Header = header, InputGesture = KeyGesture.Parse(gesture) };
            item.Click += (_, _) =>
            {
                Composer.Focus();
                action();
            };
            return item;
        }

        var menu = new ContextMenu();
        menu.Items.Add(Item("Cut", "Ctrl+X", Composer.Cut));
        menu.Items.Add(Item("Copy", "Ctrl+C", Composer.Copy));
        menu.Items.Add(Item("Paste", "Ctrl+V", () =>
        {
            if (Vm is { } vm)
            {
                _ = PasteIntoComposerAsync(vm);
            }
            else
            {
                Composer.Paste();
            }
        }));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Select all", "Ctrl+A", Composer.SelectAll));
        return menu;
    }

    private async Task PasteIntoComposerAsync(SessionViewModel vm)
    {
        if (await Infrastructure.PromptImages.FromClipboardAsync(TopLevel.GetTopLevel(this)?.Clipboard) is { Count: > 0 } images)
        {
            if (Vm == vm)
            {
                vm.AddAttachments(images);
            }
        }
        else if (Vm == vm)
        {
            Composer.Paste();
        }
    }

    private async void OnComposerKeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is not { } vm)
        {
            return;
        }

        // The "/" menu takes the arrows, Tab, Enter and Esc while it is open.
        if (vm.IsCommandMenuOpen && vm.SelectedCommand is { } command)
        {
            switch (e.Key)
            {
                case Key.Up or Key.Down:
                    vm.MoveCommandSelection(e.Key == Key.Up ? -1 : 1);
                    ScrollSelectedCommandIntoView();
                    e.Handled = true;
                    return;
                case Key.Tab:
                case Key.Enter when (e.KeyModifiers & KeyModifiers.Shift) == 0:
                    var complete = vm.AcceptCommand(command);
                    Composer.CaretIndex = Composer.Text?.Length ?? 0;
                    e.Handled = true;
                    if (e.Key == Key.Enter && complete)
                    {
                        _follow = true;
                        vm.SendCommand.Execute(null);
                    }

                    return;
                case Key.Escape:
                    vm.DismissCommandMenu();
                    e.Handled = true;
                    return;
            }
        }

        // A suggested prompt (ghost text in the empty composer): Tab or → takes it, Esc dismisses it.
        if (vm.HasSuggestion && e.KeyModifiers == KeyModifiers.None)
        {
            switch (e.Key)
            {
                case Key.Tab or Key.Right when TakeSuggestion():
                    e.Handled = true;
                    return;
                case Key.Escape:
                    vm.Suggestion = null;
                    e.Handled = true;
                    return;
            }
        }

        // Ctrl+V with an image (or image files) on the clipboard attaches it; text pastes as usual.
        if ((e.Key == Key.V && e.KeyModifiers == KeyModifiers.Control) || (e.Key == Key.Insert && e.KeyModifiers == KeyModifiers.Shift))
        {
            e.Handled = true;
            await PasteIntoComposerAsync(vm);
            return;
        }

        switch (e.Key)
        {
            // While Claude works, Ctrl+Enter stops it and sends at once (or queues the prompt, if set so).
            case Key.Enter when e.KeyModifiers == KeyModifiers.Control && vm.SendNowFromComposer():
                _follow = true;
                e.Handled = true;
                break;

            case Key.Enter when (e.KeyModifiers & KeyModifiers.Shift) == 0:
                e.Handled = true;
                if (vm.PendingPermission is not null && string.IsNullOrWhiteSpace(vm.ComposerText))
                {
                    vm.AnswerPending(PermissionChoice.Allow);
                }
                else if (vm.SendCommand.CanExecute(null))
                {
                    _follow = true;
                    vm.SendCommand.Execute(null);
                }

                break;

            case Key.Escape:
                e.Handled = HandleEscape(vm);
                break;

            // ↑ in an empty composer edits the last queued prompt.
            case Key.Up when e.KeyModifiers == KeyModifiers.None && vm.ComposerText.Length == 0 && !vm.HasAttachments && vm.Queued.Count > 0:
                BeginQueuedEdit(vm.Queued[^1]);
                e.Handled = true;
                break;

            // Ctrl+Shift+1…4: a favorite or default model (Ctrl+1…9 alone opens a session from the sidebar).
            case >= Key.D1 and <= Key.D4 when e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) && vm.ShortcutModels.Count > 0:
                vm.SelectShortcutModel(e.Key - Key.D1);
                e.Handled = true;
                break;
        }
    }

    /// <summary>Enter / Esc anywhere in the session (outside text boxes) answer a pending permission.</summary>
    private void OnViewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || Vm is not { } vm || e.Source is TextBox)
        {
            return;
        }

        if (e.Key == Key.Enter && vm.PendingPermission is not null)
        {
            vm.AnswerPending(PermissionChoice.Allow);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = HandleEscape(vm);
        }
    }

    /// <summary>Enter in a question card's free-text box submits the answers, Esc skips the question.</summary>
    private void OnQuestionOtherKeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is not { } vm || e.Key is not (Key.Enter or Key.Escape))
        {
            return;
        }

        vm.AnswerPending(e.Key == Key.Enter ? PermissionChoice.Allow : PermissionChoice.Deny);
        e.Handled = true;
        if (vm.PendingPermission is null)
        {
            FocusComposerSoon();
        }
    }

    private static bool HandleEscape(SessionViewModel vm)
    {
        if (vm.PendingPermission is not null)
        {
            vm.AnswerPending(PermissionChoice.Deny);
            return true;
        }

        // A running turn is stopped with the Stop button only: Esc no longer interrupts it.
        return false;
    }

    // ------------------------------------------------------------------ menus

    /// <summary>
    /// Starts editing from the currently displayed card order each time the flyout opens.
    /// </summary>
    private void OnUsageDashboardOpening(object? sender, EventArgs e) => Vm?.UsageDashboard.BeginEdit();

    /// <summary>
    /// Closes the flyout and discards its draft.
    /// </summary>
    private void OnCancelUsageDashboardClick(object? sender, RoutedEventArgs e) => UsageDashboardButton.Flyout?.Hide();

    /// <summary>
    /// Saves the new card order and closes the flyout.
    /// </summary>
    private void OnApplyUsageDashboardClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { UsageDashboard.CanApply: true } session) return;

        session.ApplyUsageDashboard();
        UsageDashboardButton.Flyout?.Hide();
    }

    /// <summary>Opens a status-row menu by name (dev hook <c>--dev-menu</c>).</summary>
    public void OpenMenu(string name)
    {
        switch (name)
        {
            case "composer":
                // Asked for as a right-click asks, so the items' enabled states are set.
                Composer.RaiseEvent(new ContextRequestedEventArgs { RoutedEvent = ContextRequestedEvent, Source = Composer });
                if (Composer.ContextMenu is { IsOpen: false } composerMenu)
                {
                    composerMenu.Open(Composer);
                }

                break;
            case "model":
                ShowModelMenu();
                break;
            case "mode":
                ShowModelMenu();
                Dispatcher.UIThread.Post(() => FlyoutBase.ShowAttachedFlyout(ModeRow), DispatcherPriority.Loaded);
                break;
            case "default-agent":
                ShowModelMenu();
                Dispatcher.UIThread.Post(() => FlyoutBase.ShowAttachedFlyout(DefaultAgentRow), DispatcherPriority.Loaded);
                break;
            case "default-model":
                ShowModelMenu();
                Dispatcher.UIThread.Post(() => OnDefaultModelRowClick(DefaultModelRow, new RoutedEventArgs()), DispatcherPriority.Loaded);
                break;
            case "folder":
                FlyoutBase.ShowAttachedFlyout(FolderChip);
                break;
            case "additional-folders":
                AdditionalFoldersChip.Flyout?.ShowAt(AdditionalFoldersChip);
                break;
            case "plus":
                PlusButton.Flyout?.ShowAt(PlusButton);
                break;
            case "workflows":
                PlusButton.Flyout?.ShowAt(PlusButton);
                Dispatcher.UIThread.Post(() => FlyoutBase.ShowAttachedFlyout(WorkflowRow), DispatcherPriority.Loaded);
                break;
            case "prompts":
                PlusButton.Flyout?.ShowAt(PlusButton);
                Dispatcher.UIThread.Post(ShowPromptsMenu, DispatcherPriority.Loaded);
                break;
            case "usage":
                UsageChip.Flyout?.ShowAt(UsageChip);
                break;
            case "usage-dashboard":
                UsageDashboardButton.Flyout?.ShowAt(UsageDashboardButton);
                break;
            case "remote":
                RemoteChip.Flyout?.ShowAt(RemoteChip);
                break;
            case "branch":
                OnBranchChipClick(BranchChip, new RoutedEventArgs());
                break;
        }
    }

    private void HideMenus()
    {
        BackendChip.Flyout?.Hide();
        ModelChip.Flyout?.Hide();
        HideModelSubmenus();
        FlyoutBase.GetAttachedFlyout(WorkflowRow)?.Hide();
        FlyoutBase.GetAttachedFlyout(PromptsRow)?.Hide();
        PlusButton.Flyout?.Hide();
        UsageChip.Flyout?.Hide();
        RemoteChip.Flyout?.Hide();
        FlyoutBase.GetAttachedFlyout(FolderChip)?.Hide();
        AdditionalFoldersChip.Flyout?.Hide();
    }

    private void OnFolderChipClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm)
        {
            return;
        }

        if (vm.IsNew)
        {
            vm.FolderFilter = "";
            vm.RefreshFolders();
            FlyoutBase.ShowAttachedFlyout(FolderChip);
        }
        else if (vm.Folder is { } folder && Directory.Exists(folder))
        {
            // A running conversation keeps its folder; the chip reveals it instead.
            Infrastructure.PlatformShell.OpenFolder(folder);
        }
    }

    private void OnFolderOptionClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: MenuOption option })
        {
            Vm?.SetFolder(option.Id);
        }

        HideMenus();
    }

    /// <summary>
    /// Pick the project without pulling focus back to the Chat prompt.
    /// </summary>
    private void OnProjectClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: ProjectViewModel project })
        {
            Vm?.SetFolder(project.Path);
            if (Content is Controls.SessionLayout { ChatStyle: false }) FocusComposerSoon();
        }
    }

    private void OnWorktreeClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm)
        {
            vm.UseWorktree = !vm.UseWorktree;
        }
    }

    /// <summary>The git chip opens the branch menu on a new session; a running one keeps its branch (the tooltip says which).</summary>
    private async void OnBranchChipClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { IsNew: true } vm)
        {
            await vm.LoadBranchesAsync();
            FlyoutBase.ShowAttachedFlyout(BranchChip);
        }
    }

    private async void OnBranchOptionClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: MenuOption option } && Vm is { } vm && await vm.PickBranchAsync(option.Id))
        {
            FlyoutBase.GetAttachedFlyout(BranchChip)?.Hide();
            FocusComposerSoon();
        }
    }

    /// <summary>Pins or unpins a card; the cards glide to their new places (220 ms, cubic ease-out), new ones fade in.</summary>
    private void OnPinClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Control { DataContext: ProjectViewModel project } && Vm is { } vm)
        {
            RearrangeCards(() => vm.TogglePin(project));
        }
    }

    /// <summary>
    /// Takes a card off the page: it fades out (150 ms), then the rest glide into the gap and a card from further back
    /// fades in.
    /// </summary>
    private void OnRemoveProjectClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Control { DataContext: ProjectViewModel project } || Vm is not { } vm)
        {
            return;
        }

        var card = ProjectCards.GetRealizedContainers()
            .Concat(MoreProjectCards.GetRealizedContainers())
            .FirstOrDefault(c => c.DataContext == project);
        if (card is null || TopLevel.GetTopLevel(card) is not { } top)
        {
            RearrangeCards(() => vm.RemoveProject(project));
            return;
        }

        card.IsHitTestVisible = false;
        TimeSpan? start = null;
        void Step(TimeSpan time)
        {
            start ??= time;
            var t = Math.Clamp((time - start.Value).TotalMilliseconds / 150, 0, 1);
            card.Opacity = Math.Pow(1 - t, 3);
            if (t < 1)
            {
                top.RequestAnimationFrame(Step);
                return;
            }

            card.Opacity = 1;
            card.IsHitTestVisible = true;
            RearrangeCards(() => vm.RemoveProject(project));
        }

        top.RequestAnimationFrame(Step);
    }

    /// <summary>Changes the cards; those that stay glide to their new places (220 ms, cubic ease-out), new ones fade in.</summary>
    private void RearrangeCards(Action change)
    {
        var before = new Dictionary<object, Point>();
        foreach (var c in ProjectCards.GetRealizedContainers().Concat(MoreProjectCards.GetRealizedContainers()))
        {
            if (c.DataContext is { } item && c.TranslatePoint(default, ProjectCardsHost) is { } p)
            {
                before[item] = p;
            }
        }

        change();
        ProjectCardsHost.UpdateLayout();
        foreach (var c in ProjectCards.GetRealizedContainers().Concat(MoreProjectCards.GetRealizedContainers()))
        {
            if (c.DataContext is { } item && before.TryGetValue(item, out var from) && c.TranslatePoint(default, ProjectCardsHost) is { } to)
            {
                if (from != to)
                {
                    var card = c;
                    card.ZIndex = 1;
                    Controls.Glide.Play(card, from - to, done: () => card.ZIndex = 0);
                }
            }
            else
            {
                Controls.Entrance.Play(c);
            }
        }
    }

    /// <summary>
    /// The new-session page's "Pull requests &amp; issues": the page comes up in place of this one.
    /// </summary>
    private void OnWorkPageClick(object? sender, RoutedEventArgs e)
    {
        HideMenus();
        if (TopLevel.GetTopLevel(this)?.DataContext is MainViewModel main) main.OpenWorkPage();
    }

    private void OnNoFolderClick(object? sender, RoutedEventArgs e)
    {
        Vm?.SetFolder(null);
        HideMenus();
    }

    private async void OnOpenFolderClick(object? sender, RoutedEventArgs e)
    {
        HideMenus();
        if (Vm is not { } vm || TopLevel.GetTopLevel(this) is not { } top)
        {
            return;
        }

        var result = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Choose a folder for Claude",
            AllowMultiple = false,
        });

        if (result.Count > 0 && result[0].TryGetLocalPath() is { } path)
        {
            vm.SetFolder(path);
        }

        FocusComposerSoon();
    }

    /// <summary>
    /// A chat from another PC whose folder isn't here: this PC's copy of the project is picked, and its chats move there.
    /// </summary>
    private async void OnLocateFolderClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { Folder: { } missing } vm || TopLevel.GetTopLevel(this) is not { } top) return;

        var result = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = $"Where is {Path.GetFileName(missing.TrimEnd('\\', '/'))} on this PC?",
            AllowMultiple = false,
        });
        if (result.Count > 0 && result[0].TryGetLocalPath() is { } path) vm.LocateFolder(path);

        FocusComposerSoon();
    }

    private async void OnAddFoldersClick(object? sender, RoutedEventArgs e)
    {
        AdditionalFoldersChip.Flyout?.Hide();
        if (Vm is not { } vm || TopLevel.GetTopLevel(this) is not { } top) return;
        var folders = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Add folders to this chat",
            AllowMultiple = true,
        });
        vm.AddFolders(folders.Select(f => f.TryGetLocalPath()).OfType<string>());
        FocusComposerSoon();
    }

    private void OnRemoveAdditionalFolderClick(object? sender, RoutedEventArgs e)
    {
        AdditionalFoldersChip.Flyout?.Hide();
        if (sender is Control { DataContext: MenuOption folder }) Vm?.RemoveAdditionalFolder(folder);
    }

    /// <summary>
    /// The model menu's Mode row: the modes open in a menu of their own beside it.
    /// </summary>
    private void OnModeRowClick(object? sender, RoutedEventArgs e)
    {
        HideModelSubmenus();
        FlyoutBase.ShowAttachedFlyout(ModeRow);
    }

    /// <summary>
    /// The model menu's Default agent row: the agents open in a menu of their own beside it.
    /// </summary>
    private void OnDefaultAgentRowClick(object? sender, RoutedEventArgs e)
    {
        HideModelSubmenus();
        FlyoutBase.ShowAttachedFlyout(DefaultAgentRow);
    }

    /// <summary>
    /// The model menu's Default model row: this agent's models open in a menu of their own beside it.
    /// </summary>
    private void OnDefaultModelRowClick(object? sender, RoutedEventArgs e)
    {
        HideModelSubmenus();
        Vm?.RebuildDefaultModelOptions();
        FlyoutBase.ShowAttachedFlyout(DefaultModelRow);
    }

    /// <summary>
    /// Sets the default model for new sessions from the model menu's Default model submenu.
    /// </summary>
    private void OnDefaultModelOptionClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: MenuOption option })
        {
            Vm?.SelectDefaultModelCommand.Execute(option.Id);
        }

        HideMenus();
    }

    /// <summary>
    /// Closes the menus opened beside the model menu.
    /// </summary>
    private void HideModelSubmenus()
    {
        FlyoutBase.GetAttachedFlyout(ModeRow)?.Hide();
        FlyoutBase.GetAttachedFlyout(DefaultModelRow)?.Hide();
        FlyoutBase.GetAttachedFlyout(DefaultAgentRow)?.Hide();
    }

    /// <summary>
    /// Sets the default agent for new sessions from the model menu's Default agent submenu.
    /// </summary>
    private void OnDefaultBackendOptionClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: MenuOption option })
        {
            Vm?.SelectDefaultBackendCommand.Execute(option.Id);
        }

        HideMenus();
    }

    private void OnWorkflowRowClick(object? sender, RoutedEventArgs e) => FlyoutBase.ShowAttachedFlyout(WorkflowRow);

    private void OnSavedWorkflowClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: Nomad.Core.Agents.SavedWorkflow workflow })
        {
            Vm?.RunSavedWorkflowCommand.Execute(workflow);
        }

        HideMenus();
    }

    private void OnModeOptionClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: MenuOption option })
        {
            Vm?.SelectModeCommand.Execute(option.Id);
        }

        HideMenus();
    }

    private void OnBackendOptionClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: MenuOption option })
        {
            Vm?.SelectBackendCommand.Execute(option.Id);
        }

        HideMenus();
    }

    private void OnModelOptionClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: MenuOption option })
        {
            Vm?.SelectModelCommand.Execute(option.Id);
        }

        HideMenus();
    }

    /// <summary>The star on a model's row: (un)favorites it, and the menu stays open.</summary>
    private void OnFavoriteClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: MenuOption option })
        {
            Vm?.ToggleFavoriteCommand.Execute(option.Id);
        }

        e.Handled = true;
    }

    /// <summary>
    /// Anchor the picker to the status row in both layouts.
    /// </summary>
    private void ShowModelMenu() => ModelChip.Flyout?.ShowAt(ModelChip);

    /// <summary>A status-row model chip: picks that model, or opens the full picker when it is already the one.</summary>
    private void OnModelChipClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: MenuOption option })
        {
            if (option.IsSelected)
            {
                ShowModelMenu();
            }
            else
            {
                Vm?.SelectModelCommand.Execute(option.Id);
            }
        }
    }

    /// <summary>A model chip's tooltip names F1…F4 too while they pick the model (a new session, with the setting on).</summary>
    private void OnModelChipTipOpening(object? sender, CancelRoutedEventArgs e)
    {
        if (sender is Control { DataContext: MenuOption option } chip)
        {
            // A model outside the first four has no key. Show its name and provider.
            if (option.ShortcutText.Length == 0)
            {
                ToolTip.SetTip(chip, option.HasDescription ? $"{option.Label} · {option.Description}" : option.Label);
                return;
            }

            ToolTip.SetTip(chip, Vm?.ModelFunctionKeys == true
                ? $"Ctrl+Shift+{option.ShortcutText} or F{option.ShortcutText}"
                : $"Ctrl+Shift+{option.ShortcutText}");
        }
    }

    /// <summary>
    /// Release the Chat composer on an outside press, including clicks on non-focusable controls in the sidebar.
    /// Leave the event unhandled so the destination can take focus or start a selection.
    /// </summary>
    private void OnWindowPressed(object? sender, PointerPressedEventArgs e)
    {
        if (Content is not Controls.SessionLayout { ChatStyle: true } layout) return;
        if (!ComposerBar.IsKeyboardFocusWithin && !CommandPopup.IsOpen) return;
        if (e.GetCurrentPoint(this).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed) return;
        if (e.Source is not Visual source || source == ComposerBar || ComposerBar.IsVisualAncestorOf(source)) return;
        if (source == CommandMenu || CommandMenu.IsVisualAncestorOf(source)) return;

        if (CommandPopup.IsOpen) Vm?.DismissCommandMenu();
        if (ComposerBar.IsKeyboardFocusWithin) layout.Focus(NavigationMethod.Pointer);
    }

    /// <summary>
    /// Classic focuses the composer after a click on unused space.
    /// </summary>
    private void OnPageClicked(object? sender, PointerReleasedEventArgs e)
    {
        if (Content is Controls.SessionLayout { ChatStyle: true }) return;

        if (e.InitialPressMouseButton != MouseButton.Left || Composer.IsFocused || Controls.SelectionAssist.IsSelecting)
        {
            return;
        }

        for (var visual = e.Source as Visual; visual is not null && !ReferenceEquals(visual, this); visual = visual.GetVisualParent())
        {
            switch (visual)
            {
                case Button or TextBox or ToggleButton or ComboBox or Slider or Controls.FillSlider or ScrollBar:
                    return;
                case SelectableTextBlock { SelectedText.Length: > 0 }:
                    return;
            }
        }

        Composer.Focus();
    }

    /// <summary>A click on the composer bar around the text (not on its buttons) puts the caret in it.</summary>
    private void OnComposerBarPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.Handled)
        {
            Composer.Focus();
            Composer.CaretIndex = Composer.Text?.Length ?? 0;
        }
    }

    // ------------------------------------------------------------------ composer: commands, images, queue

    private void ScrollSelectedCommandIntoView() =>
        Dispatcher.UIThread.Post(() =>
        {
            var selected = CommandScroller.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Classes.Contains("selected"));
            selected?.BringIntoView();
        }, DispatcherPriority.Loaded);

    private void OnCommandOptionClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: CommandOption option } && Vm is { } vm)
        {
            vm.AcceptCommand(option);
            Composer.Focus();
            Composer.CaretIndex = Composer.Text?.Length ?? 0;
        }
    }

    private void OnRemoveAttachmentClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: Infrastructure.Attachment image })
        {
            Vm?.RemoveAttachmentCommand.Execute(image);
        }
    }

    // ------------------------------------------------------------------ image preview

    private List<Infrastructure.SavableImage> _previews = [];
    private int _previewIndex;

    /// <summary>
    /// Incremented on each preview open or close so a delayed cleanup after fade-out cannot clear a newly opened preview.
    /// </summary>
    private int _previewGeneration;

    private bool IsPreviewOpen => ImagePreview.Classes.Contains("open");

    private void OnAttachmentImageTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Control { DataContext: Infrastructure.Attachment { Preview: { } shown } } && Vm is { } vm)
        {
            var images = vm.Attachments.Where(a => a.Preview is not null).Select(a => new Infrastructure.SavableImage(a.Preview!, a.Name)).ToList();
            OpenPreview(images, images.FindIndex(i => ReferenceEquals(i.Image, shown)));
            e.Handled = true;
        }
    }

    private void OnSentImageTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Control { DataContext: Avalonia.Media.Imaging.Bitmap shown } control
            && control.FindAncestorOfType<ItemsControl>()?.ItemsSource is IEnumerable<Avalonia.Media.Imaging.Bitmap> all)
        {
            var images = all.Select((b, i) => new Infrastructure.SavableImage(b, $"Image {i + 1}")).ToList();
            OpenPreview(images, images.FindIndex(i => ReferenceEquals(i.Image, shown)));
            e.Handled = true;
        }
    }

    // A file Claude sent: Markdown and plain-text files open natively inside Nomad when enabled; otherwise in their default app.
    private void OnSentFileTapped(object? sender, TappedEventArgs e)
    {
        if (Vm?.OpenChatFilesInNomad != false
            && (sender as Control)?.DataContext is Infrastructure.Attachment { Path: { } path }
            && FilePreview.KindOf(path) is FilePreviewKind.Markdown or FilePreviewKind.Text)
        {
            OpenDocPreview(path, FilePreview.KindOf(path));
            e.Handled = true;
            return;
        }

        OpenSentFile(sender, reveal: false);
        e.Handled = true;
    }

    private void OnSentFileOpenClick(object? sender, RoutedEventArgs e) => OpenSentFile(sender, reveal: false);

    private void OnSentFileRevealClick(object? sender, RoutedEventArgs e) => OpenSentFile(sender, reveal: true);

    private static void OpenSentFile(object? sender, bool reveal)
    {
        if ((sender as Control)?.DataContext is not Infrastructure.Attachment { Path: { } path })
        {
            return;
        }

        OpenFilePath(path, reveal);
    }

    private static void OpenFilePath(string path, bool reveal)
    {
        if (reveal)
        {
            Infrastructure.PlatformShell.RevealInFileManager(path);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // Gone, or nothing is registered to open it.
        }
    }

    // ------------------------------------------------------------------ document preview

    private string? _docPreviewPath;
    private string? _docPreviewText;
    private int _docPreviewGeneration;

    private bool IsDocPreviewOpen => DocumentPreview.Classes.Contains("open");

    private async void OpenDocPreview(string path, FilePreviewKind kind)
    {
        var generation = ++_docPreviewGeneration;
        _docPreviewPath = path;
        _docPreviewText = null;
        DocPreviewName.Text = Path.GetFileName(path);
        DocPreviewMeta.Text = kind == FilePreviewKind.Markdown ? "Markdown" : Path.GetExtension(path).TrimStart('.').ToUpperInvariant() is { Length: > 0 } ext ? ext : "Text";
        DocPreviewCopyText.Text = "Copy";
        DocPreviewCopyButton.IsVisible = false;
        DocPreviewMarkdown.Markdown = "";
        DocPreviewMarkdown.IsVisible = false;
        DocPreviewText.Text = "";
        DocPreviewText.IsVisible = false;
        DocPreviewErrorPanel.IsVisible = false;

        DocPreviewScroller.Offset = Vector.Zero;
        DocumentPreview.Classes.Add("open");
        DocumentPreview.Focusable = true;
        DocumentPreview.Focus();

        var (ok, text, error) = await Task.Run(() =>
        {
            var success = FilePreview.TryReadTextFile(path, out var content, out var err);
            return (success, content, err);
        });

        if (generation != _docPreviewGeneration || !IsDocPreviewOpen)
        {
            return;
        }

        if (ok)
        {
            _docPreviewText = text;
            DocPreviewCopyButton.IsVisible = true;
            if (kind == FilePreviewKind.Markdown)
            {
                DocPreviewMarkdown.Markdown = text;
                DocPreviewMarkdown.IsVisible = true;
            }
            else
            {
                DocPreviewText.Text = text;
                DocPreviewText.IsVisible = true;
            }
        }
        else
        {
            DocPreviewError.Text = error ?? "Couldn't preview this file.";
            DocPreviewErrorPanel.IsVisible = true;
        }
    }

    private void CloseDocPreview(bool focusComposer = true)
    {
        _docPreviewGeneration++;
        if (!IsDocPreviewOpen)
        {
            return;
        }

        DocumentPreview.Classes.Remove("open");
        DocumentPreview.Focusable = false;
        _docPreviewPath = null;
        _docPreviewText = null;
        DocPreviewMarkdown.Markdown = "";
        DocPreviewText.Text = "";
        if (focusComposer)
        {
            FocusComposerSoon();
        }
    }

    private void OnCloseDocPreviewClick(object? sender, RoutedEventArgs e) => CloseDocPreview();

    private async void OnCopyDocPreviewClick(object? sender, RoutedEventArgs e)
    {
        if (_docPreviewText is { } text && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(text);
            DocPreviewCopyText.Text = "Copied";
            DispatcherTimer.RunOnce(() => DocPreviewCopyText.Text = "Copy", TimeSpan.FromSeconds(1.5));
        }
    }

    private void OnOpenDocPreviewExternallyClick(object? sender, RoutedEventArgs e)
    {
        if (_docPreviewPath is { } path)
        {
            OpenFilePath(path, reveal: false);
        }
    }

    private void OnRevealDocPreviewClick(object? sender, RoutedEventArgs e)
    {
        if (_docPreviewPath is { } path)
        {
            OpenFilePath(path, reveal: true);
        }
    }

    // An artifact Claude published: a click opens its claude.ai page in the browser.
    /// <summary>A workflow's agent joins its phase: its row fades and slides in (once, not each time it scrolls into view).</summary>
    private void OnWorkflowAgentLoaded(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: WorkflowAgentItem { IsFresh: true } agent } row)
        {
            agent.IsFresh = false;
            Controls.Entrance.Play(row);
        }
    }

    private void OnArtifactTapped(object? sender, TappedEventArgs e)
    {
        if ((sender as Control)?.DataContext is ArtifactItem artifact)
        {
            Markdown.LinkSupport.Open(artifact.Url);
            e.Handled = true;
        }
    }

    private void OnArtifactOpenClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is ArtifactItem artifact)
        {
            Markdown.LinkSupport.Open(artifact.Url);
        }
    }

    private async void OnArtifactCopyLinkClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is ArtifactItem artifact && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(artifact.Url);
        }
    }

    private void OnArtifactOpenFileClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is ArtifactItem { Path: { } path })
        {
            try
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                // Gone, or nothing is registered to open it.
            }
        }
    }

    private void OpenPreview(List<Infrastructure.SavableImage> images, int index)
    {
        if (images.Count == 0)
        {
            return;
        }

        _previewGeneration++;
        _previews = images;
        ShowPreview(Math.Max(0, index));
        ImagePreview.Classes.Add("open");
        ImagePreview.Focusable = true;
        ImagePreview.Focus();
    }

    private void ShowPreview(int index)
    {
        _previewIndex = (index + _previews.Count) % _previews.Count;
        var (image, name, _, _) = _previews[_previewIndex];
        PreviewImage.Source = image;

        // At most the session's size, less the margins and the caption.
        PreviewImage.MaxWidth = Math.Max(100, Bounds.Width - 96);
        PreviewImage.MaxHeight = Math.Max(100, Bounds.Height - 130);
        PreviewName.Text = name;
        var size = image.PixelSize;
        PreviewMeta.Text = $"{size.Width} × {size.Height}" + (_previews.Count > 1 ? $" · {_previewIndex + 1} of {_previews.Count}" : "");
    }

    /// <summary>A thumbnail's right-click menu (a sent image, or one attached to the composer).</summary>
    private void OnCopyImageClick(object? sender, RoutedEventArgs e)
    {
        var image = (sender as Control)?.DataContext switch
        {
            Avalonia.Media.Imaging.Bitmap bitmap => bitmap,
            Infrastructure.Attachment { Preview: { } preview } => preview,
            _ => null,
        };
        if (image is not null)
        {
            CopyImage(image);
        }
    }

    /// <summary>A thumbnail's "Save image as…" (a sent image, or one attached to the composer).</summary>
    private async void OnSaveImageClick(object? sender, RoutedEventArgs e)
    {
        var image = (sender as Control)?.DataContext switch
        {
            Avalonia.Media.Imaging.Bitmap bitmap => new Infrastructure.SavableImage(bitmap, "image"),
            Infrastructure.Attachment { Preview: { } preview } attachment => new Infrastructure.SavableImage(preview, attachment.Name),
            _ => null,
        };
        if (image is not null)
        {
            await Infrastructure.ImageSaving.SaveAsync(TopLevel.GetTopLevel(this), image);
        }
    }

    private async void OnSavePreviewClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        await SavePreviewAsync();
    }

    private async Task SavePreviewAsync()
    {
        if (_previews.Count > 0)
        {
            await Infrastructure.ImageSaving.SaveAsync(TopLevel.GetTopLevel(this), _previews[_previewIndex]);
            ImagePreview.Focus();
        }
    }

    private void OnCopyPreviewClick(object? sender, RoutedEventArgs e)
    {
        CopyPreview();
        e.Handled = true;
    }

    private void CopyPreview()
    {
        if (_previews.Count > 0 && CopyImage(_previews[_previewIndex].Image))
        {
            // "Copied" for a moment, then back.
            PreviewCopyText.Text = "Copied";
            DispatcherTimer.RunOnce(() => PreviewCopyText.Text = "Copy image", TimeSpan.FromSeconds(1.5));
        }
    }

    private bool CopyImage(Avalonia.Media.Imaging.Bitmap image) =>
        Infrastructure.PromptImages.CopyImage(image, TopLevel.GetTopLevel(this));

    /// <summary>
    /// Closes the image preview and releases its bitmap reference once the fade-out finishes (or immediately on session switch).
    /// </summary>
    private void ClosePreview(bool focusComposer = true)
    {
        if (!IsPreviewOpen)
        {
            if (!focusComposer)
            {
                _previewGeneration++;
                ClearPreview();
            }

            return;
        }

        var generation = ++_previewGeneration;
        ImagePreview.Classes.Remove("open");
        ImagePreview.Focusable = false;
        if (!focusComposer)
        {
            ClearPreview();
            return;
        }

        // Wait for the 200 ms fade-out before dropping the source so the image fades out rather than snapping blank.
        DispatcherTimer.RunOnce(() =>
        {
            if (generation == _previewGeneration && !IsPreviewOpen) ClearPreview();
        }, TimeSpan.FromMilliseconds(220));
        FocusComposerSoon();
    }

    /// <summary>
    /// Drops the preview overlay's bitmap references so closed previews neither pin images nor measure stale bitmaps.
    /// </summary>
    private void ClearPreview()
    {
        PreviewImage.Source = null;
        _previews = [];
    }

    private void OnImagePreviewPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;

        // A right-click offers copy and save; only a left (or middle) click closes the preview.
        if (e.GetCurrentPoint(ImagePreview).Properties.IsRightButtonPressed)
        {
            var copy = new MenuItem { Header = "Copy image" };
            copy.Click += (_, _) => CopyPreview();
            var save = new MenuItem { Header = "Save image as…" };
            save.Click += async (_, _) => await SavePreviewAsync();
            new ContextMenu { Items = { copy, save }, Placement = PlacementMode.Pointer }.Open(ImagePreview);
            return;
        }

        ClosePreview();
    }

    /// <summary>While the preview is open, Esc (or Space, Enter) closes it and ← → step through the images.</summary>
    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (!IsPreviewOpen)
        {
            if (e.Key == Key.Escape && IsDocPreviewOpen)
            {
                CloseDocPreview();
                e.Handled = true;
                return;
            }

            // A subagent's conversation is open: Esc goes back to the session.
            if (e.Key == Key.Escape && Vm is { HasOpenSubagent: true } session)
            {
                session.OpenSubagent = null;
                e.Handled = true;
            }

            return;
        }

        switch (e.Key)
        {
            case Key.Escape or Key.Space or Key.Enter:
                ClosePreview();
                break;
            case Key.Left:
                ShowPreview(_previewIndex - 1);
                break;
            case Key.Right:
                ShowPreview(_previewIndex + 1);
                break;
            case Key.C when e.KeyModifiers == KeyModifiers.Control:
                CopyPreview();
                break;
            case Key.S when e.KeyModifiers == KeyModifiers.Control:
                _ = SavePreviewAsync();
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    private void OnSubagentLineTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Control { DataContext: SubagentViewModel agent } && Vm is { } vm)
        {
            vm.OpenSubagent = agent;
        }
    }

    private void OnCloseSubagentClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm)
        {
            vm.OpenSubagent = null;
        }

        FocusComposerSoon();
    }

    private void OnRemoveQueuedClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: QueuedPrompt prompt })
        {
            Vm?.RemoveQueuedCommand.Execute(prompt);
        }
    }

    private void OnEditQueuedClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: QueuedPrompt prompt })
        {
            BeginQueuedEdit(prompt);
        }
    }

    private void OnQueuedDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Control { DataContext: QueuedPrompt prompt })
        {
            BeginQueuedEdit(prompt);
            e.Handled = true;
        }
    }

    private void OnSaveQueuedClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: QueuedPrompt prompt })
        {
            Vm?.EndQueuedEdit(prompt, save: true);
            FocusComposerSoon();
        }
    }

    /// <summary>Opens a queued prompt's text box, focused with the caret at the end.</summary>
    private void BeginQueuedEdit(QueuedPrompt prompt)
    {
        Vm?.EditQueued(prompt);
        Dispatcher.UIThread.Post(() =>
        {
            var box = QueueList.GetVisualDescendants().OfType<TextBox>()
                .FirstOrDefault(t => t.Classes.Contains("queuededit") && ReferenceEquals(t.DataContext, prompt));
            if (box is not null)
            {
                box.Focus();
                box.CaretIndex = box.Text?.Length ?? 0;
            }
        }, DispatcherPriority.Loaded);
    }

    /// <summary>
    /// Ctrl pressed while Claude works: "Send instantly" slides out of the send button. Any
    /// other key (a shortcut, Enter sending) takes it away again.
    /// </summary>
    private void OnComposerCtrlDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.LeftCtrl or Key.RightCtrl))
        {
            ShowSendInstantly(false);
            return;
        }

        ShowSendInstantly(Vm is { IsTurnRunning: true, ShowSendButton: true });
    }

    private void ShowSendInstantly(bool show)
    {
        var width = 0.0;
        if (show && SendInstantlyLabel.Child is TextBlock text)
        {
            text.Text = Vm is { CtrlEnterQueues: true } ? "Queue" : "Send instantly";
            text.Measure(Size.Infinity);
            width = text.DesiredSize.Width;
        }

        SendInstantlyLabel.Width = width;
        SendInstantlyLabel.Opacity = show ? 1 : 0;
    }

    /// <summary>In a queued prompt's text box: Enter saves, Shift+Enter is a new line, Esc drops the edit.</summary>
    private void OnQueuedEditKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Source is not TextBox { DataContext: QueuedPrompt prompt } || Vm is not { } vm)
        {
            return;
        }

        if (e.Key == Key.Enter && (e.KeyModifiers & KeyModifiers.Shift) == 0)
        {
            vm.EndQueuedEdit(prompt, save: true);
        }
        else if (e.Key == Key.Escape)
        {
            vm.EndQueuedEdit(prompt, save: false);
        }
        else
        {
            return;
        }

        e.Handled = true;
        FocusComposerSoon();
    }

    /// <summary>Clicking elsewhere keeps what was typed.</summary>
    private void OnQueuedEditLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is TextBox { DataContext: QueuedPrompt { IsEditing: true } prompt })
        {
            Vm?.EndQueuedEdit(prompt, save: true);
        }
    }

    private async void OnAttachFilesClick(object? sender, RoutedEventArgs e)
    {
        HideMenus();
        if (Vm is not { } vm || TopLevel.GetTopLevel(this) is not { } top)
        {
            return;
        }

        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Attach files",
            AllowMultiple = true,
            FileTypeFilter =
            [
                new FilePickerFileType("All files") { Patterns = ["*"] },
                new FilePickerFileType("Images") { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.gif", "*.webp", "*.bmp"] },
            ],
        });

        vm.AddAttachments(files.Select(f => f.TryGetLocalPath()).OfType<string>().Select(Infrastructure.PromptImages.FromPath));
        FocusComposerSoon();
    }

    private static IEnumerable<string> DroppedFiles(DragEventArgs e) =>
        e.DataTransfer.TryGetFiles()?.Select(f => f.TryGetLocalPath()).OfType<string>() ?? [];

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        var any = Vm is { IsPhoneSession: false } && DroppedFiles(e).Any();
        e.DragEffects = any ? DragDropEffects.Copy : DragDropEffects.None;
        ShowDropHint(any);
    }

    private void ShowDropHint(bool on)
    {
        ComposerBar.Classes.Set("dragover", on);
        DropOverlay.Classes.Set("on", on);
    }

    // Images are attached as images, anything else (files, folders) as chips that send their paths.
    private void OnDrop(object? sender, DragEventArgs e)
    {
        ShowDropHint(false);
        if (Vm is not { IsPhoneSession: false } vm)
        {
            return;
        }

        vm.AddAttachments(DroppedFiles(e).Select(Infrastructure.PromptImages.FromPath).ToList());
        Composer.Focus();
        Composer.CaretIndex = Composer.Text?.Length ?? 0;
        e.Handled = true;
    }

    // ------------------------------------------------------------------ prompt actions

    private async void OnCopyMessageClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: UserMessageItem message } && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(message.DisplayText);
        }
    }

    private async void OnCopyResponseClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: AssistantTextItem response } && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(response.Text);
        }
    }

    private void OnRewindClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: UserMessageItem message } && Vm is { } vm)
        {
            _ = vm.RewindAsync(message);
            Composer.Focus();
        }
    }

    private void OnForkClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: TranscriptItem and (UserMessageItem or AssistantTextItem) and var item } && Vm is { } vm
            && TopLevel.GetTopLevel(this)?.DataContext is MainViewModel main)
        {
            main.Fork(vm, item);
        }
    }

    private async void OnCopyRemoteLinkClick(object? sender, RoutedEventArgs e)
    {
        HideMenus();
        if (Vm?.RemoteControlUrl is { } url && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(url);
        }
    }

    private void OnOpenRemoteLinkClick(object? sender, RoutedEventArgs e)
    {
        HideMenus();
        if (Vm?.RemoteControlUrl is not { } url)
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception)
        {
            // No browser registered: nothing to open.
        }
    }

    private void OnUsagePageClick(object? sender, RoutedEventArgs e)
    {
        HideMenus();
        try
        {
            Process.Start(new ProcessStartInfo(Vm?.Usage.PageUrl ?? UsageViewModel.UsagePageUrl) { UseShellExecute = true });
        }
        catch (Exception)
        {
            // No browser registered: nothing to open.
        }
    }

    private void OnSettingsClick(object? sender, RoutedEventArgs e)
    {
        HideMenus();
        if (TopLevel.GetTopLevel(this)?.DataContext is MainViewModel main)
        {
            main.OpenSettingsCommand.Execute(null);
        }
    }
}
