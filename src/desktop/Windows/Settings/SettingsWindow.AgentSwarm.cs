using System.Windows;
using System.Windows.Controls;
using VibeCode.Services;

namespace VibeCode;

public partial class SettingsWindow
{
    private void InitializeAgentSwarmSettings()
    {
        AgentSwarmToggle.IsChecked = AppSettings.Current.AgentTeamSwarmEnabled;
        AgentSwarmCountPicker.ItemsSource = Enumerable.Range(AgentSwarmPolicy.MinimumCount,
            AgentSwarmPolicy.MaximumCount - AgentSwarmPolicy.MinimumCount + 1);
        AgentSwarmCountPicker.SelectedItem = AppSettings.Current.AgentTeamSwarmCount;
    }

    private void OnAgentSwarmChanged(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        AppSettings.Current.AgentTeamSwarmEnabled = AgentSwarmToggle.IsChecked == true;
        AppSettings.Current.Save();
    }

    private void OnAgentSwarmCountChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || AgentSwarmCountPicker.SelectedItem is not int count) return;
        AppSettings.Current.AgentTeamSwarmCount = count;
        AppSettings.Current.Save();
    }
}
