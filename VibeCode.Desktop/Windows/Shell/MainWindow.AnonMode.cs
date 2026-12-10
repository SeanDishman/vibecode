using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace VibeCode;

public partial class MainWindow
{
    // Anon mode hides chats only. These flyouts hang off the chat that just disappeared, so they close; the
    // account manager is not a chat and stays open.
    private void ApplyAnonModePresentation()
    {
        foreach (var popup in new[] { SlashPopup, MorePopup, BridgeMorePopup, BridgePeerPopup, ModePopup, ThinkPopup, ExtendedQueuePopup, ModelPopup, UsagePopup, GlmUsagePopup, BridgeUsagePopup, BridgeAnnouncePopup, BridgeCodexUsagePopup })
            popup.SetCurrentValue(Popup.IsOpenProperty, false);
        CloseTransientViews(this);
        PrefillCwdBox();
        RefreshSurfaceState();
        if (_vm.IsAnonMode) CwdBox.Focus();
    }

    // Closes with SetCurrentValue, never by assigning IsOpen. A ComboBox's list is a Popup whose IsOpen is a
    // TemplateBinding to IsDropDownOpen; assigning it a local false replaced that binding for good, so after one
    // Anon mode switch every dropdown in the window - the new-chat Account and Model pickers among them - stopped
    // opening until restart. SetCurrentValue closes the view and leaves bindings, styles and templates in charge.
    private static void CloseTransientViews(DependencyObject root)
    {
        if (root is FrameworkElement element)
        {
            if (element.ContextMenu is { IsOpen: true } menu) menu.SetCurrentValue(ContextMenu.IsOpenProperty, false);
            if (element.ToolTip is ToolTip { IsOpen: true } tip) tip.SetCurrentValue(System.Windows.Controls.ToolTip.IsOpenProperty, false);
        }
        if (root is ComboBox { IsDropDownOpen: true } combo) combo.SetCurrentValue(ComboBox.IsDropDownOpenProperty, false);
        if (root is Popup { IsOpen: true } popup) popup.SetCurrentValue(Popup.IsOpenProperty, false);
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            CloseTransientViews(VisualTreeHelper.GetChild(root, i));
    }
}
