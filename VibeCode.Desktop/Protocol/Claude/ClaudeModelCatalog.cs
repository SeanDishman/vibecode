using System.Text.RegularExpressions;
using VibeCode.Services;

namespace VibeCode.Protocol;

/// <summary>Claude choices shared by the CLI adapter, offline picker, and bridge setup.</summary>
internal static class ClaudeModelCatalog
{
    public const string Opus = "claude-opus-5-5";
    public const string Sonnet = "claude-sonnet-5-5";
    public const string Fable = "claude-fable-5-2";
    public const string Haiku = "claude-haiku-5-5";
    /// <summary>Fable 5.2 is rejected by Claude Code before 2.1.290 ("version 2.1.290 or newer is required").
    /// Haiku 5.5's full 1M window wants 2.1.293; this floor is the Fable 5.2 cutoff. When no installed runtime
    /// meets it, the first candidate is kept, which can be older still.</summary>
    public static readonly Version MinimumCliVersion = new(2, 1, 290);

    internal sealed record Spec(string Id, string Name, string Description,
        IReadOnlyList<string> EffortLevels, bool Fast = false);

    private static readonly string[] AdaptiveEfforts = ["low", "medium", "high", "xhigh", "max"];

    // Anthropic's public lineup, verified 2026-11-09:
    // https://platform.claude.com/docs/en/models/overview
    // https://platform.claude.com/docs/en/models/fable-5-2/overview
    // https://code.claude.com/docs/en/model-config
    // Mythos 5.2 is verification-only: keep eligible live rows, but do not advertise it to every account.
    public static readonly IReadOnlyList<Spec> Models = new Spec[]
    {
        new(Opus, "Opus 5.5", "Latest Opus for complex coding and long-running agent work.", AdaptiveEfforts, true),
        new(Fable, "Fable 5.2", "Latest Fable for demanding reasoning and long-horizon agentic work.", AdaptiveEfforts, true),
        new(Sonnet, "Sonnet 5.5", "Latest Sonnet for everyday coding, balancing speed and capability.", AdaptiveEfforts),
        // Offered by request in place of Haiku 4.5, which an older CLI's "haiku" alias still resolves to.
        new(Haiku, "Haiku 5.5", "Latest Haiku, the fastest Claude for quick answers and high-volume tasks.", AdaptiveEfforts),
        // Retain the explicit choices older VibeCode builds offered.
        new("claude-fable-5-1", "Fable 5.1", "Previous Fable for demanding reasoning and long-running tasks.", AdaptiveEfforts),
        new("claude-opus-5", "Opus 5", "Previous Opus for complex coding and agent work.", AdaptiveEfforts, true),
        new("claude-opus-4-8", "Opus 4.8", "Earlier Opus for autonomous coding and knowledge work.", AdaptiveEfforts, true),
    };

    /// <summary>Models the picker leaves out even when Claude Code still lists them - either superseded, or kept off by
    /// request (Sonnet 4.6, Haiku 4.5 and the old non-.1 Fable 5). A chat already on one keeps running it; it just is not
    /// offered again.</summary>
    private static readonly string[] Unlisted =
        ["claude-sonnet-5", "claude-opus-4-7", "claude-opus-4-6", "claude-sonnet-4-6", "claude-haiku-4-5", "claude-fable-5"];

    public static bool IsUnlisted(string? id) => Unlisted.Contains(CanonicalId(id), StringComparer.Ordinal);

    /// <summary>
    /// The verification-only Mythos family, newest first. Each is the twin of the Fable with its version number, at the
    /// same price. Claude Code (2.1.322) lists Mythos 5.2 and 5.1 with a blank description, so these are what the model
    /// menus and the phone show for them, list price included (<see cref="ModelPricing.PriceNote"/>, the same table the
    /// cost estimates use).
    /// </summary>
    private static readonly Spec[] MythosFamily =
    [
        MythosSpec("claude-mythos-5-2", "5.2", fast: true),
        MythosSpec("claude-mythos-5-1", "5.1"),
        MythosSpec("claude-mythos-5", "5"),
    ];

    private static Spec MythosSpec(string id, string version, bool fast = false) => new(id, "Mythos " + version,
        $"Fable {version}'s twin for verified organizations ({ModelPricing.PriceNote(id)})", AdaptiveEfforts, fast);

    public static IEnumerable<Spec> ForAvailable(IEnumerable<string?> availableIds)
    {
        foreach (var model in Models) yield return model;
        // An existing Mythos row establishes that the provider offers this family. Upgrade that menu only.
        if (availableIds.Any(id => CanonicalId(id) is "mythos"
            || CanonicalId(id).StartsWith("claude-mythos-", StringComparison.Ordinal)))
            yield return MythosFamily[0];
    }

    private static readonly Regex SnapshotDate = new(@"-\d{8}$", RegexOptions.Compiled);

    public static string CanonicalId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return "";
        var value = id.Trim();
        var bracket = value.IndexOf('[');
        if (bracket >= 0) value = value[..bracket];
        return SnapshotDate.Replace(value, "").ToLowerInvariant();
    }

    public static Spec? Find(string? id) =>
        Models.FirstOrDefault(model => string.Equals(model.Id, CanonicalId(id), StringComparison.Ordinal));

    /// <summary>The listed model, or a Mythos version (which <see cref="Models"/> leaves out of every account's menu).</summary>
    private static Spec? FindAny(string? id) => Find(id)
        ?? MythosFamily.FirstOrDefault(model => string.Equals(model.Id, CanonicalId(id), StringComparison.Ordinal));

    /// <summary>The effort levels Claude Code offers for a model id. <see cref="Models"/> leaves the verification-only
    /// Mythos family out of every account's menu, but a Mythos row that does arrive (a gateway's catalog, say) is the
    /// same model as its Fable twin and takes the same levels. Empty for an id VibeCode does not know.</summary>
    public static IReadOnlyList<string> EffortLevelsFor(string? id) => FindAny(id)?.EffortLevels ?? [];

    /// <summary>VibeCode's own description of a Claude model, for a menu row that arrives without one (the Mythos rows),
    /// or null for an id VibeCode does not know.</summary>
    public static string? DescriptionFor(string? id) => FindAny(id)?.Description;

    public static Spec? ForAlias(string? alias) => Find(CanonicalId(alias) switch
    {
        "opus" => Opus,
        "sonnet" => Sonnet,
        "fable" => Fable,
        "haiku" => Haiku,
        _ => null,
    });
}
