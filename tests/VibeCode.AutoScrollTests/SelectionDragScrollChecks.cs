using System.Collections.ObjectModel;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using VibeCode;
using VibeCode.UI;

/// <summary>
/// The selection glitch: select text, drag up past the top of the transcript, and it "goes up and down and up and down",
/// stuck that way until the mouse wheel is used. Two causes, each reproduced here before it was fixed:
///
///  1. The drag's edge-scroll timer kept an absolute scroll target of its own. A virtualizing list of mixed row heights
///     re-estimates its total height as it scrolls, which shifts the offset NUMBER while the content stays put, so the
///     remembered target then named different content and the view was thrown there. Measured before the fix on the
///     list below with a reply growing: 18 of 98 moves went the wrong way (6,305 px), 22 jumps over 60 px.
///  2. The main chat's stay-at-the-bottom rule did not know a selection was in progress, and threw the view back to the
///     bottom whenever the reply grew or a row arrived, under the drag.
///
/// What moved is measured on screen, row by row, never from the scroll offset - which is exactly the number that lies.
/// No real mouse is used: the drag is entered through TranscriptSelection's test seam and its own timer scrolls.
/// </summary>
internal static partial class Program
{
    private const BindingFlags HiddenStatic = BindingFlags.Static | BindingFlags.NonPublic;

    private static void Selection(string name, params object[] args) =>
        typeof(TranscriptSelection).GetMethod(name, HiddenStatic)!.Invoke(null, args);

    /// <summary>How far the rows on screen moved at each scroll of this transcript, in pixels (+ is down the screen).</summary>
    private sealed class ContentWatch : IDisposable
    {
        private readonly ListBox _list;
        private readonly ScrollViewer _scroll;
        private Dictionary<object, double> _previous;
        public List<double> Shifts { get; } = new();

        public ContentWatch(ListBox list, ScrollViewer scroll)
        {
            _list = list;
            _scroll = scroll;
            _previous = Snapshot();
            scroll.ScrollChanged += OnScrollChanged;
        }

        private Dictionary<object, double> Snapshot()
        {
            var rows = new Dictionary<object, double>();
            if (FindVisual<VirtualizingStackPanel>(_list) is not { } panel) return rows;
            foreach (var child in panel.Children)
                if (child is ListBoxItem { IsVisible: true, DataContext: TranscriptRow row } item)
                    try { rows[row] = item.TransformToAncestor(_list).Transform(new Point(0, 0)).Y; }
                    catch (InvalidOperationException) { /* recycled between the event and this look */ }
            return rows;
        }

        private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            if (!ReferenceEquals(e.OriginalSource, _scroll)) return;
            var now = Snapshot();
            var moved = now.Keys.Where(_previous.ContainsKey).Select(row => now[row] - _previous[row]).OrderBy(shift => shift).ToList();
            if (moved.Count > 0 && Math.Abs(moved[moved.Count / 2]) > 0.01) Shifts.Add(moved[moved.Count / 2]);
            _previous = now;
        }

        public void Dispose() => _scroll.ScrollChanged -= OnScrollChanged;
    }

    /// <summary>Cause 1, with nothing else involved: a plain recycling list of very different row heights, no
    /// stay-at-the-bottom logic at all. Dragging up must move the content steadily one way.</summary>
    private static void VerifyEdgeScrollIsSmooth(Grid host)
    {
        foreach (var replyGrowing in new[] { false, true })
        {
            var rows = new ObservableCollection<TranscriptRow>();
            var random = new Random(7);
            for (var i = 0; i < 500; i++)
                rows.Add(new TranscriptRow { Height = i % 9 == 0 ? 300 + random.Next(900) : 30 + random.Next(140) });
            var list = CreateTranscript(new ListCollectionView(rows));
            TranscriptSelection.SetIsEnabled(list, true);
            host.Children.Add(list);
            Pump("mixed-height transcript loads");
            var scroll = FindScrollViewer(list)!;
            scroll.ScrollToBottom();
            Pump("mixed-height transcript reaches its bottom");

            List<double> shifts;
            using (var watch = new ContentWatch(list, scroll))
            {
                // Pressed in the newest row, pointer held 20 px above the top edge.
                Selection("DragTo", list, rows.Count - 1, new Point(40, -20));
                for (var beat = 0; beat < 40; beat++)
                {
                    Wait(60);
                    if (replyGrowing) rows[^1].Height += 30;
                }
                Selection("EndDrag", list);
                Pump("mixed-height drag settles");
                shifts = watch.Shifts;
            }
            var label = replyGrowing ? "while a reply grows" : "in a quiet chat";
            var wrongWay = shifts.Where(shift => shift < -1).ToList();
            var jumps = shifts.Where(shift => Math.Abs(shift) > 120).ToList();
            Check(shifts.Count >= 30 && shifts.Sum() > 800,
                $"dragging past the top edge scrolls a mixed-height transcript up {label} ({shifts.Sum():0} px in {shifts.Count} moves)");
            Check(wrongWay.Count == 0,
                $"the content never moves the wrong way {label} ({wrongWay.Count} of {shifts.Count} moves, {wrongWay.Sum():0} px)");
            Check(jumps.Count == 0,
                $"and never jumps {label} ({jumps.Count} moves over 120 px, the largest {shifts.Select(Math.Abs).DefaultIfEmpty().Max():0} px)");
            Console.WriteLine($"Selection drag, mixed row heights, {label}: {shifts.Sum():0} px in {shifts.Count} moves, " +
                $"{wrongWay.Count} the wrong way, largest move {shifts.Select(Math.Abs).Max():0} px.");
            Selection("ClearRange", list);
            host.Children.Clear();
            Pump("mixed-height transcript unloads");
        }
    }

    /// <summary>Cause 2, on the real main-chat transcript with its real scroll handler: the chat is following live
    /// output when the drag starts, and the agent keeps writing throughout.</summary>
    private static void VerifySelectionDragScroll(MainWindow shell, ListBox list, ObservableCollection<TranscriptRow> rows,
        ScrollViewer scroll)
    {
        void Output() => typeof(MainWindow).GetMethod("OnChatItemsChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(shell, null);
        bool Selecting() => (bool)typeof(TranscriptSelection).GetMethod("IsSelecting", HiddenStatic)!.Invoke(null, [list])!;
        double FromBottom() => scroll.ScrollableHeight - scroll.VerticalOffset;

        scroll.ScrollToBottom();
        Pump("main chat returns to live output before the selection drag");
        rows.Add(new TranscriptRow { Height = 60 });
        Output();
        Pump("main chat follows one more row before the selection drag");
        Check(AtBottom(scroll), "the chat follows live output before the drag starts");

        List<double> shifts;
        using (var watch = new ContentWatch(list, scroll))
        {
            // Button down in the newest message, pointer dragged up and held just inside the top edge.
            Selection("DragTo", list, rows.Count - 1, new Point(40, 10));
            Check(Selecting(), "the drag is a selection in progress");
            for (var beat = 0; beat < 14; beat++)
            {
                Wait(70);
                rows[^1].Height += 24;   // the agent's reply keeps growing
                if (beat % 4 == 3)
                {
                    rows.Add(new TranscriptRow { Height = 48 });
                    Output();
                }
            }
            Selection("EndDrag", list);
            Pump("the drag's last scroll settles");
            shifts = watch.Shifts;
        }
        var wrongWay = shifts.Where(shift => shift < -1).ToList();
        Check(shifts.Count >= 10 && shifts.Sum() > 150, $"the drag scrolled the chat up ({shifts.Sum():0} px in {shifts.Count} moves)");
        Check(wrongWay.Count == 0,
            $"a selection drag is never thrown back toward the bottom while output arrives ({wrongWay.Count} of {shifts.Count} moves went the wrong way, {wrongWay.Sum():0} px)");
        Check(shifts.All(shift => Math.Abs(shift) <= 120), $"and the chat never jumps under it (largest move {shifts.Select(Math.Abs).Max():0} px)");
        Check(FromBottom() > 150, $"the drag ends well above the bottom ({FromBottom():0} px)");
        Console.WriteLine($"Selection drag, main chat following live output: {shifts.Sum():0} px in {shifts.Count} moves, " +
            $"{wrongWay.Count} the wrong way, largest move {shifts.Select(Math.Abs).Max():0} px.");

        // Scrolling up realizes rows and re-estimates the extent, so the drag's scroll usually arrives together with a
        // layout correction. On its own that reads as "the layout moved, keep following"; under a drag it is the reader
        // leaving the bottom. The view is well above the bottom here, as it is mid-drag.
        var follow = typeof(AutoScroll).GetMethod("ShouldFollowBottom", HiddenStatic)!;
        ScrollChangedEventArgs Change(double vertical, double extent) => (ScrollChangedEventArgs)Activator.CreateInstance(
            typeof(ScrollChangedEventArgs), BindingFlags.Instance | BindingFlags.NonPublic, null,
            [new Vector(0, scroll.VerticalOffset), new Vector(0, vertical), new Size(scroll.ExtentWidth, scroll.ExtentHeight),
                new Vector(0, extent), new Size(scroll.ViewportWidth, scroll.ViewportHeight), new Vector(0, 0)], null)!;
        bool Follows(ScrollChangedEventArgs change, bool dragging) => (bool)follow.Invoke(null, [scroll, change, true, 120.0, dragging])!;
        Check(Follows(Change(-8, -500), dragging: false), "a layout correction alone still keeps following, as before");
        Check(!Follows(Change(-8, -500), dragging: true), "the same event under a drag scrolling up is the reader leaving the bottom");
        Check(Follows(Change(0, 300), dragging: true), "output growing the transcript during a drag is not the reader leaving");

        // The range is still held after the button comes up: output must not move it either.
        using (var watch = new ContentWatch(list, scroll))
        {
            rows.Add(new TranscriptRow { Height = 300 });
            Output();
            Pump("output arrives while the dragged range is held");
            Check(watch.Shifts.Count == 0, "output does not move a held selection");

            // The drag took the reader away from the bottom, so clearing the range does not snap back there.
            Selection("ClearRange", list);
            rows.Add(new TranscriptRow { Height = 300 });
            Output();
            Pump("output arrives after the range is cleared");
            Check(watch.Shifts.Count == 0 && FromBottom() > 150, "the reader stays where the drag left them after the selection is cleared");
        }

        // A selection that never left the bottom: following resumes once it is cleared.
        scroll.ScrollToBottom();
        Pump("reader returns to the bottom");
        rows.Add(new TranscriptRow { Height = 40 });
        Output();
        Pump("following resumes at the bottom");
        Check(AtBottom(scroll), "back at the bottom, the chat follows output again");
        Selection("Hold", list, rows.Count - 2, rows.Count - 1);
        using (var watch = new ContentWatch(list, scroll))
        {
            rows.Add(new TranscriptRow { Height = 200 });
            Output();
            Pump("output arrives under a selection held at the bottom");
            Check(watch.Shifts.Count == 0 && !AtBottom(scroll), "a selection held at the bottom is not moved by new output");
        }
        Selection("ClearRange", list);
        Selection("DragTo", list, rows.Count - 1, new Point(40, 2));
        list.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
        {
            RoutedEvent = UIElement.PreviewMouseLeftButtonUpEvent,
            Handled = true,
        });
        bool EdgeScrolling() => (bool)typeof(TranscriptSelection).GetMethod("IsDragScrollingUp", HiddenStatic)!.Invoke(null, [list])!;
        Check(!EdgeScrolling() && Selecting(), "a handled button release stops edge scrolling and preserves the selected range");
        using (var watch = new ContentWatch(list, scroll))
        {
            list.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount) { RoutedEvent = Mouse.PreviewMouseMoveEvent });
            rows.Add(new TranscriptRow { Height = 80 });
            Output();
            Wait(100);
            Check(watch.Shifts.Count == 0 && Selecting(), "hover and new output leave the held selection in place after release");
        }
        Selection("ClearRange", list);
        rows.Add(new TranscriptRow { Height = 40 });
        Output();
        Pump("output arrives after that selection is cleared");
        Check(AtBottom(scroll), "and following resumes when it is cleared, because the reader never left the bottom");
    }

    /// <summary>Let the dispatcher run for a while, timers included.</summary>
    private static void Wait(int milliseconds)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(milliseconds), DispatcherPriority.Background,
            (_, _) => frame.Continue = false, Dispatcher.CurrentDispatcher);
        timer.Start();
        Dispatcher.PushFrame(frame);
        timer.Stop();
    }
}
