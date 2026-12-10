using System.Windows;
using System.Windows.Controls.Primitives;
using VibeCode.UI;

namespace VibeCode;

public partial class MainWindow
{
    private void OnAgentSwarmPick(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton toggle || Ctx<ChatViewModel>(sender) is not { } chat) return;
        var on = toggle.IsChecked == true;
        if (chat.AgentTeamSwarmMode != on) _vm.SetAgentTeamSwarmMode(chat, on);
        if (toggle.IsChecked != chat.AgentTeamSwarmMode)
            toggle.SetCurrentValue(ToggleButton.IsCheckedProperty, chat.AgentTeamSwarmMode);
    }
}
