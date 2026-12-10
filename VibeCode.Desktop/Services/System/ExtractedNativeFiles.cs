using System.IO;
using Microsoft.Win32.SafeHandles;

namespace VibeCode.Services;

/// <summary>
/// Keeps the native DLLs this single-file exe unpacks from being deleted while VibeCode is running.
///
/// The .NET host unpacks every bundled native DLL to %TEMP%\.net\VibeCode\&lt;bundle id&gt; and puts back any that are
/// missing each time the exe starts. Windows Storage Sense ("Delete temporary files that my apps aren't using")
/// deletes temp files older than a week that no process holds open. A loaded DLL is held open, but VibeCode loads most
/// of these only on first use: whisper for dictation, onnxruntime for the Jarvis voice, WebView2Loader for the
/// browser, PenImc for pen input. On 2026-12-07 Storage Sense deleted all of them from under a VibeCode that had been
/// running since 2026-12-05 (unpacked 2026-11-29). Only the three WPF DLLs it had loaded survived, and the next
/// dictation failed with "Native Library not found in default paths".
///
/// So every unpacked file is opened here at startup, read-only and without delete sharing, and stays open until the
/// process exits: the protection a loaded DLL already has. Loading and reading the files still work; deleting or
/// replacing them is refused.
/// </summary>
internal static class ExtractedNativeFiles
{
    private static readonly object Gate = new();
    private static List<SafeFileHandle>? _held;

    /// <summary>Open every unpacked file and keep it open for the rest of the process. Later calls do nothing.
    /// Returns how many files are held: 0 when this is not a single-file exe, so there is nothing unpacked.</summary>
    public static int Hold()
    {
        lock (Gate)
        {
            if (_held is not null) return _held.Count;
            _held = new List<SafeFileHandle>();
            List<string> files;
            try
            {
                if (ExtractionDirectory() is not { } directory) return 0;
                files = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return 0; }
            foreach (var file in files)
            {
                try { _held.Add(File.OpenHandle(file, FileMode.Open, FileAccess.Read, FileShare.Read)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { /* gone or locked already: the host puts a missing file back at the next start */ }
            }
            return _held.Count;
        }
    }

    /// <summary>The folder the host unpacked this exe's native files to, or null when it is not a single-file exe.</summary>
    internal static string? ExtractionDirectory()
    {
        // Bundled assemblies have no file of their own, so an empty location is what says this is a single-file exe.
#pragma warning disable IL3000
        if (!string.IsNullOrEmpty(typeof(ExtractedNativeFiles).Assembly.Location)) return null;
#pragma warning restore IL3000
        var app = Path.GetFileNameWithoutExtension(Environment.ProcessPath);
        if (string.IsNullOrEmpty(app)) return null;
        var appFolder = Normalize(AppContext.BaseDirectory);
        var customBase = Environment.GetEnvironmentVariable("DOTNET_BUNDLE_EXTRACT_BASE_DIR") is { Length: > 0 } custom
            ? Normalize(custom) : null;
        return (AppContext.GetData("NATIVE_DLL_SEARCH_DIRECTORIES") as string ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(Normalize)
            .FirstOrDefault(directory => !SamePath(directory, appFolder) && IsExtractionDirectory(directory, app, customBase));
    }

    /// <summary>The host's own layout: &lt;base&gt;\&lt;exe name&gt;\&lt;bundle id&gt;, where the base is
    /// DOTNET_BUNDLE_EXTRACT_BASE_DIR when that is set and %TEMP%\.net otherwise. Matching it exactly keeps the app
    /// folder, and any other folder on the search path, from ever being held.</summary>
    private static bool IsExtractionDirectory(string directory, string app, string? customBase)
    {
        var appDirectory = Path.GetDirectoryName(directory);
        var extractionBase = Path.GetDirectoryName(appDirectory);
        if (extractionBase is null || !string.Equals(Path.GetFileName(appDirectory), app, StringComparison.OrdinalIgnoreCase))
            return false;
        return customBase is not null
            ? SamePath(extractionBase, customBase)
            : string.Equals(Path.GetFileName(extractionBase), ".net", StringComparison.OrdinalIgnoreCase);
    }

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool SamePath(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
