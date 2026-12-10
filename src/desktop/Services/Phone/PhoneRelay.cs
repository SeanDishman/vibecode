using System.ComponentModel;
using System.IO;
using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace VibeCode.Services;

/// <summary>What this PC knows about the user's relay server. Lives in phone-bridge/relay.json.</summary>
public sealed class PhoneRelaySettings
{
    public string Host { get; set; } = "";
    public int Port { get; set; } = 22;
    public string User { get; set; } = "";
    /// <summary>Host key algorithm and base64 blob the user confirmed. Every later connection must present it.</summary>
    public string HostKeyName { get; set; } = "";
    public string HostKey { get; set; } = "";
    public string HostKeyFingerprint { get; set; } = "";
    /// <summary>Port on the server's loopback that is forwarded to this PC's phone bridge.</summary>
    public int RemotePort { get; set; } = 47830;
    /// <summary>This PC's SSH key (PKCS#8 PEM), sealed with DPAPI to the current Windows user.</summary>
    public string DesktopKeySealed { get; set; } = "";
    public DateTimeOffset ConfiguredAt { get; set; }

    public bool IsComplete => Host.Length > 0 && User.Length > 0 && HostKey.Length > 0 && DesktopKeySealed.Length > 0;
}

/// <summary>A server's SSH host key as shown to the user for confirmation, before any password is sent.</summary>
public sealed record RelayHostKey(string Name, string Base64, string Fingerprint);

/// <summary>
/// Lets the phone reach this PC from anywhere through the user's own server, with nothing to run there but sshd.
///
/// This PC keeps one outbound SSH connection to the server and asks it to forward its loopback port
/// <see cref="PhoneRelaySettings.RemotePort"/> back here, to the phone bridge. Each generated phone app carries its own
/// SSH key, which the server's authorized_keys pins to "open a channel to that one loopback port, nothing else" - no
/// shell, no other destination, no listening. So the server only ever carries bytes it cannot read: inside the SSH
/// channel the phone still speaks pinned TLS to this PC, and every request inside that is AES-256-GCM and signed by
/// the phone's own key. A stolen server, or a stolen phone key, reaches a door that still needs the phone.
///
/// The password the user types at setup installs this PC's key and is then forgotten; it is never stored.
/// </summary>
public sealed class PhoneRelay : INotifyPropertyChanged
{
    public static PhoneRelay Instance { get; } = new();

    public const int DefaultRemotePort = 47830;
    private static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(15);
    private static string SettingsPath => Path.Combine(PhoneBridgeStore.Dir, "relay.json");
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly object _gate = new();
    private CancellationTokenSource? _loop;
    private PhoneRelaySettings? _settings;
    private string _status = "";
    private bool _connected;

    public event PropertyChangedEventHandler? PropertyChanged;

    private PhoneRelay() => _settings = Load();

    public PhoneRelaySettings? Settings { get { lock (_gate) return _settings; } }
    public bool IsConfigured => Settings?.IsComplete == true;
    public bool Connected { get => _connected; private set { if (_connected != value) { _connected = value; Raise(); } } }
    public string Status { get => _status; private set { if (_status != value) { _status = value; Raise(); } } }

    // ---------------- setup ----------------

    /// <summary>Connects just far enough to read the server's host key, so the user can check it before typing a
    /// password into anything. Nothing is authenticated and nothing is sent.</summary>
    public static Task<RelayHostKey> ProbeHostKeyAsync(string host, int port, CancellationToken cancel = default) => Task.Run(() =>
    {
        RelayHostKey? seen = null;
        using var client = new SshClient(new ConnectionInfo(host, port, "probe", new NoneAuthenticationMethod("probe"))
            { Timeout = TimeSpan.FromSeconds(15) });
        client.HostKeyReceived += (_, e) =>
        {
            seen = new RelayHostKey(e.HostKeyName, Convert.ToBase64String(e.HostKey), "SHA256:" + e.FingerPrintSHA256);
            e.CanTrust = false;   // stop here: the user has not agreed to this key yet
        };
        try { client.Connect(); }
        catch (Exception) when (seen is not null) { /* refused on purpose after reading the key */ }
        return seen ?? throw new IOException($"{host}:{port} did not offer an SSH host key.");
    }, cancel);

    /// <summary>
    /// One-time setup with the server's SSH password: installs this PC's key in the login's authorized_keys, finds a
    /// free loopback port the server will forward, checks forwarding really works, saves everything except the
    /// password, and starts the relay.
    /// </summary>
    public Task SetUpAsync(string host, int port, string user, string password, RelayHostKey confirmed,
        IProgress<string>? progress = null, CancellationToken cancel = default, string? keyFile = null) => Task.Run(() =>
    {
        progress?.Report("Signing in to the server");
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pem = key.ExportPkcs8PrivateKeyPem();
        var tag = "vibecode-desktop:" + SafeTag(Environment.MachineName);
        var publicLine = OpenSshPublicKey(key) + " " + tag;

        using (var admin = Connect(host, port, user, confirmed, AdminLogin(user, password, keyFile)))
        {
            progress?.Report("Installing this PC's key");
            // Replaces this PC's key from an earlier setup rather than piling up a new line every time.
            Run(admin, "umask 077; mkdir -p ~/.ssh && chmod 700 ~/.ssh && f=~/.ssh/authorized_keys && touch \"$f\""
                       + $" && grep -v ' {tag}$' \"$f\" > \"$f.vc\"; printf '%s\\n' '{publicLine}' >> \"$f.vc\""
                       + " && mv \"$f.vc\" \"$f\" && chmod 600 \"$f\"");
        }

        progress?.Report("Checking the server forwards connections");
        var settings = new PhoneRelaySettings
        {
            Host = host, Port = port, User = user,
            HostKeyName = confirmed.Name, HostKey = confirmed.Base64, HostKeyFingerprint = confirmed.Fingerprint,
            DesktopKeySealed = Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(pem), null,
                DataProtectionScope.CurrentUser)),
            ConfiguredAt = DateTimeOffset.UtcNow,
        };
        using (var client = ConnectWithKey(settings))
        {
            // The key just installed must work on its own, and some port in our range must be forwardable: a
            // server with AllowTcpForwarding off fails here, at setup, instead of silently at 2am.
            Exception? last = null;
            for (var candidate = DefaultRemotePort; candidate < DefaultRemotePort + 10; candidate++)
            {
                var probe = new ForwardedPortRemote(IPAddress.Loopback, (uint)candidate, IPAddress.Loopback, 9);
                client.AddForwardedPort(probe);
                try { probe.Start(); probe.Stop(); settings.RemotePort = candidate; last = null; break; }
                catch (Exception ex) { last = ex; }
                finally { client.RemoveForwardedPort(probe); }
            }
            if (last is not null)
                throw new IOException("The server would not forward a port back to this PC. Make sure its sshd has "
                                      + "'AllowTcpForwarding yes' (the default) and try again.", last);
        }

        lock (_gate)
        {
            Save(settings);
            _settings = settings;
        }
        Raise(nameof(Settings));
        Raise(nameof(IsConfigured));
        progress?.Report("Relay ready");
        if (PhoneBridgeService.Instance.Running) Start();
    }, cancel);

    /// <summary>Stops the tunnel and forgets the relay. Apps built for this relay lose their route to the PC.</summary>
    public void Forget()
    {
        Stop();
        lock (_gate)
        {
            _settings = null;
            try { File.Delete(SettingsPath); } catch (IOException) { /* gone already */ }
        }
        Status = "";
        Raise(nameof(Settings));
        Raise(nameof(IsConfigured));
    }

    // ---------------- the tunnel ----------------

    public void BridgeStarted() { if (IsConfigured) Start(); }
    public void BridgeStopped() => Stop();

    public void Start()
    {
        lock (_gate)
        {
            if (_loop is not null || _settings?.IsComplete != true) return;
            _loop = new CancellationTokenSource();
            var token = _loop.Token;
            _ = Task.Run(() => RunAsync(token));
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            _loop?.Cancel();
            _loop = null;
        }
        Connected = false;
        Status = IsConfigured ? "Relay off" : "";
    }

    private async Task RunAsync(CancellationToken cancel)
    {
        var backoff = TimeSpan.FromSeconds(2);
        while (!cancel.IsCancellationRequested)
        {
            var settings = Settings;
            if (settings?.IsComplete != true) return;
            var bridgePort = PhoneBridgeService.Instance.Port;
            try
            {
                Status = $"Connecting to {settings.Host}…";
                using var client = ConnectWithKey(settings);
                client.KeepAliveInterval = KeepAlive;
                var dropped = new TaskCompletionSource();
                client.ErrorOccurred += (_, _) => dropped.TrySetResult();
                var forward = new ForwardedPortRemote(IPAddress.Loopback, (uint)settings.RemotePort, IPAddress.Loopback, (uint)bridgePort);
                forward.Exception += (_, e) => CrashLog.Note("PhoneRelay", $"forwarded connection failed - {e.Exception.Message}");
                client.AddForwardedPort(forward);
                forward.Start();
                Connected = true;
                Status = $"Connected through {settings.Host}";
                backoff = TimeSpan.FromSeconds(2);
                while (!cancel.IsCancellationRequested && client.IsConnected && !dropped.Task.IsCompleted
                       && PhoneBridgeService.Instance.Port == bridgePort)
                    await Task.WhenAny(dropped.Task, Task.Delay(TimeSpan.FromSeconds(2), cancel)).ConfigureAwait(false);
                try { forward.Stop(); } catch { /* the connection is already gone */ }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                CrashLog.Note("PhoneRelay", $"relay connection failed - {ex.Message}");
                Status = ex is SshAuthenticationException
                    ? $"{settings.Host} no longer accepts this PC's key. Set the relay up again."
                    : $"Can't reach {settings.Host} - retrying ({ex.Message})";
            }
            Connected = false;
            if (cancel.IsCancellationRequested) break;
            try { await Task.Delay(backoff, cancel).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
            backoff = TimeSpan.FromSeconds(Math.Min(60, backoff.TotalSeconds * 2));
        }
        Connected = false;
    }

    // ---------------- phone keys ----------------

    /// <summary>
    /// Authorizes one phone app's tunnel key on the server, pinned to the relay port and nothing else. The tag (the
    /// key's comment) is how the same line is found again to remove it.
    /// </summary>
    public void AuthorizePhoneKey(string openSshPublicKey, string tag)
    {
        var settings = Settings ?? throw new InvalidOperationException("No relay server is set up.");
        if (!IsSafeKey(openSshPublicKey) || !IsSafeTag(tag)) throw new ArgumentException("bad key or tag");
        var line = $"restrict,port-forwarding,permitopen=\"127.0.0.1:{settings.RemotePort}\",permitlisten=\"127.0.0.1:1\","
                   + $"command=\"/bin/false\" {openSshPublicKey} {tag}";
        using var client = ConnectWithKey(settings);
        Run(client, $"umask 077; f=~/.ssh/authorized_keys; touch \"$f\" && grep -v ' {tag}$' \"$f\" > \"$f.vc\";"
                    + $" printf '%s\\n' '{line.Replace("'", "'\\''")}' >> \"$f.vc\" && mv \"$f.vc\" \"$f\"");
    }

    /// <summary>Removes a phone app's tunnel key. Best effort: an unreachable server is retried by the caller later.</summary>
    public void RemovePhoneKey(string tag)
    {
        var settings = Settings;
        if (settings?.IsComplete != true || !IsSafeTag(tag)) return;
        using var client = ConnectWithKey(settings);
        Run(client, $"f=~/.ssh/authorized_keys; [ -f \"$f\" ] || exit 0; grep -v ' {tag}$' \"$f\" > \"$f.vc\"; mv \"$f.vc\" \"$f\"; chmod 600 \"$f\"");
    }

    /// <summary>How the one-time setup signs in: the SSH password, or a private key file the user already logs in with
    /// (a deploy key, ~/.ssh/...). With a key file, a password is that key's passphrase. The key is read here on this
    /// PC and only used to sign the login; it is never sent or stored.</summary>
    public static AuthenticationMethod AdminLogin(string user, string password, string? keyFile)
    {
        if (string.IsNullOrWhiteSpace(keyFile)) return new PasswordAuthenticationMethod(user, password);
        var name = Path.GetFileName(keyFile);
        if (!File.Exists(keyFile)) throw new IOException($"The key file {keyFile} does not exist on this PC.");
        try
        {
            var key = string.IsNullOrEmpty(password) ? new PrivateKeyFile(keyFile) : new PrivateKeyFile(keyFile, password);
            return new PrivateKeyAuthenticationMethod(user, key);
        }
        catch (SshPassPhraseNullOrEmptyException)
        {
            throw new IOException($"{name} is protected by a passphrase. Type it in the password box.");
        }
        catch (SshException ex)
        {
            throw new IOException($"{name} could not be used as an SSH key ({ex.Message}).", ex);
        }
    }

    /// <summary>Tests the supplied login against the server whose fingerprint the user confirmed.</summary>
    public static Task TestLoginAsync(string host, int port, string user, string password, string? keyFile,
        RelayHostKey pinned, CancellationToken cancel = default) => Task.Run(() =>
    {
        using var client = Connect(host, port, user, pinned, AdminLogin(user, password, keyFile));
    }, cancel);

    private static SshClient Connect(string host, int port, string user, RelayHostKey pinned, AuthenticationMethod auth)
    {
        var client = new SshClient(new ConnectionInfo(host, port, user, auth) { Timeout = TimeSpan.FromSeconds(20) });
        var mismatch = false;
        client.HostKeyReceived += (_, e) =>
        {
            e.CanTrust = e.HostKeyName == pinned.Name && Convert.ToBase64String(e.HostKey) == pinned.Base64;
            mismatch = !e.CanTrust;
        };
        try { client.Connect(); }
        catch (Exception ex) when (mismatch)
        {
            client.Dispose();
            throw new IOException($"{host} presented a different SSH host key than the one you confirmed. "
                                  + "If you reinstalled the server, set the relay up again; otherwise, someone may be "
                                  + "intercepting the connection.", ex);
        }
        catch { client.Dispose(); throw; }
        return client;
    }

    private static SshClient ConnectWithKey(PhoneRelaySettings s)
    {
        var pem = Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(s.DesktopKeySealed), null,
            DataProtectionScope.CurrentUser));
        using var keyStream = new MemoryStream(Encoding.UTF8.GetBytes(pem));
        var keyFile = new PrivateKeyFile(keyStream);
        return Connect(s.Host, s.Port, s.User, new RelayHostKey(s.HostKeyName, s.HostKey, s.HostKeyFingerprint),
            new PrivateKeyAuthenticationMethod(s.User, keyFile));
    }

    private static void Run(SshClient client, string command)
    {
        using var cmd = client.RunCommand(command);
        if (cmd.ExitStatus is not 0)
            throw new IOException($"The server refused a setup step: {(cmd.Error.Trim().Length > 0 ? cmd.Error.Trim() : "exit " + cmd.ExitStatus)}");
    }

    /// <summary>"ecdsa-sha2-nistp256 AAAA..." for a P-256 key, as authorized_keys and every SSH client expect.</summary>
    public static string OpenSshPublicKey(ECDsa key)
    {
        var p = key.ExportParameters(false);
        using var blob = new MemoryStream();
        void Str(byte[] b) { var len = BitConverter.GetBytes(b.Length); if (BitConverter.IsLittleEndian) Array.Reverse(len); blob.Write(len); blob.Write(b); }
        Str(Encoding.ASCII.GetBytes("ecdsa-sha2-nistp256"));
        Str(Encoding.ASCII.GetBytes("nistp256"));
        Str([0x04, .. p.Q.X!, .. p.Q.Y!]);
        return "ecdsa-sha2-nistp256 " + Convert.ToBase64String(blob.ToArray());
    }

    public static string SafeTag(string s)
    {
        var cleaned = new string(s.ToLowerInvariant().Where(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-').ToArray());
        return cleaned.Length == 0 ? "pc" : cleaned[..Math.Min(32, cleaned.Length)];
    }

    private static bool IsSafeTag(string tag) =>
        tag.Length is > 0 and <= 80 && tag.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or ':');

    private static bool IsSafeKey(string key) =>
        key.StartsWith("ecdsa-sha2-nistp256 ", StringComparison.Ordinal)
        && key[20..].All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '/' or '=');

    private static PhoneRelaySettings? Load()
    {
        try { return File.Exists(SettingsPath) ? JsonSerializer.Deserialize<PhoneRelaySettings>(File.ReadAllText(SettingsPath), Json) : null; }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    private static void Save(PhoneRelaySettings settings)
    {
        Directory.CreateDirectory(PhoneBridgeStore.Dir);
        var tmp = SettingsPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(settings, Json));
        File.Move(tmp, SettingsPath, overwrite: true);
    }

    private void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
