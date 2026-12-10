using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using VibeCode.Services;

namespace VibeCode.UI;

/// <summary>
/// Keeps a picker popup's list scrollable and on screen.
///
/// A popup whose content is taller than the room above its button is not shrunk by WPF: it is pushed against the
/// screen edge and clipped, and a list inside a plain panel then has no scroll range at all. A long model list can therefore extend beyond the monitor. Capping the list's ScrollViewer at the room actually available - on the
/// monitor the window is on, in DIPs - gives it a scroll range and lets the popup sit beside its button.
/// </summary>
public static class PopupListFit
{
    /// <summary>PopupCard's margin, border and the list's own margin, top and bottom: 2 × (12 + 1 + 5).</summary>
    public const double Chrome = 36;
    /// <summary>Breathing room between the popup and the screen edge.</summary>
    public const double Gap = 8;
    /// <summary>Never squeeze a list below a few rows, even on a tiny or oddly placed window.</summary>
    public const double Floor = 160;
    /// <summary>Used when the anchor is not on screen yet (offscreen rendering, a window still being created).</summary>
    public const double Fallback = 480;

    /// <summary>Caps the first ScrollViewer inside <paramref name="popup"/> at the room beside its placement target.</summary>
    public static void Fit(Popup popup)
    {
        if (popup.Child is not DependencyObject child || popup.PlacementTarget is not FrameworkElement anchor) return;
        if (FindScroller(child) is { } scroller) scroller.MaxHeight = Room(anchor);
    }

    /// <summary>The tallest the list may be: the larger of the space above and below the anchor, minus chrome.</summary>
    public static double Room(FrameworkElement anchor)
    {
        try
        {
            if (Window.GetWindow(anchor) is not { } window || PresentationSource.FromVisual(anchor) is null) return Fallback;
            var area = DisplayMonitorService.WorkAreaFor(window);
            var top = anchor.PointToScreen(new Point(0, 0)).Y;
            var bottom = anchor.PointToScreen(new Point(0, anchor.ActualHeight)).Y;
            return RoomFor(top, bottom, area.Top, area.Bottom, VisualTreeHelper.GetDpi(anchor).DpiScaleY);
        }
        catch (InvalidOperationException) { return Fallback; }
        catch (System.ComponentModel.Win32Exception) { return Fallback; }
    }

    /// <summary>
    /// Pure arithmetic, in physical pixels in and DIPs out. WPF opens a Top-placed popup above its button when it fits
    /// and flips it below when there is more room there, so the cap is the larger side.
    /// </summary>
    public static double RoomFor(double anchorTopPx, double anchorBottomPx, double areaTopPx, double areaBottomPx, double dpiScale)
    {
        var scale = dpiScale > 0 ? dpiScale : 1;
        var above = (anchorTopPx - areaTopPx) / scale;
        var below = (areaBottomPx - anchorBottomPx) / scale;
        return Math.Max(Floor, Math.Max(above, below) - Chrome - Gap);
    }

    private static ScrollViewer? FindScroller(DependencyObject root)
    {
        // Logical tree first: a popup that has never been opened has no visual tree yet, but its XAML children exist.
        foreach (var child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is ScrollViewer scroller) return scroller;
            if (child is DependencyObject node && FindScroller(node) is { } nested) return nested;
        }
        return null;
    }
}
