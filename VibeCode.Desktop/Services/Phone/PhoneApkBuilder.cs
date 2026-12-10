using System.IO;
using System.Reflection;
using System.Text.Json.Nodes;

namespace VibeCode.Services;

/// <summary>
/// Builds the "install this on your phone" APK.
///
/// The flow this exists to support: the user turns phone access on, and instead of being told to type a
/// six-digit code into an app they have to find first, they get a file. That file already knows this machine's
/// address and certificate, and carries a one-shot secret it trades for a real credential the first time it
/// runs. After that the secret is dead and the app is bound to this PC by a pinned certificate it can never be
/// talked out of.
/// </summary>
public static class PhoneApkBuilder
{
    private const string TemplateResource = "VibeCode.Assets.vibecode-mobile.apk";

    /// <summary>False on a build that did not ship the mobile APK, so the UI can say so instead of failing.</summary>
    public static bool TemplateAvailable =>
        typeof(PhoneApkBuilder).Assembly.GetManifestResourceNames().Contains(TemplateResource);

    /// <summary>Phones reach this PC only through the user's relay server: the bridge listens on loopback, where the
    /// server's tunnel arrives, so an app without the server could never connect. Tests that build Wi-Fi-only apps
    /// against a loopback bridge turn this off.</summary>
    internal static bool RequireRelay { get; set; } = true;

    /// <summary>
    /// Mints a fresh enrolment and writes a signed, personalised APK for one more phone. Returns the path it was
    /// written to. Earlier APKs keep working: each carries its own single-use secret and its own file name.
    /// </summary>
    public static string Build()
    {
        if (!TemplateAvailable)
            throw new InvalidOperationException(
                "This build does not include the phone app. Build mobile/VibeCodeMobile and rebuild VibeCode.");

        // Before anything starts: an app without the server could never reach this PC.
        var relay = PhoneRelay.Instance.Settings;
        if (RequireRelay && relay?.IsComplete != true)
            throw new InvalidOperationException("Connect your server first: phone apps reach this PC only through it.");

        var bridge = PhoneBridgeService.Instance;
        if (!bridge.Running) bridge.Start();
        if (!bridge.Running)
            throw new InvalidOperationException($"Phone access could not start: {bridge.Error}");

        // The app's format still wants at least one address; through the relay it never dials one.
        var addresses = PhoneBridgeStore.LocalAddresses().Select(a => a.ToString()).ToList();
        if (addresses.Count == 0) addresses.Add(System.Net.IPAddress.Loopback.ToString());

        // With a relay server set up, this app gets its own SSH key, authorized on the server for the relay port only.
        // Done before the enrolment is issued, so an unreachable server never burns a secret.
        JsonObject? relayJson = null;
        string relayKey = "", relayTag = "";
        if (relay?.IsComplete == true)
        {
            using var tunnelKey = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
            relayTag = "vibecode-phone:" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();
            try { PhoneRelay.Instance.AuthorizePhoneKey(PhoneRelay.OpenSshPublicKey(tunnelKey), relayTag); }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Could not reach your relay server {relay.Host} to authorize the new "
                                                    + $"app ({ex.Message}). Check the server is up, then try again.", ex);
            }
            relayKey = Convert.ToBase64String(tunnelKey.ExportPkcs8PrivateKey());
            relayJson = new JsonObject
            {
                ["host"] = relay.Host,
                ["port"] = relay.Port,
                ["user"] = relay.User,
                ["hostKeyName"] = relay.HostKeyName,
                ["hostKey"] = relay.HostKey,
                ["remotePort"] = relay.RemotePort,
            };
        }

        // Issued last, so a failure above never burns a secret.
        var secret = bridge.IssueEnrolment(out var enrolmentId, relayTag);

        var hosts = new JsonArray();
        foreach (var address in addresses) hosts.Add(address);

        var payloadObject = new JsonObject
        {
            ["configured"] = true,
            // Every address this machine answers on, best guess first. A phone tries them in order, which is what
            // keeps the app working when the PC has both Wi-Fi and Ethernet, or when DHCP shuffles one of them.
            ["hosts"] = hosts,
            ["port"] = bridge.Port,
            ["fingerprint"] = bridge.Fingerprint,
            ["pcName"] = Environment.MachineName,
            ["secret"] = secret,
            // Nothing is typed on the phone. The first time it opens, it asks this PC, which shows "allow this phone?"
            // with a code the phone shows too.
            ["approval"] = true,
            ["issued"] = DateTimeOffset.UtcNow.ToString("O"),
            // Which phone app this was built from. The app reports it when it asks for an update.
            ["build"] = PhoneAppUpdates.TemplateBuild,
        };
        if (relayJson is not null)
        {
            payloadObject["relay"] = relayJson;
            payloadObject["relayKey"] = relayKey;
        }
        var payload = payloadObject.ToJsonString();

        var safeName = string.Concat(Environment.MachineName.Split(Path.GetInvalidFileNameChars()));
        // One file per phone: a shared name meant building the app for a second phone overwrote the first.
        var destination = Path.Combine(PhoneBridgeStore.ApkDir, $"VibeCode-{safeName}-{enrolmentId[..6]}.apk");
        Personalize(payload, destination);
        // Kept so this phone's updates can carry the same slot (Phone window > Developer). Not fatal if it fails:
        // the app works, it just cannot be updated in place.
        if (!PhoneBridgeStore.SaveAppConfig(enrolmentId, payload))
            CrashLog.Note("PhoneBridge", "the new app's slot was not kept, so it cannot auto-update");
        bridge.NoteEnrolmentApk(enrolmentId, destination);
        return destination;
    }

    /// <summary>Writes the template with this slot into <paramref name="destination"/>, signed with this PC's app key -
    /// the same key every time, which is what lets an update install over the app a phone already has.</summary>
    internal static void Personalize(string payload, string destination)
    {
        var template = ExtractTemplate();
        try
        {
            using var signer = ApkSigningIdentity.LoadOrCreate();
            ApkPersonalizer.Personalize(template, destination, payload, signer);
        }
        finally
        {
            try { File.Delete(template); } catch { /* temp file */ }
        }
    }

    /// <summary>The packaged template's bytes, for hashing (<see cref="PhoneAppUpdates.TemplateBuild"/>).</summary>
    internal static Stream? OpenTemplate() => typeof(PhoneApkBuilder).Assembly.GetManifestResourceStream(TemplateResource);

    private static string ExtractTemplate()
    {
        using var stream = typeof(PhoneApkBuilder).Assembly.GetManifestResourceStream(TemplateResource)
                           ?? throw new InvalidOperationException("the packaged phone app could not be read");
        var path = Path.Combine(Path.GetTempPath(), $"vibecode-template-{Guid.NewGuid():N}.apk");
        using var file = File.Create(path);
        stream.CopyTo(file);
        return path;
    }
}
