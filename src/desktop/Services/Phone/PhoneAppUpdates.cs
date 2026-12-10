using System.IO;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace VibeCode.Services;

/// <summary>
/// Phone window > Developer > Auto-update the phone app.
///
/// When the phone app this VibeCode ships changes (a new <c>Assets\vibecode-mobile.apk</c>), each paired phone finds
/// out the next time it connects - through the relay server, like every other request - downloads its own copy and
/// installs it over itself. Its own copy, because a generated app reads its enrolment slot at every start: the update
/// is the new template with the very same slot (this PC's fingerprint, the relay server and the app's relay key),
/// signed with the same key as before, so Android accepts it as an update and the phone stays paired.
///
/// Only phones whose app was generated after slots were kept can update this way (<see cref="PhoneBridgeStore.LoadAppConfig"/>);
/// an older app has no update code anyway and has to be replaced by hand once.
/// </summary>
public static class PhoneAppUpdates
{
    /// <summary>Raw bytes per download step. Each response must be written within the bridge's 15-second deadline,
    /// through a phone's SSH tunnel, so the APK goes in pieces rather than in one response.</summary>
    public const int ChunkBytes = 512 * 1024;

    private static readonly object Gate = new();
    private static readonly Dictionary<string, string> Hashes = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Lazy<string> Build = new(ComputeTemplateBuild);

    public static bool Enabled
    {
        get => AppSettings.Current.PhoneAutoUpdate;
        set
        {
            if (AppSettings.Current.PhoneAutoUpdate == value) return;
            AppSettings.Current.PhoneAutoUpdate = value;
            AppSettings.Current.Save();
        }
    }

    /// <summary>Which phone app this VibeCode ships: the first 16 hex digits of the template's SHA-256, so any change to
    /// the APK is a new build. Empty when this VibeCode was built without the phone app.</summary>
    public static string TemplateBuild => Build.Value;

    private static string ComputeTemplateBuild()
    {
        using var template = PhoneApkBuilder.OpenTemplate();
        return template is null ? "" : Convert.ToHexString(SHA256.HashData(template))[..16].ToLowerInvariant();
    }

    /// <summary>The generated app a paired phone runs: recorded when it claimed the app, or for phones paired before
    /// that was recorded, the newest app it claimed.</summary>
    internal static string? AppIdFor(PhoneDevice device, IEnumerable<PhoneEnrolment> enrolments) =>
        device.AppId.Length > 0
            ? device.AppId
            : enrolments.Where(e => e.BoundDeviceId == device.Id).OrderByDescending(e => e.UsedAt).FirstOrDefault()?.Id;

    /// <summary>
    /// The answer to a phone's "is there a newer app?": always says whether auto-update is on and which build is current,
    /// and when this phone should update, the size and SHA-256 of the copy built for it.
    /// </summary>
    public static JsonObject Check(PhoneDevice device, string? phoneBuild, IReadOnlyList<PhoneEnrolment> enrolments)
    {
        phoneBuild = (phoneBuild ?? "").Trim().ToLowerInvariant();
        if (phoneBuild.Length is > 0 and <= 64) device.AppBuild = phoneBuild;
        var current = TemplateBuild;
        var answer = new JsonObject { ["enabled"] = Enabled, ["build"] = current, ["available"] = false };
        if (!Enabled || current.Length == 0 || phoneBuild == current) return answer;
        if (AppIdFor(device, enrolments) is not { } appId || PhoneBridgeStore.LoadAppConfig(appId) is null)
        {
            // Nothing to build it from: this phone's app predates kept slots. A new app from the Phone window fixes it.
            answer["reason"] = "generate a new app for this phone in the Phone window";
            return answer;
        }
        var path = EnsureUpdate(appId, out var sha256);
        answer["available"] = true;
        answer["size"] = new FileInfo(path).Length;
        answer["sha256"] = sha256;
        answer["chunk"] = ChunkBytes;
        return answer;
    }

    /// <summary>One piece of this phone's update, or null when there is no such update (switched off, a stale build,
    /// or an offset outside the file).</summary>
    public static JsonObject? Chunk(PhoneDevice device, string? build, long offset, IReadOnlyList<PhoneEnrolment> enrolments)
    {
        var current = TemplateBuild;
        if (!Enabled || current.Length == 0 || !string.Equals(build, current, StringComparison.OrdinalIgnoreCase)) return null;
        if (AppIdFor(device, enrolments) is not { } appId || PhoneBridgeStore.LoadAppConfig(appId) is null) return null;
        var path = EnsureUpdate(appId, out _);
        using var file = File.OpenRead(path);
        if (offset < 0 || offset >= file.Length) return null;
        file.Position = offset;
        var buffer = new byte[(int)Math.Min(ChunkBytes, file.Length - offset)];
        file.ReadExactly(buffer);
        return new JsonObject
        {
            ["offset"] = offset,
            ["size"] = file.Length,
            ["data"] = Convert.ToBase64String(buffer),
        };
    }

    /// <summary>This app's update APK for the current template, built once and reused for every piece of the download.
    /// Copies built from an older template are deleted.</summary>
    internal static string EnsureUpdate(string appId, out string sha256)
    {
        lock (Gate)
        {
            var build = TemplateBuild;
            var path = Path.Combine(PhoneBridgeStore.UpdateDir, $"{appId}-{build}.apk");
            if (!File.Exists(path))
            {
                var slot = PhoneBridgeStore.LoadAppConfig(appId)
                           ?? throw new InvalidOperationException("this phone's app slot is gone");
                var payload = JsonNode.Parse(slot)!.AsObject();
                payload["build"] = build;
                Directory.CreateDirectory(PhoneBridgeStore.UpdateDir);
                foreach (var stale in Directory.GetFiles(PhoneBridgeStore.UpdateDir, appId + "-*.apk")) File.Delete(stale);
                var temporary = path + ".tmp";
                PhoneApkBuilder.Personalize(payload.ToJsonString(), temporary);
                File.Move(temporary, path, overwrite: true);
                Hashes.Remove(path);
            }
            if (!Hashes.TryGetValue(path, out var known))
            {
                using var file = File.OpenRead(path);
                Hashes[path] = known = Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant();
            }
            sha256 = known;
            return path;
        }
    }

    /// <summary>The Developer section's status line.</summary>
    public static string Describe(IReadOnlyList<PhoneDevice> devices)
    {
        var build = TemplateBuild;
        if (build.Length == 0) return "This VibeCode was built without the phone app, so there is nothing to update to.";
        var current = devices.Count(d => d.AppBuild == build);
        var older = devices.Count(d => d.AppBuild.Length > 0 && d.AppBuild != build);
        var unknown = devices.Count - current - older;
        var parts = new List<string> { $"Phone app build {build[..8]}" };
        if (current > 0) parts.Add($"{current} up to date");
        if (older > 0) parts.Add(Enabled ? $"{older} updating the next time the app opens" : $"{older} on an older build");
        if (unknown > 0) parts.Add($"{unknown} not checked in yet");
        return string.Join(" · ", parts);
    }
}
