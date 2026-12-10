using System.IO;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using VibeCode.Services;

namespace VibeCode.UI;

/// <summary>
/// Shows one Codex <c>visualize</c> fragment, interactive, in its own window. The page comes from
/// <see cref="VisualizationRenderer"/>; the fragment's script runs inside its sandboxed frame. This window only ever
/// shows that page: other navigations and new windows are refused, and the page gets no host objects or web messages.
/// One window per fragment - opening it again re-renders (the model may have edited it) and brings that window forward.
/// </summary>
public partial class VisualizationWindow : Window
{
    private static readonly Dictionary<string, VisualizationWindow> OpenWindows = new(StringComparer.OrdinalIgnoreCase);
    private static Task<CoreWebView2Environment>? _environment;

    private readonly VisualizationReference _reference;
    private Task? _ready;
    private string? _pageUri;

    /// <summary>Runs just before a new viewer is shown. Tests place it off screen; the app leaves it unset.</summary>
    internal static Action<VisualizationWindow>? Opening { get; set; }

    private VisualizationWindow(VisualizationReference reference)
    {
        _reference = reference;
        InitializeComponent();
        Title = reference.Title + " - Visualization";
        // The skill asks for wide mode for waterfalls, flame charts and side-by-side panels.
        if (reference.Wide) { Width = 1180; Height = 760; }
        Closed += (_, _) =>
        {
            OpenWindows.Remove(Key(reference));
            View.Dispose();
        };
    }

    public static void Open(VisualizationReference reference, Window? owner)
    {
        if (OpenWindows.TryGetValue(Key(reference), out var existing))
        {
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            existing.Activate();
            existing.Load();
            return;
        }
        var window = new VisualizationWindow(reference);
        if (owner is { IsVisible: true }) window.Owner = owner;
        else window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        OpenWindows[Key(reference)] = window;
        Opening?.Invoke(window);
        window.Show();
        window.Load();
    }

    private static string Key(VisualizationReference reference) => Path.GetFullPath(reference.Path);

    private async void Load()
    {
        try
        {
            var page = VisualizationRenderer.Render(_reference, out var error);
            if (page is null) { ShowProblem(error ?? "This visualization could not be shown."); return; }
            await (_ready ??= InitializeAsync());
            _pageUri = new Uri(page).AbsoluteUri;
            View.Visibility = Visibility.Visible;
            Problem.Visibility = Visibility.Collapsed;
            View.CoreWebView2.Navigate(_pageUri);
        }
        catch (Exception ex)
        {
            _ready = null;   // a failed start (missing WebView2 runtime, say) is retried on the next open
            CrashLog.Write(ex, "VisualizationWindow");
            ShowProblem("The visualization viewer could not start: " + ex.Message);
        }
    }

    private async Task InitializeAsync()
    {
        try
        {
            var environment = await (_environment ??= CoreWebView2Environment.CreateAsync(
                browserExecutableFolder: null, userDataFolder: Path.Combine(VisualizationRenderer.CacheDirectory, "webview")));
            await View.EnsureCoreWebView2Async(environment);
        }
        catch
        {
            _environment = null;
            throw;
        }
        var core = View.CoreWebView2;
        core.Settings.AreHostObjectsAllowed = false;
        core.Settings.IsWebMessageEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.IsGeneralAutofillEnabled = false;
        core.Settings.IsPasswordAutosaveEnabled = false;
        // Compared as file paths: the browser and .NET may percent-encode a profile path with spaces or accents differently.
        core.NavigationStarting += (_, e) =>
        {
            if (!IsPage(e.Uri)) e.Cancel = true;
        };
        core.NewWindowRequested += (_, e) => e.Handled = true;
        core.ProcessFailed += (_, _) => ShowProblem("The visualization viewer stopped. Close it and open the visualization again.");
    }

    private bool IsPage(string? uri) =>
        _pageUri is not null && Uri.TryCreate(uri, UriKind.Absolute, out var target) && target.IsFile
        && string.Equals(target.LocalPath, new Uri(_pageUri).LocalPath, StringComparison.OrdinalIgnoreCase);

    private void ShowProblem(string message)
    {
        Problem.Text = message;
        View.Visibility = Visibility.Collapsed;
        Problem.Visibility = Visibility.Visible;
    }
}
