using System.ComponentModel;
using System.Collections.Specialized;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using VibeCode.Services;

namespace VibeCode;

/// <summary>
/// The pairing and status surface for <see cref="PhoneBridgeService"/>.
///
/// Phones reach this PC only through the user's relay server, so the window is the server, the generated apps, the
/// paired phones and, under Developer, the phone app's auto-update. Phone access starts only after it is enabled;
/// that preference is restored on app launch.
/// </summary>
public partial class PhoneBridgeWindow : Window
{
    private static PhoneBridgeWindow? _open;
    private readonly DispatcherTimer _tick;
    private readonly PhoneBridgeService _bridge = PhoneBridgeService.Instance;
    private bool _closed;

    public PhoneBridgeWindow()
    {
        InitializeComponent();
        InitializeLanShare();
        AutoUpdateToggle.IsChecked = PhoneAppUpdates.Enabled;
        _bridge.PropertyChanged += OnBridgeChanged;
        _bridge.Devices.CollectionChanged += OnDevicesChanged;
        PhoneRelay.Instance.PropertyChanged += OnRelayChanged;

        // Only runs while this window is open — the countdown is the only thing that needs a per-second tick and
        // there is no reason for it to exist when nobody is watching a code expire.
        _tick = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher) { Interval = TimeSpan.FromSeconds(1) };
        _tick.Tick += (_, _) => _bridge.TickPairingCountdown();
        _tick.Start();

        // A dark title bar like the rest of the app's windows; Windows otherwise draws a white one over the dark window.
        SourceInitialized += (_, _) =>
        {
            try
            {
                var enabled = 1;
                DwmSetWindowAttribute(new System.Windows.Interop.WindowInteropHelper(this).Handle, 20, ref enabled, sizeof(int));
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
        };

        Refresh(recheck: true);
    }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int attrValue, int attrSize);

    /// <summary>Shows the window, or brings the existing one forward. One bridge, one window.</summary>
    public static void Open(Window owner)
    {
        if (_open is not null)
        {
            if (_open.WindowState == WindowState.Minimized) _open.WindowState = WindowState.Normal;
            _open.Activate();
            return;
        }
        _open = new PhoneBridgeWindow { Owner = owner };
        _open.Show();
    }

    private static bool _promptHooked;

    /// <summary>Asks the user about every phone that opens a generated app. Hooked once for the life of the app, so
    /// the question comes up whether or not this window is open.</summary>
    public static void HookPairingPrompt()
    {
        if (_promptHooked) return;
        _promptHooked = true;
        PhoneBridgeService.Instance.PairingRequested += app =>
            Application.Current?.Dispatcher.BeginInvoke(() => AskToAllow(app));
    }

    /// <summary>The only step of pairing that needs a person: nothing is typed on the phone, so this is where the user
    /// proves the phone in their hand is the one asking - both screens show the same code.</summary>
    private static void AskToAllow(PhoneEnrolment app)
    {
        if (!app.AwaitingApproval) return;
        var code = app.RequestCode.Length == 6 ? $"{app.RequestCode[..3]} {app.RequestCode[3..]}" : app.RequestCode;
        var file = System.IO.Path.GetFileName(app.ApkPath);
        var text = $"\"{app.RequestName}\" opened {(file.Length > 0 ? file : "a VibeCode app")} and is asking to connect to this PC.\n\n"
                   + $"Code on that phone:   {code}\n\n"
                   + "Choose Yes only if the phone in your hand shows this same code. Once allowed, it can see and run your "
                   + "chats from anywhere.\n\nNo refuses it, and that app file can never be used again.";
        var owner = (Window?)_open ?? Application.Current?.MainWindow;
        var answer = owner is { IsVisible: true }
            ? MessageBox.Show(owner, text, "Allow this phone?", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
            : MessageBox.Show(text, "Allow this phone?", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (answer == MessageBoxResult.Yes) PhoneBridgeService.Instance.ApproveEnrolment(app.Id);
        else PhoneBridgeService.Instance.RefuseEnrolment(app.Id);
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _tick.Stop();
        _bridge.PropertyChanged -= OnBridgeChanged;
        _bridge.Devices.CollectionChanged -= OnDevicesChanged;
        PhoneRelay.Instance.PropertyChanged -= OnRelayChanged;
        DisposeLanShare();
        // Leaving pairing open behind a closed window would mean a code nobody can read is still accepted.
        _bridge.ClosePairing();
        _open = null;
        base.OnClosed(e);
    }

    private void OnBridgeChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Countdown bindings update themselves. Do not run COM and VPN processes every second.
        if (e.PropertyName == nameof(PhoneBridgeService.PairingCountdown)) return;
        Refresh(recheck: e.PropertyName is nameof(PhoneBridgeService.Running) or nameof(PhoneBridgeService.Port));
    }

    private void OnDevicesChanged(object? sender, NotifyCollectionChangedEventArgs e) => Refresh();

    private void Refresh(bool recheck = false)
    {
        // Enrollment and manual pairing raise changes from a socket thread. Touching WPF controls here used
        // to throw after the enrollment was spent, dropping the phone's response and its only connection key.
        // Queue the view update without making the network request wait for the UI.
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => Refresh(recheck)));
            return;
        }
        if (_closed) return;

        PowerButton.Content = _bridge.Running ? "Turn off" : "Turn on";
        NoDevices.Visibility = _bridge.Devices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ErrorLine.Text = _bridge.Error;
        ErrorLine.Visibility = _bridge.HasError ? Visibility.Visible : Visibility.Collapsed;
        RefreshRelay();
        RefreshApk();
        RefreshAutoUpdate();
        // LAN Share still serves app downloads on the local network, so it needs this PC's current addresses.
        if (recheck) LanShareService.Instance.RefreshAddresses();
    }

    // ---------------- relay server ----------------

    private bool _relayBusy;

    private void OnRelayChanged(object? sender, PropertyChangedEventArgs e) => Refresh();

    private void RefreshRelay()
    {
        var relay = PhoneRelay.Instance;
        var settings = relay.Settings;
        var ready = settings?.IsComplete == true;
        RelaySetupPanel.Visibility = ready ? Visibility.Collapsed : Visibility.Visible;
        RelayReadyPanel.Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
        RelaySetupButton.IsEnabled = !_relayBusy;
        if (ready)
        {
            RelayDetails.Text = $"{settings!.User}@{settings.Host}:{settings.Port}\nHost key {settings.HostKeyFingerprint}";
            if (!_relayBusy) ShowRelayStatus(relay.Status.Length > 0 ? relay.Status : "Starting the relay…", relay.Connected ? "Green" : "Amber");
        }
        else if (!_relayBusy)
        {
            ShowRelayStatus("Not set up yet. Your phone reaches this PC only through a server, so connect one first.", "Muted");
        }
    }

    private void ShowRelayStatus(string text, string brush)
    {
        RelayStatus.Text = text;
        RelayStatus.Foreground = (System.Windows.Media.Brush)FindResource(brush);
    }

    /// <summary>The form as a login: host, port, user, password and key file. Null, with the reason shown, when it is
    /// not complete. A key file stands in for the password.</summary>
    private (string Host, int Port, string User, string Password, string? KeyFile)? ReadRelayLogin(Action<string> fail)
    {
        var address = RelayHostBox.Text.Trim();
        var user = RelayUserBox.Text.Trim();
        var password = RelayPasswordBox.Password;
        var keyFile = RelayKeyBox.Text.Trim().Trim('"');
        var port = 22;
        var host = address;
        var colon = address.LastIndexOf(':');
        if (colon > 0 && address.IndexOf(':') == colon)   // host:port (bare IPv6 has several colons)
        {
            if (!int.TryParse(address[(colon + 1)..], out port) || port is < 1 or > 65535)
            {
                fail("That port is not a number between 1 and 65535.");
                return null;
            }
            host = address[..colon];
        }
        host = host.Trim('[', ']');
        if (host.Length == 0 || user.Length == 0 || password.Length == 0 && keyFile.Length == 0)
        {
            fail("Enter the server address, the SSH username, and its password or key file.");
            return null;
        }
        return (host, port, user, password, keyFile.Length > 0 ? keyFile : null);
    }

    /// <summary>The server key the user confirmed in this window, so testing and then connecting asks only once.</summary>
    private (string Host, int Port, RelayHostKey Key)? _confirmedServer;

    /// <summary>The server's host key, confirmed by the user (once per server while this window is open). Null when they
    /// said it is not theirs.</summary>
    private async Task<RelayHostKey?> ConfirmServerAsync(string host, int port, bool forPassword, Action<string> status)
    {
        if (_confirmedServer is { } known && known.Host.Equals(host, StringComparison.OrdinalIgnoreCase) && known.Port == port)
            return known.Key;
        status($"Reading {host}'s identity…");
        var key = await PhoneRelay.ProbeHostKeyAsync(host, port);
        var answer = MessageBox.Show(this,
            $"{host} identifies itself with this {key.Name} key:\n\n{key.Fingerprint}\n\n"
            + (forPassword ? "Before your password is sent, make sure it is your server." : "Make sure it is your server.")
            + " On the server, this command shows its fingerprint:\n\n"
            + $"ssh-keygen -lf /etc/ssh/ssh_host_{KeyFileName(key.Name)}_key.pub\n\nDoes it match?",
            "Confirm your server", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return null;
        _confirmedServer = (host, port, key);
        return key;
    }

    private static string LoginError(Exception ex) => ex switch
    {
        Renci.SshNet.Common.SshAuthenticationException => "The server refused that login: wrong username, password or key.",
        System.Net.Sockets.SocketException or Renci.SshNet.Common.SshConnectionException or Renci.SshNet.Common.SshOperationTimeoutException
            => $"Couldn't reach the server: {ex.Message}",
        _ => ex.Message,
    };

    private async void OnRelayTest(object sender, RoutedEventArgs e)
    {
        void Say(string text, bool error = false)
        {
            ShowRelayStatus(text, error ? "Red" : "Muted");
        }
        if (ReadRelayLogin(text => Say(text, error: true)) is not { } login) return;
        RelayTestButton.IsEnabled = false;
        try
        {
            var pinned = await ConfirmServerAsync(login.Host, login.Port, forPassword: login.KeyFile is null, text => Say(text));
            if (pinned is null) return;
            Say($"Testing {login.User}@{login.Host}…");
            await PhoneRelay.TestLoginAsync(login.Host, login.Port, login.User, login.Password, login.KeyFile, pinned);
            Say($"The login works: {login.User}@{login.Host}"
                + (login.KeyFile is null ? " with that password." : $" with the key {Path.GetFileName(login.KeyFile)}.")
                + " Press Connect the server to set the relay up.");
            RelayStatus.Foreground = (System.Windows.Media.Brush)FindResource("Green");
        }
        catch (Exception ex)
        {
            Say("Test failed. " + LoginError(ex), error: true);
            CrashLog.Note("PhoneRelay", $"login test failed - {ex.GetType().Name}: {ex.Message}");
        }
        finally { RelayTestButton.IsEnabled = true; }
    }

    private async void OnRelaySetup(object sender, RoutedEventArgs e)
    {
        if (ReadRelayLogin(text => ShowRelayStatus(text, "Red")) is not { } login) return;

        _relayBusy = true;
        RelaySetupButton.IsEnabled = false;
        try
        {
            var key = await ConfirmServerAsync(login.Host, login.Port, forPassword: login.KeyFile is null,
                text => ShowRelayStatus(text, "Muted"));
            if (key is null)
            {
                ShowRelayStatus("Cancelled. Nothing was sent to the server.", "Muted");
                return;
            }
            var progress = new Progress<string>(step => ShowRelayStatus(step + "…", "Muted"));
            await PhoneRelay.Instance.SetUpAsync(login.Host, login.Port, login.User, login.Password, key, progress, keyFile: login.KeyFile);
            RelayPasswordBox.Clear();
        }
        catch (Exception ex)
        {
            ShowRelayStatus(ex is Renci.SshNet.Common.SshAuthenticationException
                ? "The server refused that login: wrong username, password or key."
                : $"Could not set up the relay: {ex.Message}", "Red");
            CrashLog.Note("PhoneRelay", $"setup failed - {ex}");
        }
        finally
        {
            _relayBusy = false;
            Refresh();
        }
    }

    private static string KeyFileName(string algorithm) => algorithm switch
    {
        "ssh-ed25519" => "ed25519",
        var a when a.StartsWith("ecdsa", StringComparison.Ordinal) => "ecdsa",
        _ => "rsa",
    };

    private void OnRelayForget(object sender, RoutedEventArgs e)
    {
        var answer = MessageBox.Show(this,
            "Stop using this server? Phone apps built for it will only work on your Wi-Fi until you set a server up "
            + "again and generate new apps. Their keys stay on the server until you remove them there.",
            "Phone", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.OK) return;
        PhoneRelay.Instance.Forget();
        Refresh();
    }

    /// <summary>One generated app as the window lists it.</summary>
    public sealed record ApkRow(string Id, string Path, string State, System.Windows.Media.Brush StateBrush,
        bool CanCancel, bool HasFile)
    {
        /// <summary>Six digits, or "" when this app has no code or can no longer be claimed.</summary>
        public string Code { get; init; } = "";
        public string CodeText => Code.Length == 6 ? $"{Code[..3]} {Code[3..]}" : Code;
        public string CodeSpoken => "Pairing code " + string.Join(" ", Code.ToCharArray());
        public Visibility CodeVisibility => Code.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        public string DownloadUrl { get; init; } = "";
        public System.Windows.Media.Imaging.BitmapSource? DownloadQr { get; init; }
        public Visibility DownloadVisibility => DownloadQr is null ? Visibility.Collapsed : Visibility.Visible;
        public Visibility CancelVisibility => CanCancel ? Visibility.Visible : Visibility.Collapsed;
        /// <summary>A claimed, expired or refused app is finished; it can be cleared from the list.</summary>
        public Visibility RemoveVisibility => CanCancel ? Visibility.Collapsed : Visibility.Visible;
        public Visibility ShowVisibility => HasFile ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Recently claimed or expired apps listed under the waiting ones, so "which phone used which file"
    /// stays answerable without the list growing forever.</summary>
    private const int ShownFinishedApps = 3;

    /// <summary>How long a finished app stays listed. Before this they stayed until three newer ones pushed them off,
    /// which for most people meant forever.</summary>
    internal static readonly TimeSpan FinishedAppsShownFor = TimeSpan.FromDays(1);

    /// <summary>When an app stopped being usable: claimed, refused, or expired.</summary>
    internal static DateTimeOffset FinishedAt(PhoneEnrolment e) =>
        e.UsedAt ?? (e.Refused ? e.RequestedAt ?? e.IssuedAt : e.ExpiresAt);

    internal static bool ShowsFinished(PhoneEnrolment e, DateTimeOffset now) =>
        !e.Pending && !e.Dismissed && now - FinishedAt(e) < FinishedAppsShownFor;

    private void RefreshApk()
    {
        RefreshLanShare();
        var server = PhoneRelay.Instance.Settings?.IsComplete == true;
        BuildApkButton.IsEnabled = PhoneApkBuilder.TemplateAvailable && server;
        if (!PhoneApkBuilder.TemplateAvailable)
        {
            ApkList.ItemsSource = null;
            BuildApkButton.Content = "Generate the app";
            ApkHintText.Text = "This build of VibeCode does not include the phone app, so there is nothing to generate.";
            return;
        }

        var enrolments = _bridge.Enrolments.Where(e => e.ApkPath.Length > 0).ToList();
        var shown = enrolments.Where(e => e.Pending)
            .Concat(enrolments.Where(e => ShowsFinished(e, DateTimeOffset.UtcNow)).Take(ShownFinishedApps))
            .Select(e => WithLanShare(new ApkRow(e.Id, e.ApkPath, ApkState(e),
                (System.Windows.Media.Brush)FindResource(e.Pending ? "Amber" : "Faint"),
                e.Pending, File.Exists(e.ApkPath)) { Code = e.AwaitingApproval ? e.RequestCode : "" }))
            .ToList();
        ApkList.ItemsSource = shown;
        BuildApkButton.Content = shown.Count > 0 || _bridge.Devices.Count > 0 ? "Generate an app for another phone" : "Generate the app";
        ApkHintText.Text = _lanShare.Running
            ? "Scan an app's QR code with your phone camera, download the APK, then open it to install. Keep both devices on the same Wi-Fi. Each app sets up one phone; keep its link private until it connects. LAN downloads use HTTP."
            : shown.Count > 0 || _bridge.Devices.Count > 0
            ? "Copy a file to the phone it is for and open it there. Each file sets up exactly one phone, so make one per "
              + "phone — every phone you pair keeps working alongside the others."
            : "Copy the file to your phone and open it. Android will ask you to allow installing from this source — that "
              + "is expected for an app that did not come from the Play Store.";
        ApkHintText.Foreground = (System.Windows.Media.Brush)FindResource(_lanShare.Running ? "Muted" : "Faint");
        if (!server)
        {
            // An app always comes in through the server, so there is nothing useful to build until one is connected.
            ApkHintText.Text = "Connect your server above first: the app reaches this PC only through it.";
            ApkHintText.Foreground = (System.Windows.Media.Brush)FindResource("Amber");
        }
    }

    // ---------------- developer ----------------

    private void OnAutoUpdateChanged(object sender, RoutedEventArgs e)
    {
        PhoneAppUpdates.Enabled = AutoUpdateToggle.IsChecked == true;
        RefreshAutoUpdate();
    }

    private void RefreshAutoUpdate() =>
        AutoUpdateStatus.Text = PhoneAppUpdates.Describe(_bridge.Devices.ToList());

    /// <summary>The distinction that matters: an app nobody has installed yet is a live credential sitting in a file,
    /// and one that has been claimed is inert. Say which.</summary>
    private static string ApkState(PhoneEnrolment enrolment) => enrolment.Pending
        ? !enrolment.Approval
            ? $"Not set up yet. Expires {enrolment.ExpiresAt.ToLocalTime():g}. The FIRST phone to open it claims it. "
              + "Until then, treat the file like a key."
            : enrolment.AwaitingApproval
                ? $"\"{enrolment.RequestName}\" opened it and is asking to connect. Allow it only if that phone shows this code."
                : enrolment.Approved
                    ? $"Allowed. \"{enrolment.RequestName}\" finishes connecting the next time it checks in."
                    : $"Not set up yet. Expires {enrolment.ExpiresAt.ToLocalTime():g}. Install it and open it - nothing is "
                      + "typed on the phone. This PC then asks you to allow it."
        : enrolment.UsedAt is null
            ? enrolment.Refused
                ? $"Refused \"{enrolment.RequestName}\" on this PC. This file can no longer set up a phone."
                : "This enrollment has expired. Generate a new app on this PC."
        : $"Claimed by \"{enrolment.DeviceName}\" on {enrolment.UsedAt:g}. That is the only phone this file will ever "
          + "work on — anyone else who opens it is refused, even with the file in hand.";

    private void OnBuildApk(object sender, RoutedEventArgs e)
    {
        try
        {
            Mouse.OverrideCursor = Cursors.Wait;
            var path = PhoneApkBuilder.Build();
            Refresh();
            if (_lanShare.Running) ShowApkQr(path);
            else Reveal(path);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Phone", MessageBoxButton.OK, MessageBoxImage.Warning);
            CrashLog.Note("PhoneBridge", $"APK generation failed - {ex}");
        }
        finally
        {
            Mouse.OverrideCursor = null;
        }
    }

    private void OnShowApk(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ApkRow row } && File.Exists(row.Path)) Reveal(row.Path);
    }

    private void OnRevokeApk(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ApkRow row }) return;
        var answer = MessageBox.Show(this,
            $"Cancel {System.IO.Path.GetFileName(row.Path)}? The file stays on disk but can no longer set up a phone. "
            + "Other generated apps and paired phones are not affected.",
            "Phone", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.OK) return;
        _bridge.RevokeEnrolment(row.Id);
        Refresh();
    }

    private void OnForgetApk(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ApkRow row }) return;
        _bridge.ForgetEnrolment(row.Id);
        Refresh();
    }

    private static void Reveal(string path)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe",
                $"/select,\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            CrashLog.Note("PhoneBridge", $"could not reveal the generated APK - {ex.Message}");
        }
    }

    private void OnTogglePower(object sender, RoutedEventArgs e)
    {
        if (_bridge.Running) _bridge.Stop();
        else _bridge.Start();
        Refresh();
    }

    private void OnRevoke(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: PhoneDevice device }) return;
        var answer = MessageBox.Show(this,
            $"Revoke \"{device.Name}\"? It loses access immediately and has to pair again to get it back.",
            "Phone", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.OK) return;
        _bridge.Revoke(device);
        Refresh();
    }

    private void OnReset(object sender, RoutedEventArgs e)
    {
        var answer = MessageBox.Show(this,
            "This throws away the security key this PC identifies itself with and unpairs every phone. "
            + "Each one will have to pair again from scratch.\r\n\r\nContinue?",
            "Phone", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.OK) return;
        _bridge.ResetEverything();
        Refresh();
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
