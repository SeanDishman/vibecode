using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using VibeCode.UI;

internal static partial class Program
{
    private static void Pump()
    {
        for (var i = 0; i < 4; i++)
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
    }

    private static void VerifyComposerPaste()
    {
        var (vm, chats) = Team("composer-paste", 2);
        Property(vm, "ActiveChat", chats[0]);
        var resources = Application.Current.Resources.MergedDictionaries;
        var theme = (ResourceDictionary)Application.LoadComponent(new Uri("/VibeCode;component/Themes/Dark.xaml", UriKind.Relative));
        theme["BoolVis"] = new BooleanToVisibilityConverter();
        theme["ShowIf"] = new NonEmptyToVisibilityConverter();
        resources.Add(theme);
        var shell = (VibeCode.MainWindow)typeof(VibeCode.MainWindow).GetConstructors(Flags)
            .Single(c => c.GetParameters().Length == 3).Invoke([vm, null, true]);
        try
        {
            shell.Left = -32000;
            shell.Top = -32000;
            shell.ShowInTaskbar = false;
            shell.ShowActivated = false;
            shell.Show();
            Pump();
            var clipboard = new DataObject();
            clipboard.SetImage(BitmapSource.Create(2, 1, 96, 96, PixelFormats.Bgra32, null,
                new byte[] { 0, 0, 255, 255, 0, 255, 0, 255 }, 8));
            shell.ComposerClipboardHasImage = () => clipboard.ContainsImage();
            shell.ReadComposerClipboardImage = () => clipboard.GetImage();
            var main = (TextBox)shell.FindName("InputBox");
            main.Text = "draft";
            ClickPaste(main);
            Check("clicking Paste attaches one PNG with a thumbnail and preserves the draft",
                chats[0].Attachments.SingleOrDefault() is { MediaType: "image/png", HasPreview: true, Data: { Length: > 8 } png }
                && png.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) && main.Text == "draft");

            clipboard.SetText("alternate text");
            PressCtrlV(main);
            Check("Ctrl+V stages one more image when the clipboard also offers text",
                chats[0].Attachments.Count == 2 && main.Text == "draft");

            vm.SetBridgeTerminalMode(true);
            Property(vm, "ShowBridge", true);
            vm.SelectBridgeTerminal(chats[1]);
            Pump();
            var panel = (BridgeSharedTerminal)shell.FindName("BridgeSharedPanel");
            var box = Descendants<TextBox>(panel).Single(t => t.Name == "PaneInput" && t.DataContext == chats[1]);
            ClickPaste(box);
            Check("the Bridge composer's menu attaches the image only to its own chat",
                chats[1].Attachments.SingleOrDefault() is { IsImage: true, HasPreview: true } && chats[0].Attachments.Count == 2);

            // Observe the point where an ordinary paste falls through to TextBox, before it reads the system clipboard.
            var fellThrough = false;
            CommandManager.AddPreviewExecutedHandler(box, (_, e) => { fellThrough = true; e.Handled = true; });
            box.IsReadOnly = true;
            ApplicationCommands.Paste.Execute(null, box);
            Check("a read-only composer cannot stage a clipboard image", fellThrough && chats[1].Attachments.Count == 1);
            box.IsReadOnly = false;
            fellThrough = false;
            clipboard = new DataObject(DataFormats.UnicodeText, "plain text");
            ApplicationCommands.Paste.Execute(null, box);
            Check("text-only Paste falls through to the text editor", fellThrough && chats[1].Attachments.Count == 1);
            var longText = new string('a', 2001);
            var longPaste = new DataObjectPastingEventArgs(new DataObject(DataFormats.UnicodeText, longText), false, DataFormats.UnicodeText);
            box.RaiseEvent(longPaste);
            Check("long text still uses the pane's text attachment path",
                longPaste.CommandCancelled && chats[1].Attachments.Last().Text == longText);
        }
        finally
        {
            shell.Close();
            resources.Remove(theme);
        }
    }

    [DllImport("user32.dll")] private static extern bool GetKeyboardState(byte[] state);
    [DllImport("user32.dll")] private static extern bool SetKeyboardState(byte[] state);

    private static void PressCtrlV(TextBox box)
    {
        // WPF checks the calling thread's modifier state when matching a routed key event to a command.
        var original = new byte[256];
        var pressed = new byte[256];
        pressed[KeyInterop.VirtualKeyFromKey(Key.LeftCtrl)] = pressed[0x11] = pressed['V'] = 0x80;
        if (!GetKeyboardState(original) || !SetKeyboardState(pressed)) throw new InvalidOperationException("Cannot set fixture modifiers.");
        try
        {
            var key = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(box)!, Environment.TickCount, Key.V)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            box.RaiseEvent(key);
            if (!key.Handled)
            {
                key.RoutedEvent = Keyboard.KeyDownEvent;
                box.RaiseEvent(key);
            }
            Check("the composer handles the Ctrl+V key gesture", key.Handled);
        }
        finally { SetKeyboardState(original); }
    }

    private static void ClickPaste(TextBox box)
    {
        var menu = TextEditMenu.BuildFor(box);
        box.ContextMenu = menu;
        menu.PlacementTarget = box;
        menu.Opacity = 0;
        menu.StaysOpen = true;
        var opened = false;
        menu.Opened += (_, _) => opened = true;
        menu.IsOpen = true;
        try
        {
            Pump();
            var paste = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Paste"));
            Check($"{box.Name} opened its menu with Paste enabled (opened={opened}, enabled={paste.IsEnabled})",
                opened && paste.IsEnabled && paste.CommandTarget == box);
            ((IInvokeProvider)new MenuItemAutomationPeer(paste)).Invoke();
            Pump();
        }
        finally { menu.IsOpen = false; }
    }
}
