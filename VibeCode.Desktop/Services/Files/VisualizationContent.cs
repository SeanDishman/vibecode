using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace VibeCode.Services;

/// <summary>An inline visualization a reply pointed at: the HTML fragment Codex's <c>visualize</c> skill wrote, and
/// whether it asked for the wide surface.</summary>
public sealed record VisualizationReference(string Path, bool Wide)
{
    /// <summary>The name the skill's own renderer gives it: the file name, words capitalized.</summary>
    public string Title => VisualizationRenderer.DefaultTitle(Path);
}

/// <summary>
/// Finds the content references Codex's <c>visualize</c> skill ends a reply with. The skill writes an HTML fragment and
/// then a line <c>U+E200 visualize U+E202 {"path":...} U+E201</c>: private-use delimiters that OpenAI's own app swaps
/// for the live widget. Nothing in VibeCode knew them, so the reply showed three tofu boxes around raw JSON and no
/// visualization. The reference is lifted out of the rendered text and shown as a card that opens the fragment
/// (see <see cref="VisualizationRenderer"/>); <c>TextItem.Text</c> keeps the reply verbatim.
/// </summary>
public static class VisualizationContent
{
    private const string Start = "", Separator = "", End = "";
    private const string Opening = Start + "visualize" + Separator;

    private static readonly Regex Reference = new(
        Regex.Escape(Opening) + "(?<json>.*?)" + Regex.Escape(End), RegexOptions.Compiled | RegexOptions.Singleline);

    /// <summary>A reference still streaming in: the opening delimiters with no end yet.</summary>
    private static readonly Regex Unfinished = new(
        Regex.Escape(Opening) + "[^" + End + "]*$", RegexOptions.Compiled | RegexOptions.Singleline);

    public static bool Mentions(string? text) => text?.Contains(Opening, StringComparison.Ordinal) == true;

    /// <summary>The text without its visualization references, and the references in order. A reference whose JSON
    /// cannot be read, or that names no path, stays in the text: hiding it would lose what the model wrote.</summary>
    public static string Extract(string text, out IReadOnlyList<VisualizationReference> references)
    {
        if (!Mentions(text)) { references = []; return text; }
        var found = new List<VisualizationReference>();
        var stripped = Reference.Replace(text, match =>
        {
            if (Parse(match.Groups["json"].Value) is not { } reference) return match.Value;
            if (!found.Contains(reference)) found.Add(reference);
            return "";
        });
        references = found;
        return Tidy(stripped);
    }

    /// <summary>A streaming snapshot: also hides a reference that has started but not finished arriving.</summary>
    public static string ExtractStreaming(string text, out IReadOnlyList<VisualizationReference> references)
    {
        var stripped = Extract(text, out references);
        return Mentions(stripped) ? Tidy(Unfinished.Replace(stripped, "")) : stripped;
    }

    private static VisualizationReference? Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("path", out var pathElement)
                || pathElement.ValueKind != JsonValueKind.String
                || pathElement.GetString() is not { Length: > 0 } path)
                return null;
            var wide = root.TryGetProperty("mode", out var mode) && mode.ValueKind == JsonValueKind.String
                && string.Equals(mode.GetString(), "wide", StringComparison.OrdinalIgnoreCase);
            // The skill writes forward slashes; Windows APIs take either, but one spelling keeps duplicates apart.
            return new VisualizationReference(path.Replace('/', System.IO.Path.DirectorySeparatorChar), wide);
        }
        catch (JsonException) { return null; }
    }

    /// <summary>The reference sat on its own line; drop the blank lines it leaves at the end.</summary>
    private static string Tidy(string text) => text.TrimEnd();
}
