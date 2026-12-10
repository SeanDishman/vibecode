using System.Globalization;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace VibeCode.Services;

/// <summary>
/// Turns a <c>visualize</c> fragment into a page VibeCode can show. The fragment is not a document: OpenAI's host wraps
/// it in a sandboxed frame that brings the stylesheet, tooltips, icons, widget state and content sizing. The plugin ships
/// that same wrapper as <c>scripts/render.py</c>; this is its document builder (<c>_render_document</c>, plugin 1.0.89)
/// in C#, reading the plugin's own assets at run time so a plugin update brings its new styles and runtime with it, and
/// so no Python is needed. The fragment's script runs only inside the sandboxed frame, under the plugin's CSP.
/// </summary>
public static class VisualizationRenderer
{
    private const string FragmentPlaceholder = "<!--__INLINE_VISUALIZATION_FRAGMENT__-->";
    private const long MaxFragmentBytes = 1_000_000;
    private const string ComponentSource = "https://persistent.oaistatic.com/plugins/visualize/";

    private static readonly string ResourceSources = string.Join(" ",
        "blob:", "data:", "https://cdnjs.cloudflare.com", "https://cdn.jsdelivr.net", "https://esm.sh",
        "https://fonts.bunny.net", "https://fonts.googleapis.com", "https://fonts.gstatic.com", "https://unpkg.com");

    internal static readonly string FrameCsp = string.Join("; ",
        "default-src 'none'",
        $"script-src 'unsafe-inline' 'unsafe-eval' 'wasm-unsafe-eval' {ResourceSources} {ComponentSource}",
        $"style-src 'unsafe-inline' {ResourceSources} {ComponentSource}charts/",
        $"img-src {ResourceSources}",
        $"font-src {ResourceSources}",
        $"media-src {ResourceSources}",
        "worker-src blob:",
        "connect-src blob: data:",
        "frame-src 'none'",
        "object-src 'none'",
        "base-uri 'none'",
        "form-action 'none'");

    /// <summary>A srcdoc frame inherits the shell's CSP, so the shell must permit what the stricter frame may load.</summary>
    internal static readonly string ShellCsp = FrameCsp.Replace("frame-src 'none'", "frame-src 'self'");

    private static readonly Regex CalendarEntry = new(
        @"https://persistent\.oaistatic\.com/plugins/visualize/widgets/[^/?#]+/(?:calendar|element)\.js",
        RegexOptions.Compiled);

    /// <summary>Where rendered pages and the viewer's browser profile live.</summary>
    public static string CacheDirectory => Path.Combine(AppSettings.Dir, "visualizations");

    /// <summary>Overridable for tests: the folders that may hold Codex plugin caches.</summary>
    internal static Func<IEnumerable<string>> PluginCacheRoots { get; set; } = DefaultPluginCacheRoots;

    public static string DefaultTitle(string path)
    {
        var words = Path.GetFileNameWithoutExtension(path).Replace('-', ' ').Replace('_', ' ')
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(word => char.ToUpper(word[0], CultureInfo.InvariantCulture) + word[1..].ToLowerInvariant());
        var title = string.Join(" ", words);
        return title.Length > 0 ? title : "Visualization";
    }

    /// <summary>Write the page for this fragment and return its path, or null with the reason it cannot be shown.</summary>
    public static string? Render(VisualizationReference reference, out string? error)
    {
        error = null;
        string fragment;
        try
        {
            var file = new FileInfo(reference.Path);
            if (!file.Exists) { error = $"The visualization file is gone: {reference.Path}"; return null; }
            if (file.Length > MaxFragmentBytes) { error = "The visualization is larger than the 1 MB the skill allows."; return null; }
            fragment = File.ReadAllText(file.FullName, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            error = $"The visualization could not be read: {ex.Message}";
            return null;
        }

        var html = BuildDocument(fragment, reference.Title, FindSkillDirectory());
        try
        {
            Directory.CreateDirectory(CacheDirectory);
            var output = Path.Combine(CacheDirectory, PageName(reference.Path));
            File.WriteAllText(output, html, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return output;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = $"The visualization page could not be written: {ex.Message}";
            return null;
        }
    }

    /// <summary>The page for a fragment. With the plugin's assets it matches render.py; without them (plugin removed)
    /// the fragment still runs in the same sandboxed frame, just without the plugin's styles and helpers. A model that
    /// wrote a whole document instead of a fragment gets that document as the frame.</summary>
    internal static string BuildDocument(string fragment, string title, string? skillDirectory)
    {
        var documentTitle = WebUtility.HtmlEncode(title);
        string frameHtml;
        string shell = "";
        if (IsCompleteDocument(fragment) || skillDirectory is null)
        {
            frameHtml = IsCompleteDocument(fragment)
                ? fragment
                : $"<!doctype html>\n<html lang=\"en\">\n<head>\n<meta charset=\"utf-8\">\n" +
                  $"<meta http-equiv=\"Content-Security-Policy\" content=\"{FrameCsp}\">\n<title>{documentTitle}</title>\n" +
                  "</head>\n<body>\n" + fragment + "\n</body>\n</html>\n";
        }
        else
        {
            var assets = Path.Combine(skillDirectory, "assets");
            var stylesheet = File.ReadAllText(Path.Combine(assets, "visualize.css"), Encoding.UTF8);
            var innerKit = File.ReadAllText(Path.Combine(assets, "visualize.html"), Encoding.UTF8);
            var hostBridge = ScriptText(File.ReadAllText(Path.Combine(assets, "standalone-host-bridge.js"), Encoding.UTF8));
            shell = ScriptText(File.ReadAllText(Path.Combine(assets, "standalone-shell.js"), Encoding.UTF8));
            var calendar = CalendarEntry.IsMatch(fragment) && File.Exists(Path.Combine(assets, "calendar.js"))
                ? "<script>" + ScriptText(File.ReadAllText(Path.Combine(assets, "calendar.js"), Encoding.UTF8)) + "</script>"
                : "";
            var innerHtml = innerKit.Replace(FragmentPlaceholder, calendar + fragment);
            frameHtml = $$"""
                <!doctype html>
                <html lang="en" data-visualize-standalone>
                <head>
                <meta charset="utf-8">
                <meta name="viewport" content="width=device-width, initial-scale=1">
                <meta name="referrer" content="no-referrer">
                <meta http-equiv="Content-Security-Policy" content="{{FrameCsp}}">
                <title>{{documentTitle}}</title>
                <style>{{stylesheet}}
                html>body{padding:0}</style>
                </head>
                <body>
                <script type="application/json" id="codex-visualization-widget-state">__CODEX_VISUALIZATION_WIDGET_STATE__</script>
                <script>{{hostBridge}}</script>
                {{innerHtml}}
                </body>
                </html>

                """;
        }

        // The plugin's shell copies data-srcdoc into the frame and sizes it; without that script the frame takes srcdoc.
        var frameSource = shell.Length > 0 ? "data-srcdoc" : "srcdoc";
        var shellScript = shell.Length > 0 ? "<script>" + shell + "</script>" : "";
        return $$"""
            <!doctype html>
            <html lang="en" data-visualize-standalone>
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <meta name="referrer" content="no-referrer">
            <meta http-equiv="Content-Security-Policy" content="{{ShellCsp}}">
            <title>{{documentTitle}}</title>
            <style>:root{color-scheme:light dark;background:light-dark(rgb(255 255 255), rgb(24 24 24))}html,body{margin:0}body{box-sizing:border-box;padding:1rem;background:inherit}iframe{display:block;width:100%;height:calc(100vh - 2rem);margin:0 auto;border:0}</style>
            </head>
            <body>
            <iframe id="codex-visualization" sandbox="allow-scripts" referrerpolicy="no-referrer" title="{{documentTitle}}" {{frameSource}}="{{WebUtility.HtmlEncode(frameHtml)}}"></iframe>
            {{shellScript}}
            </body>
            </html>

            """;
    }

    /// <summary>The newest installed copy of the plugin's skill, or null when none is installed.</summary>
    public static string? FindSkillDirectory()
    {
        var candidates = new List<(Version Version, DateTime Written, string Directory)>();
        foreach (var root in PluginCacheRoots())
        {
            try
            {
                if (!Directory.Exists(root)) continue;
                // <cache>/<marketplace>/visualize/<version>/skills/visualize
                foreach (var marketplace in Directory.EnumerateDirectories(root))
                {
                    var plugin = Path.Combine(marketplace, "visualize");
                    if (!Directory.Exists(plugin)) continue;
                    foreach (var versionDirectory in Directory.EnumerateDirectories(plugin))
                    {
                        var skill = Path.Combine(versionDirectory, "skills", "visualize");
                        if (!File.Exists(Path.Combine(skill, "assets", "visualize.html"))) continue;
                        var version = Version.TryParse(Path.GetFileName(versionDirectory), out var parsed) ? parsed : new Version();
                        candidates.Add((version, Directory.GetLastWriteTimeUtc(versionDirectory), skill));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return candidates.OrderByDescending(c => c.Version).ThenByDescending(c => c.Written)
            .Select(c => c.Directory).FirstOrDefault();
    }

    private static IEnumerable<string> DefaultPluginCacheRoots()
    {
        if (Environment.GetEnvironmentVariable("CODEX_HOME") is { Length: > 0 } codexHome)
            yield return Path.Combine(codexHome, "plugins", "cache");
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex", "plugins", "cache");
        // Each VibeCode Codex login has a home of its own; a plugin installed there counts too.
        var accounts = Path.Combine(AppSettings.Dir, "codex-accounts");
        string[] homes;
        try { homes = Directory.Exists(accounts) ? Directory.GetDirectories(accounts) : []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { homes = []; }
        foreach (var home in homes) yield return Path.Combine(home, "home", "plugins", "cache");
    }

    private static bool IsCompleteDocument(string fragment)
    {
        var start = fragment.TrimStart();
        return start.StartsWith("<!doctype", StringComparison.OrdinalIgnoreCase)
            || start.StartsWith("<html", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Text going inside a script element must not close it early.</summary>
    private static string ScriptText(string source) => source.Replace("</script", "<\\/script");

    /// <summary>One page per fragment, so reopening after the model edits it shows the new version in place.</summary>
    private static string PageName(string fragmentPath)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(fragmentPath).ToLowerInvariant()));
        return Convert.ToHexString(hash, 0, 8).ToLowerInvariant() + ".html";
    }
}
