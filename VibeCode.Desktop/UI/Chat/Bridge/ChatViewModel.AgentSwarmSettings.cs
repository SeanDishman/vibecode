using VibeCode.Services;

namespace VibeCode.UI;

public sealed partial class ChatViewModel
{
    private bool _lastAgentSwarmEnabled;
    private bool _agentSwarmSettingsSubscribed;

    private void InitializeAgentSwarmSettings()
    {
        _lastAgentSwarmEnabled = AppSettings.Current.AgentTeamSwarmEnabled;
        _agentTeamSwarmMode = _lastAgentSwarmEnabled;
        _agentSwarmSettingsSubscribed = true;
        AppSettings.Changed += OnAgentSwarmSettingsChanged;
    }

    private void OnAgentSwarmSettingsChanged()
    {
        var enabled = AppSettings.Current.AgentTeamSwarmEnabled;
        void Apply()
        {
            if (!_agentSwarmSettingsSubscribed || _lastAgentSwarmEnabled == enabled) return;
            _lastAgentSwarmEnabled = enabled;
            // Other settings saves (including count changes) preserve a team's composer override.
            // Never enable swarm for an Advanced Bridge role or change its assignment flow.
            if (!enabled || ShowAgentTeamToggle) AgentTeamSwarmMode = enabled;
        }
        if (_ui.CheckAccess()) Apply();
        else Post(Apply);
    }

    private void CloseAgentSwarmSettings()
    {
        _agentSwarmSettingsSubscribed = false;
        AppSettings.Changed -= OnAgentSwarmSettingsChanged;
    }
}
