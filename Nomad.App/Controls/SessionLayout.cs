using Avalonia;
using Avalonia.Controls;

namespace Nomad.App.Controls;

/// <summary>
/// Adapts the session controls to the space left by the side panels.
/// </summary>
public sealed class SessionLayout : Grid
{
    /// <summary>
    /// Keep a usable text field when the sidebar or a split pane leaves little room.
    /// </summary>
    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        Classes.Set("small", e.NewSize.Width < 540);
        Classes.Set("mini", e.NewSize.Width < 400);
    }
}
