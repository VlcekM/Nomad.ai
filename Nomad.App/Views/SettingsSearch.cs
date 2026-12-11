using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Styling;

namespace Nomad.App.Views;

/// <summary>
/// Filters the settings pages by a search. A page's children are its sections: a <c>pagetitle</c> and the rows under it, split by
/// <c>rowline</c>s. A row stays when every word of the search is in its text, its section's title or its page's name (the page's
/// <c>searchpage</c> heading); a section stays with any row, a page with any section. What a search hides is hidden over the
/// controls' own visibility (above their bindings), and given back to them when the search changes or ends; a value that stays the
/// same from one search to the next is left in place, so nothing shown already plays its entrance again.
/// </summary>
internal sealed class SettingsSearch
{
    /// <summary>
    /// What the current search puts over controls' own values (visibility, a first title's margin): the value, and how to undo it.
    /// </summary>
    private readonly Dictionary<(Control Control, AvaloniaProperty Property), (object? Value, IDisposable Undo)> _overrides = [];

    /// <summary>
    /// What the search being applied wants over controls' own values; becomes <see cref="_overrides"/> once it is worked out.
    /// </summary>
    private readonly Dictionary<(Control Control, AvaloniaProperty Property), object?> _wanted = [];

    /// <summary>
    /// How a row a search change brings back fades in.
    /// </summary>
    private static readonly Animation FadeIn = new()
    {
        Duration = TimeSpan.FromMilliseconds(180),
        Easing = new CubicEaseOut(),
        Children =
        {
            new KeyFrame { Cue = new Cue(0), Setters = { new Setter(Visual.OpacityProperty, 0.0) } },
            new KeyFrame { Cue = new Cue(1), Setters = { new Setter(Visual.OpacityProperty, 1.0) } },
        },
    };

    /// <summary>
    /// Filters the <c>page</c> panels among <paramref name="pages"/>' children by <paramref name="query"/>; an empty one gives every
    /// control its own values back. Returns whether anything matched (always, with no query).
    /// </summary>
    public bool Apply(Panel pages, string query)
    {
        var hiddenBefore = Hidden();
        _wanted.Clear();

        var words = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var any = words.Length == 0;
        if (!any)
        {
            foreach (var page in pages.Children.OfType<StackPanel>().Where(p => p.Classes.Contains("page")))
            {
                any |= FilterPage(page, words);
            }
        }

        Commit();
        FadeInShown(hiddenBefore);
        return any;
    }

    /// <summary>
    /// Shows a page when any of its sections matches, and only those sections' matching rows, the first shown title right under
    /// the page's name; returns whether it matched.
    /// </summary>
    private bool FilterPage(StackPanel page, string[] words)
    {
        var name = page.Children.OfType<TextBlock>().FirstOrDefault(t => t.Classes.Contains("searchpage"))?.Text ?? "";
        var matched = false;
        foreach (var (title, items) in Sections(page))
        {
            var shown = FilterSection(name + " " + title?.Text, title, items, words);
            if (shown && !matched && title is not null) Want(title, Layoutable.MarginProperty, new Thickness(0, 0, 0, 10));

            matched |= shown;
        }

        Want(page, Visual.IsVisibleProperty, matched);
        return matched;
    }

    /// <summary>
    /// A page's sections: each <c>pagetitle</c> with the children up to the next one (rows and rowlines); the children before the
    /// first title make a section without one. The page's <c>searchpage</c> heading is left out.
    /// </summary>
    private static List<(TextBlock? Title, List<Control> Items)> Sections(StackPanel page)
    {
        var sections = new List<(TextBlock? Title, List<Control> Items)> { (null, []) };
        foreach (var child in page.Children)
        {
            if (child is TextBlock { Classes: var classes } heading && classes.Contains("pagetitle"))
            {
                sections.Add((heading, []));
            }
            else if (!child.Classes.Contains("searchpage"))
            {
                sections[^1].Items.Add(child);
            }
        }

        return sections;
    }

    /// <summary>
    /// Hides a section's rows that don't match (each word in <paramref name="context"/>, its page's name and title, or in the row's
    /// own text), the rowlines that no longer sit between two shown rows, and its title when no row is left. Rows hidden by their
    /// own binding stay so, and don't count. Returns whether any row is shown.
    /// </summary>
    private bool FilterSection(string context, TextBlock? title, List<Control> items, string[] words)
    {
        var shown = items.Where(i => !IsRowline(i) && OwnVisibility(i) && Matches(context + " " + TextOf(i), words)).ToHashSet();
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var keep = IsRowline(item) ? KeepsRowline(items, i, shown) : shown.Contains(item);
            if (!keep) Want(item, Visual.IsVisibleProperty, false);
        }

        if (title is not null && shown.Count == 0) Want(title, Visual.IsVisibleProperty, false);

        return shown.Count > 0;
    }

    /// <summary>
    /// Whether the rowline at <paramref name="index"/> still separates two shown rows: one shown before it, and the next row after
    /// it shown too.
    /// </summary>
    private static bool KeepsRowline(List<Control> items, int index, HashSet<Control> shown)
    {
        var shownBefore = items.Take(index).Any(shown.Contains);
        var next = items.Skip(index + 1).FirstOrDefault(i => !IsRowline(i));
        return shownBefore && next is not null && shown.Contains(next);
    }

    /// <summary>
    /// Whether a page's child is one of the thin lines between rows.
    /// </summary>
    private static bool IsRowline(Control control) => control is Border && control.Classes.Contains("rowline");

    /// <summary>
    /// A control's visibility without the search's: what its binding or its own value says, else visible (the default).
    /// </summary>
    private static bool OwnVisibility(Control control) => control.GetBaseValue(Visual.IsVisibleProperty) is not { HasValue: true } own
        || own.Value;

    /// <summary>
    /// The text a row shows: its text blocks' (the ones not hidden inside it), joined.
    /// </summary>
    private static string TextOf(Control row) =>
        string.Join(" ", row.GetSelfAndLogicalDescendants()
            .OfType<TextBlock>()
            .Where(t => ShownWithin(t, row))
            .Select(t => t.Text));

    /// <summary>
    /// Whether a control and its parents up to <paramref name="row"/> are visible.
    /// </summary>
    private static bool ShownWithin(Control control, Control row)
    {
        for (ILogical? at = control; at is not null && at != row; at = at.LogicalParent)
        {
            if (at is Visual { IsVisible: false }) return false;
        }

        return true;
    }

    /// <summary>
    /// Whether every word of the search is in <paramref name="text"/>, in any case.
    /// </summary>
    private static bool Matches(string text, string[] words) =>
        words.All(w => text.Contains(w, StringComparison.CurrentCultureIgnoreCase));

    /// <summary>
    /// Notes a value the search being applied puts over a control's own.
    /// </summary>
    private void Want<T>(Control control, StyledProperty<T> property, T value) => _wanted[(control, property)] = value;

    /// <summary>
    /// Makes the overrides what <see cref="_wanted"/> says: undoes the ones no longer wanted or wanted with another value, and puts
    /// the new ones in place (above bindings and styles); the ones that stay the same are left alone.
    /// </summary>
    private void Commit()
    {
        foreach (var key in _overrides.Keys.ToList())
        {
            if (_wanted.TryGetValue(key, out var value) && Equals(value, _overrides[key].Value)) continue;

            _overrides[key].Undo.Dispose();
            _overrides.Remove(key);
        }

        foreach (var ((control, property), value) in _wanted)
        {
            if (_overrides.ContainsKey((control, property))) continue;

            if (control.SetValue(property, value, BindingPriority.Animation) is { } undo) _overrides[(control, property)] = (value, undo);
        }
    }

    /// <summary>
    /// The controls the current search hides.
    /// </summary>
    private HashSet<Control> Hidden() =>
        _overrides.Where(o => o.Key.Property == Visual.IsVisibleProperty && Equals(o.Value.Value, false))
            .Select(o => o.Key.Control)
            .ToHashSet();

    /// <summary>
    /// Fades in the rows (and titles) the last search hid that this one shows. Pages fade in by their own style as they show.
    /// </summary>
    private static void FadeInShown(HashSet<Control> hiddenBefore)
    {
        foreach (var control in hiddenBefore.Where(c => c.IsVisible && !c.Classes.Contains("page")))
        {
            _ = FadeIn.RunAsync(control);
        }
    }
}
