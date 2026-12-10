using System.Windows.Controls.Primitives;
using System.Windows.Data;
using VibeCode.UI;

namespace VibeCode;

public partial class SettingsWindow
{
    // This is session state, not a persisted preference. Both desktop shells share the same view model.
    // Anon mode only hides chats: every settings category stays open while it is on.
    internal void InitializeAnonModeSettings(MainViewModel viewModel)
    {
        AnonModeToggle.SetBinding(ToggleButton.IsCheckedProperty, new Binding(nameof(MainViewModel.IsAnonMode))
        {
            Source = viewModel,
            Mode = BindingMode.TwoWay,
        });
        AnonModeToggle.IsEnabled = true;
        Closed -= OnAnonModeSettingsClosed;
        Closed += OnAnonModeSettingsClosed;
    }

    private void OnAnonModeSettingsClosed(object? sender, EventArgs e) =>
        BindingOperations.ClearBinding(AnonModeToggle, ToggleButton.IsCheckedProperty);
}
