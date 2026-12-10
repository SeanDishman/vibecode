using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VibeCode;
using VibeCode.UI;

internal static partial class Program
{
    private static void VerifyThinkingScroll(Grid host, Window window)
    {
        var resources = Application.Current.Resources;
        resources.MergedDictionaries.Add((ResourceDictionary)Application.LoadComponent(
            new Uri("/VibeCode;component/Themes/Dark.xaml", UriKind.Relative)));
        resources["BoolVis"] = new BooleanToVisibilityConverter();
        resources["ShowIf"] = new NonEmptyToVisibilityConverter();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var shell = (MainWindow)typeof(MainWindow).GetConstructors(flags)
            .Single(ctor => ctor.GetParameters().Length == 3).Invoke([new MainViewModel(), null, true]);
        var originalSize = new Size(window.Width, window.Height);
        try
        {
            window.Width = 780;
            window.Height = 480;
            var list = (ListBox)shell.FindName("MsgList");
            ((Panel)list.Parent).Children.Remove(list);
            list.Resources.MergedDictionaries.Add(shell.Resources);
            list.Visibility = Visibility.Visible;
            host.Children.Add(list);
            VerifyThinkingTranscript(list, shell, "main");
            // Bridge panes use the same thought template with AutoScroll instead of the shell's scroll handler.
            list.RemoveHandler(ScrollViewer.ScrollChangedEvent, Delegate.CreateDelegate(
                typeof(ScrollChangedEventHandler), shell, typeof(MainWindow).GetMethod("OnMsgScrollChanged", flags)!));
            AutoScroll.SetEnabled(list, true);
            window.Width = 430;
            VerifyThinkingTranscript(list, shell, "bridge");
        }
        finally
        {
            host.Children.Clear();
            shell.Close();
            window.Width = originalSize.Width;
            window.Height = originalSize.Height;
        }
    }

    private static void VerifyThinkingTranscript(ListBox list, MainWindow shell, string surface)
    {
        var rows = new ObservableCollection<ItemVm>();
        for (var i = 0; i < 40; i++) rows.Add(new TextItem { Text = $"Earlier message {i}." });
        var thought = new ThinkingItem
        {
            Text = string.Join("\n", Enumerable.Range(0, 100).Select(i => $"Thought line {i:D3}: a stable line of selectable reasoning while later output arrives.")),
            Streaming = true,
        };
        rows.Add(thought);
        rows.Add(new PendingItem());
        list.ItemsSource = rows;
        list.ScrollIntoView(thought);
        Pump("real thought row is realized");
        var toggle = ThoughtDescendants<ToggleButton>(list).Single(control => control.Name == "thToggle");
        toggle.IsChecked = true;
        Pump("long thought process expands");
        var body = ThoughtDescendants<TextBox>(list).Single(control => ReferenceEquals(control.DataContext, thought));
        var scroll = FindScrollViewer(list)!;
        Check(body.IsInactiveSelectionHighlightEnabled, "a selection that pauses updates stays visible without keyboard focus");
        Check(body.ActualHeight > scroll.ViewportHeight * 2, "reproduction has a thought body taller than the viewport");
        scroll.ScrollToVerticalOffset(scroll.ScrollableHeight);
        Pump("reader reaches the bottom of the expanded thought");
        var selectionStart = body.Text.LastIndexOf("Thought line 098", StringComparison.Ordinal);
        body.Select(selectionStart, 16);
        Pump("reader selects text near the bottom");
        var selected = body.SelectedText;
        var before = scroll.VerticalOffset;
        thought.Append("\nThought line 100: more text is arriving while the reader selects an earlier line.");
        Pump("streamed thought text updates while selected");
        Console.WriteLine($"{surface} thought update: scroll {before:0.##} -> {scroll.VerticalOffset:0.##}; selection {selectionStart}/16 -> {body.SelectionStart}/{body.SelectionLength}");
        Check(body.SelectionStart == selectionStart && body.SelectionLength == 16 && body.SelectedText == selected,
            "streaming preserves the selected thought text and character range");
        Check(Math.Abs(scroll.VerticalOffset - before) < 1,
            "streaming holds the reader's viewport while thought text is selected");
        Check(body.Text != thought.Text, "new model output is buffered while the native selection is active");
        var anchorY = body.TranslatePoint(body.GetRectFromCharacterIndex(selectionStart).TopLeft, list).Y;
        rows.Add(new TextItem { Text = "A tool or another agent reports new output below the selected thought." });
        typeof(MainWindow).GetMethod("OnChatItemsChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(shell, null);
        Pump("new transcript output arrives while thought text is selected");
        Check(body.SelectedText == selected && Math.Abs(body.TranslatePoint(
                body.GetRectFromCharacterIndex(selectionStart).TopLeft, list).Y - anchorY) < 1,
            "new messages do not move or clear the selected passage");
        // TextBox's native caret can ask an ancestor to reveal a rectangle in an already visible, tall row.
        // The reader is looking at the end of the thought; the start is several viewports away.
        var readingBeforeRequest = scroll.VerticalOffset;
        body.BringIntoView(body.GetRectFromCharacterIndex(0));
        Pump("a child requests visibility while the reader holds a selection");
        Console.WriteLine($"{surface} child request: {readingBeforeRequest:0.##} -> {scroll.VerticalOffset:0.##}");
        Check(Math.Abs(scroll.VerticalOffset - readingBeforeRequest) < 1 && body.SelectedText == selected,
            "a child visibility request cannot pull the transcript away from the selected passage");
        var evidence = Path.Combine(Environment.CurrentDirectory, "artifacts", "thinking-scroll");
        Directory.CreateDirectory(evidence);
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(list.ActualWidth), (int)Math.Ceiling(list.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(list);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using (var file = File.Create(Path.Combine(evidence, surface + "-selected.png"))) encoder.Save(file);

        body.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(body), Environment.TickCount, Key.Home)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent });
        body.BringIntoView(body.GetRectFromCharacterIndex(0));
        Pump("keyboard navigation reveals an offscreen line");
        Check(scroll.VerticalOffset < readingBeforeRequest - 100, "the reader can still navigate to an offscreen line by keyboard");
        body.Select(selectionStart, 0);
        Pump("reader clears selection and the latest snapshot is displayed");
        Check(body.Text == thought.Text, "buffered output appears after selection ends without losing text");
        body.Select(0, 0);
        scroll.ScrollToBottom();
        Pump("reader returns to live thinking");
        for (var delta = 0; delta < 6; delta++)
        {
            thought.Append("\nAnother reasoning line arrives while the reader follows the bottom.");
            Pump("thought text grows while following");
            Check(AtBottom(scroll), "appended thought text stays at the bottom without a caret reset");
            Check(body.Text == thought.Text, "live thought text remains complete");
        }

        scroll.ScrollToVerticalOffset(scroll.VerticalOffset - 450);
        Pump("reader scrolls up inside the expanded thought");
        var readingOffset = scroll.VerticalOffset;
        var readingOrigin = body.TranslatePoint(new Point(0, 0), list).Y;
        thought.Append("\nNew text while the reader is above the bottom.");
        Pump("thought grows while reader is detached");
        var updatedOrigin = body.TranslatePoint(new Point(0, 0), list).Y;
        Console.WriteLine($"{surface} detached update: offset {readingOffset:0.##} -> {scroll.VerticalOffset:0.##}; text origin {readingOrigin:0.##} -> {updatedOrigin:0.##}");
        Check(Math.Abs(updatedOrigin - readingOrigin) < 1, "reading position survives streaming above the bottom");

        var beforeDrag = body.Text;
        Check(body.CaptureMouse(), "native thought text can capture a selection gesture");
        thought.Append("\nA chunk arriving between mouse-down and the first selected character.");
        Pump("streaming during an unfinished selection gesture");
        Check(body.Text == beforeDrag, "mouse capture protects the native drag anchor even before a range exists");
        body.ReleaseMouseCapture();
        Pump("unfinished selection gesture releases capture");
        Check(body.Text == thought.Text, "releasing capture flushes pending thought text");

        body.Select(body.Text.Length - 30, 30);
        var finalSelected = body.SelectedText;
        thought.Text = "The provider sends a shorter final version of this thought.";
        thought.Streaming = false;
        Pump("a final provider replacement arrives during selection");
        Check(body.SelectedText == finalSelected, "a final replacement does not destroy selected text");
        body.Select(body.SelectionStart, 0);
        Pump("selection ends after the final replacement");
        Check(body.Text == thought.Text && body.CaretIndex <= body.Text.Length,
            "shorter final text is applied with a valid caret after selection ends");

        var folded = new ThinkingItem { Text = "A second thought block.", Streaming = true };
        thought.Fold(folded);
        folded.Append(" More of the folded block arrives.");
        Pump("folded thought blocks update the same text host");
        Check(body.Text == thought.Text, "folded blocks keep their complete text");
        body.Select(0, 10);
        folded.Append(" Buffered until the reader closes the thought.");
        toggle.IsChecked = false;
        Pump("a selected thought is collapsed");
        toggle.IsChecked = true;
        Pump("the thought is reopened with the latest output");
        Check(body.Text == thought.Text && body.SelectionLength == 0,
            "reopening a thought clears an invisible selection pause and shows the latest text");
        body.Select(0, 10);
        var recycled = new ThinkingItem { Text = "A different thought row in the same container." };
        var thoughtPanel = (FrameworkElement)VisualTreeHelper.GetParent(toggle);
        thoughtPanel.DataContext = recycled;
        Pump("a different row replaces a selected thought");
        Check(toggle.IsChecked == false && body.Text == recycled.Text && body.SelectionLength == 0,
            "a recycled thought starts closed with its own text and selection");
        thoughtPanel.ClearValue(FrameworkElement.DataContextProperty);
        Pump("the original thought is shown again");
        Check(toggle.IsChecked == true && body.Text == thought.Text, "returning to the original thought restores its open state");
        Console.WriteLine($"PASS: {surface} thought scroll, selection, capture, replacement and recycling.");
    }

    private static IEnumerable<T> ThoughtDescendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (var descendant in ThoughtDescendants<T>(child)) yield return descendant;
        }
    }
}
