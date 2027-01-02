using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using Nomad.App.Controls;

namespace Nomad.App.Markdown;

/// <summary>
/// Renders markdown text as a stack of block controls. While streaming, the text is re-parsed on
/// every update (coalesced to ~25 fps) but only blocks whose source changed are rebuilt — in
/// practice the last one — so earlier blocks keep their controls, selection and layout.
/// </summary>
public sealed class MarkdownView : StackPanel
{
    public static readonly StyledProperty<string?> MarkdownProperty =
        AvaloniaProperty.Register<MarkdownView, string?>(nameof(Markdown));

    public static readonly StyledProperty<bool> IsStreamingProperty =
        AvaloniaProperty.Register<MarkdownView, bool>(nameof(IsStreaming));

    private readonly List<string> _sources = [];
    private DispatcherTimer? _timer;
    private bool _dirty;
    private MarkdownStyle? _renderedStyle;

    /// <summary>
    /// Interpret visual fences in assistant replies only. File previews and user messages keep the literal code.
    /// </summary>
    public bool AllowVisuals { get; set; }

    public MarkdownView()
    {
        Spacing = MarkdownStyle.Current.ParagraphSpacing;
    }

    public string? Markdown
    {
        get => GetValue(MarkdownProperty);
        set => SetValue(MarkdownProperty, value);
    }

    public bool IsStreaming
    {
        get => GetValue(IsStreamingProperty);
        set => SetValue(IsStreamingProperty, value);
    }

    /// <summary>Re-renders every view after a text size / font change.</summary>
    public static event Action? StyleChanged;

    public static void NotifyStyleChanged() => StyleChanged?.Invoke();

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        StyleChanged += OnStyleChanged;
        if (!ReferenceEquals(_renderedStyle, MarkdownStyle.Current))
        {
            OnStyleChanged();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        StyleChanged -= OnStyleChanged;
        _timer?.Stop();
        FinishFades();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == MarkdownProperty)
        {
            Schedule();
        }
        else if (change.Property == IsStreamingProperty && !IsStreaming)
        {
            // The final flush may include text still waiting on the coalescing timer.
            Render(animate: true);
        }
    }

    private void OnStyleChanged()
    {
        Spacing = MarkdownStyle.Current.ParagraphSpacing;
        FinishFades();
        Children.Clear();
        _sources.Clear();
        Render();
    }

    private void Schedule()
    {
        if (!IsStreaming)
        {
            Render();
            return;
        }

        _dirty = true;
        if (_timer is null)
        {
            // Background priority keeps user input and window messages responsive even when a large block re-renders.
            _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(40), DispatcherPriority.Background, (_, _) =>
            {
                _timer!.Stop();
                if (_dirty)
                {
                    Render();
                }
            });
        }

        if (!_timer.IsEnabled)
        {
            _timer.Start();
        }
    }

    private void Render(bool animate = false)
    {
        _dirty = false;
        _renderedStyle = MarkdownStyle.Current;
        var text = Markdown ?? "";
        var document = Markdig.Markdown.Parse(text, MarkdownRenderer.Pipeline);
        var segments = MarkdownDetails.Group(document);
        var count = segments.Count;
        var index = 0;
        foreach (var segment in segments)
        {
            // Defer syntax highlighting on the actively streaming last block so a growing code block does not rebuild
            // thousands of tokenized runs 25 times a second; it highlights once closed or when streaming ends.
            var highlight = !IsStreaming || index < count - 1;
            UpdateSegment(segment, text, index, highlight, IsStreaming || animate);

            index++;
        }

        while (Children.Count > index)
        {
            Children.RemoveAt(Children.Count - 1);
        }

        while (_sources.Count > index)
        {
            _sources.RemoveAt(_sources.Count - 1);
        }
    }

    /// <summary>
    /// Reuse unchanged segments, including collapsible <c>&lt;details&gt;</c> sections and pending visuals.
    /// </summary>
    private void UpdateSegment(MarkdownSegment segment, string text, int index, bool highlight, bool animate)
    {
        if (segment is DetailsSegment details)
        {
            var detailsSource = DetailsSource(details, text, index, highlight);
            if (index < _sources.Count && _sources[index] == detailsSource && index < Children.Count) return;

            var control = MarkdownDetails.Render(details, AllowVisuals, highlight);
            if (animate) AnimateText(index, control);
            else _fades.RemoveAll(f => f.Block == index);

            ReplaceOrAdd(index, control, detailsSource);
            return;
        }

        UpdateBlock(((BlockSegment)segment).Block, text, index, highlight, animate);
    }

    /// <summary>
    /// Reuse unchanged blocks, including the placeholder while a visual is streaming.
    /// </summary>
    private void UpdateBlock(Markdig.Syntax.Block block, string text, int index, bool highlight, bool animate)
    {
        var fence = AllowVisuals ? block as Markdig.Syntax.FencedCodeBlock : null;
        var visual = fence?.Info == "nomad";
        var pending = visual && !highlight && fence!.ClosingFencedCharCount == 0;
        var source = pending ? "\0visual" : BlockSource(block, text, index, highlight || visual);
        if (index < _sources.Count && _sources[index] == source && index < Children.Count) return;

        var control = BuildBlock(block, index, highlight, visual, pending);
        if (animate) AnimateText(index, control);
        else _fades.RemoveAll(f => f.Block == index);

        ReplaceOrAdd(index, control, source);

        if (!animate) return;

        if (control is ReplyVisualView)
        {
            control.IsVisible = false;
            Fold.SetIsOpen(control, true);
        }
        else if (pending)
        {
            Glide.Play(control, default, 180, fade: true);
        }
    }

    /// <summary>
    /// Replace an existing rendered child or append a new one alongside its source cache key.
    /// </summary>
    private void ReplaceOrAdd(int index, Control control, string source)
    {
        if (index < Children.Count)
        {
            Children[index] = control;
            _sources[index] = source;
        }
        else
        {
            Children.Add(control);
            _sources.Add(source);
        }
    }

    /// <summary>
    /// Build the cache key for a grouped <c>&lt;details&gt;</c> section so open/closed toggles survive later streaming.
    /// </summary>
    private static string DetailsSource(DetailsSegment details, string text, int index, bool highlight)
    {
        var length = details.End - details.Start + 1;
        var slice = details.Start >= 0 && details.End < text.Length && length > 0
            ? text.Substring(details.Start, length)
            : $"details:{details.Summary}:{index}";

        return highlight ? "\0details:" + slice : "\0details:" + slice + "\0plain";
    }

    /// <summary>
    /// Include the deferred highlighting state in the cache key.
    /// </summary>
    private static string BlockSource(Markdig.Syntax.Block block, string text, int index, bool highlight)
    {
        var span = block.Span;
        var source = span.Start >= 0 && span.End < text.Length && span.Length > 0
            ? text.Substring(span.Start, span.Length)
            : block.GetType().Name + index;

        return highlight ? source : source + "\0plain";
    }

    /// <summary>
    /// An unusual block that cannot be split into fading runs still renders in full.
    /// </summary>
    private void AnimateText(int index, Control control)
    {
        if (control is ReplyVisualView) return;

        try
        {
            FadeIn(index, index < Children.Count ? Children[index] : null, control);
        }
        catch (Exception)
        {
            // Cosmetic only: an odd block simply appears without the fade.
        }
    }

    /// <summary>
    /// Keep a stable placeholder until a visual closes. Unrecognized or unfinished data falls back to ordinary code at turn end.
    /// </summary>
    private static Control BuildBlock(Markdig.Syntax.Block block, int index, bool highlight, bool visual, bool pending)
    {
        if (pending) return new TextBlock { Text = "Drawing visual…", Opacity = 0.7, FontSize = MarkdownStyle.Current.BodySize };

        if (visual && block is Markdig.Syntax.FencedCodeBlock { ClosingFencedCharCount: > 0 } fence
            && ReplyVisual.Parse(fence.Lines.ToString()) is { } data)
            return new ReplyVisualView(data);

        return MarkdownRenderer.RenderBlock(block, isFirst: index == 0, highlight: highlight);
    }

    // ------------------------------------------------------------------ streaming fade-in

    private const int FadeMs = 160;
    private const int MaxLeadMs = 90;

    /// <summary>A stretch of new text in one block (visible-character offsets) and when it arrived.</summary>
    private sealed class Fade(int block, int start, int end, long first, long last)
    {
        public int Block { get; } = block;
        public int Start { get; } = start;
        public int End { get; } = end;
        public long Last { get; } = last;
        public Dictionary<(Color Color, long At), SolidColorBrush> Brushes { get; } = [];
        public HashSet<TextBlock> Targets { get; } = [];

        // Bound the number of brush changes even for a large paste or a slow connection.
        private readonly int _bands = Math.Min(end - start, 1 + (int)(last - first) / 10);

        public long RevealAt(int position)
        {
            var band = (long)(position - Start) * _bands / (End - Start);
            return first + band * (Last - first) / Math.Max(1, _bands - 1);
        }

        public static double Alpha(long now, long at)
        {
            var remaining = 1 - Math.Clamp((now - at) / (double)FadeMs, 0, 1);
            return 1 - remaining * remaining * remaining;
        }
    }

    /// <summary>
    /// How often the fallback steps the fades when render frames don't come.
    /// </summary>
    private static readonly TimeSpan FadeFallbackTime = TimeSpan.FromMilliseconds(250);

    private readonly List<Fade> _fades = [];
    private FrameLoop? _fadeFrames;

    /// <summary>
    /// Steps the fades a few times a second beside the frames. New text starts transparent, so a frame callback that never
    /// arrives (seen on Linux until the window is switched away and back) would otherwise leave it invisible.
    /// </summary>
    private DispatcherTimer? _fadeFallback;

    /// <summary>
    /// The rebuilt block replaces <paramref name="old"/>: the text past the old one's length is new
    /// and fades in. Fades still running from earlier rebuilds of the block are carried over, since
    /// each rebuild makes fresh runs.
    /// </summary>
    private void FadeIn(int block, Control? old, Control rebuilt)
    {
        var before = old is null ? 0 : Runs(old).Sum(r => r.Run.Text?.Length ?? 0);
        var after = Runs(rebuilt).Sum(r => r.Run.Text?.Length ?? 0);

        // Finalize any expired fades before dropping them so earlier blocks' brushes are never abandoned transparent.
        StepFades();

        if (after > before)
        {
            // Schedule only the ink. Layout and selection get the full text immediately. A burst
            // follows the previous reveal, compressing its spacing instead of building up a queue.
            var now = Environment.TickCount64;
            var first = Math.Max(now, _fades.LastOrDefault()?.Last ?? now);
            var last = Math.Min(now + MaxLeadMs, first + (after - before - 1L) * 12);
            _fades.Add(new Fade(block, before, after, first, last));
        }

        foreach (var fade in _fades.Where(f => f.Block == block))
        {
            fade.Targets.Clear();
            Apply(rebuilt, fade);
        }

        if (_fades.Count > 0)
        {
            (_fadeFrames ??= new FrameLoop(this, _ => StepFades())).Update(true);
            (_fadeFallback ??= new DispatcherTimer(FadeFallbackTime, DispatcherPriority.Background, (_, _) => StepFades())).Start();
        }
    }

    private void StepFades()
    {
        var now = Environment.TickCount64;
        for (var i = _fades.Count - 1; i >= 0; i--)
        {
            var fade = _fades[i];
            foreach (var (key, brush) in fade.Brushes)
            {
                brush.Opacity = Fade.Alpha(now, key.At);
            }

            // Changing a run's brush does not notify its host to repaint.
            foreach (var target in fade.Targets)
            {
                target.InvalidateVisual();
            }

            if (now >= fade.Last + FadeMs) _fades.RemoveAt(i);
        }

        if (_fades.Count == 0)
        {
            _fadeFrames?.Stop();
            _fadeFallback?.Stop();
        }
    }

    private void FinishFades()
    {
        foreach (var fade in _fades)
        {
            foreach (var brush in fade.Brushes.Values)
            {
                brush.Opacity = 1;
            }

            foreach (var target in fade.Targets)
            {
                target.InvalidateVisual();
            }
        }

        _fades.Clear();
        _fadeFrames?.Stop();
        _fadeFallback?.Stop();
    }

    /// <summary>Splits the runs at the fade's edges and gives the part inside it a fading brush.</summary>
    private static void Apply(Control control, Fade fade)
    {
        var all = Runs(control).ToList();
        if (all.Count > 200)
        {
            return; // Avoid quadratic inline-collection churn on huge blocks.
        }

        // Compute edits forward so character offsets stay exact, then apply per owner from back to front so indices stay valid.
        var now = Environment.TickCount64;
        var offset = 0;
        var edits = new List<(InlineCollection Owner, Run Run, List<Run> Parts)>();
        foreach (var (run, owner, foreground, host) in all)
        {
            var text = run.Text ?? "";
            var start = offset;
            offset += text.Length;
            var from = Math.Max(fade.Start, start) - start;
            var to = Math.Min(fade.End, offset) - start;
            if (from >= to || foreground is not ISolidColorBrush solid)
            {
                continue;
            }

            fade.Targets.Add(host);

            var parts = new List<Run>(3);
            if (from > 0)
            {
                parts.Add(Copy(run, text[..from], run.Foreground));
            }

            // Keep emoji and combining marks together when dividing a burst into overlapping fades.
            while (from < to)
            {
                var at = fade.RevealAt(start + from);
                var next = from;
                do
                {
                    next += StringInfo.GetNextTextElementLength(text.AsSpan(next, to - next));
                }
                while (next < to && fade.RevealAt(start + next) == at);

                if (!fade.Brushes.TryGetValue((solid.Color, at), out var brush))
                {
                    brush = new SolidColorBrush(solid.Color) { Opacity = Fade.Alpha(now, at) };
                    fade.Brushes[(solid.Color, at)] = brush;
                }

                parts.Add(Copy(run, text[from..next], brush));
                from = next;
            }
            if (to < text.Length)
            {
                parts.Add(Copy(run, text[to..], run.Foreground));
            }

            edits.Add((owner, run, parts));
        }

        for (var i = edits.Count - 1; i >= 0; i--)
        {
            var (owner, run, parts) = edits[i];
            var index = owner.IndexOf(run);
            if (index >= 0)
            {
                owner.RemoveAt(index);
                owner.InsertRange(index, parts);
            }
        }
    }

    private static Run Copy(Run run, string text, IBrush? foreground)
    {
        var copy = new Run(text) { Foreground = foreground };
        foreach (var property in new AvaloniaProperty[] { Inline.TextDecorationsProperty, TextElement.FontWeightProperty, TextElement.FontStyleProperty, TextElement.FontFamilyProperty, TextElement.FontSizeProperty, TextElement.BackgroundProperty })
        {
            if (run.IsSet(property))
            {
                copy.SetValue(property, run.GetValue(property));
            }
        }

        return copy;
    }

    /// <summary>Every run of every text block in a rendered block, in reading order, with its effective colour.</summary>
    private static IEnumerable<(Run Run, InlineCollection Owner, IBrush? Foreground, TextBlock Host)> Runs(Control control)
    {
        if (control is TextBlock { Inlines: { } inlines } textBlock)
        {
            foreach (var run in Walk(inlines, textBlock.Foreground, textBlock))
            {
                yield return run;
            }

            yield break;
        }

        foreach (var child in control.GetLogicalChildren().OfType<Control>())
        {
            foreach (var run in Runs(child))
            {
                yield return run;
            }
        }
    }

    private static IEnumerable<(Run, InlineCollection, IBrush?, TextBlock)> Walk(InlineCollection inlines, IBrush? inherited, TextBlock host)
    {
        foreach (var inline in inlines)
        {
            var foreground = inline.IsSet(TextElement.ForegroundProperty) ? inline.Foreground : inherited;
            switch (inline)
            {
                case Run run:
                    yield return (run, inlines, foreground, host);
                    break;
                case Span span:
                    foreach (var inner in Walk(span.Inlines, foreground, host))
                    {
                        yield return inner;
                    }

                    break;
            }
        }
    }
}
