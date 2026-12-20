using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Snipyard.Services;

/// <summary>One artifact the CLI published from a project's sessions, at its latest version.</summary>
public sealed class ArtifactEntry
{
    public required string Id { get; init; }
    public required string Url { get; set; }
    public string Title { get; set; } = "";
    public string? Description { get; set; }

    /// <summary>The local HTML file the last publish sent. Often in a session scratchpad, so it may be gone.</summary>
    public string? LocalPath { get; set; }

    public DateTime Updated { get; set; }
    public int Publishes { get; set; }
}

/// <summary>
/// The artifacts a project has published, read out of its session transcripts. The Artifact tool's
/// result line carries a <c>toolUseResult</c> with the url, id, title and local path, and the
/// matching <c>tool_use</c> carries the description - nothing else on disk lists them.
///
/// Transcripts run to hundreds of megabytes, so each file's findings are kept against its size and
/// write time; a transcript is only appended to, and a refresh rereads just the ones that grew.
/// </summary>
public static class ArtifactCatalog
{
    private sealed record Scan(long Length, DateTime WriteTime, List<Publish> Publishes, HashSet<string> Images);

    private static readonly string[] ImageExtensions = { ".png", ".jpg", ".jpeg", ".gif", ".svg", ".webp" };

    /// <summary>An absolute image path as it appears in a transcript line (JSON-escaped backslashes or forward slashes).</summary>
    private static readonly Regex ImagePath = new(
        @"(?:[A-Za-z]:(?:\\\\|/)|/(?:tmp|private|var)/)[^""'<>|*?\s]*?\.(?:png|jpe?g|gif|svg|webp)(?![A-Za-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Where the CLI keeps session scratchpads (Windows %TEMP%\claude, /tmp/claude-UID elsewhere).</summary>
    private static readonly string[] ScratchRoots = OperatingSystem.IsWindows()
        ? new[] { Path.Combine(Path.GetTempPath(), "claude") }
        : new[] { Path.Combine(Path.GetTempPath(), "claude"), "/tmp/claude", "/private/tmp/claude" };

    private sealed record Publish(string Id, string Url, string? Title, string? Description, string? Path, DateTime When);

    /// <summary>A publishing call seen before its result: the built-in tool's description, or the MCP publish_files page path.</summary>
    private sealed record Call(string? Description, string? Path);

    /// <summary>
    /// From CLI 2.1.341 the built-in Artifact tool is gone and pages go out through the claude-artifacts
    /// MCP server (mcp__claude-artifacts__publish_version etc.). Matched by suffix, as the server name is the user's.
    /// </summary>
    private static readonly string[] McpPublishTools = { "__publish_version\"", "__publish_files\"", "__edit_version\"" };

    private static readonly Dictionary<string, Scan> Cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Newest first. Safe to call off the UI thread.</summary>
    public static List<ArtifactEntry> Load(string projectFolder)
    {
        var dir = ClaudeProjectPaths.ProjectDir(projectFolder);
        var publishes = new List<Publish>();
        var images = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (Directory.Exists(dir))
                foreach (var file in Directory.EnumerateFiles(dir, "*.jsonl"))
                {
                    var scan = ScanFile(file);
                    publishes.AddRange(scan.Publishes);
                    images.UnionWith(scan.Images);
                }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        var byId = new Dictionary<string, ArtifactEntry>();
        foreach (var p in publishes.OrderBy(p => p.When))
        {
            // Transcript text is untrusted (any MCP server can answer with a "url"): only web links get opened
            if (!Uri.TryCreate(p.Url, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps) continue;
            if (!byId.TryGetValue(p.Id, out var entry))
                byId[p.Id] = entry = new ArtifactEntry { Id = p.Id, Url = p.Url };
            entry.Url = p.Url;
            if (!string.IsNullOrWhiteSpace(p.Title)) entry.Title = p.Title;
            if (!string.IsNullOrWhiteSpace(p.Description)) entry.Description = p.Description;
            if (IsLocalFile(p.Path)) entry.LocalPath = p.Path;
            entry.Updated = p.When;
            entry.Publishes++;
        }

        foreach (var entry in byId.Values.Where(e => e.Title.Length == 0))
            entry.Title = entry.LocalPath != null ? Path.GetFileNameWithoutExtension(entry.LocalPath) : entry.Url;

        // Images Claude made in its scratchpad: listed while the file is still there, dated by its write time
        var all = byId.Values.ToList();
        foreach (var image in images)
        {
            try
            {
                var info = new FileInfo(image);
                if (!info.Exists) continue;
                all.Add(new ArtifactEntry { Id = image, Url = "", Title = info.Name, LocalPath = image, Updated = info.LastWriteTime, Publishes = 1 });
            }
            catch { }
        }

        return all.OrderByDescending(e => e.Updated).ToList();
    }

    /// <summary>A scratchpad image path from a transcript line, normalized; null for anything else.</summary>
    private static string? ScratchImage(string raw)
    {
        try
        {
            var path = Path.GetFullPath(raw.Replace(@"\\", @"\"));
            if (!IsLocalFile(path)) return null;
            return ScratchRoots.Any(r => path.StartsWith(r, StringComparison.OrdinalIgnoreCase)) ? path : null;
        }
        catch { return null; }
    }

    private static Scan ScanFile(string file)
    {
        FileInfo info;
        try { info = new FileInfo(file); }
        catch { return new Scan(0, default, new(), new()); }

        lock (Cache)
        {
            if (Cache.TryGetValue(file, out var hit) && hit.Length == info.Length && hit.WriteTime == info.LastWriteTimeUtc)
                return hit;
        }

        var found = new List<Publish>();
        var images = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var descriptions = new Dictionary<string, Call>();
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                // Cheap substring tests first: almost no line is about an artifact, and parsing
                // every one of them is what would make this slow
                if (line.Contains("\"name\":\"Artifact\"", StringComparison.Ordinal) ||
                    (line.Contains("\"name\":\"mcp__", StringComparison.Ordinal) && McpPublishTools.Any(t => line.Contains(t, StringComparison.Ordinal))))
                    ReadToolUse(line, descriptions);
                else if (line.Contains("\"toolUseResult\"", StringComparison.Ordinal) &&
                         (line.Contains("\"artifact_id\"", StringComparison.Ordinal) || line.Contains("\\\"slug\\\"", StringComparison.Ordinal)))
                    ReadResult(line, descriptions, found);

                if (ImageExtensions.Any(x => line.Contains(x, StringComparison.OrdinalIgnoreCase)))
                    foreach (Match m in ImagePath.Matches(line))
                        if (ScratchImage(m.Value) is { } image) images.Add(image);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        var scan = new Scan(info.Length, info.LastWriteTimeUtc, found, images);
        lock (Cache) Cache[file] = scan;
        return scan;
    }

    /// <summary>
    /// Remembers which Artifact calls were publishes, and their descriptions. A read of an artifact
    /// also comes back with its url, and listing it as "published here" would be wrong.
    /// </summary>
    private static void ReadToolUse(string line, Dictionary<string, Call> descriptions)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            if (!doc.RootElement.TryGetProperty("message", out var msg) ||
                !msg.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
                return;

            foreach (var block in content.EnumerateArray())
            {
                if (Str(block, "type") != "tool_use" || Str(block, "name") is not { } name) continue;
                if (Str(block, "id") is not { } id || !block.TryGetProperty("input", out var input)) continue;

                if (name == "Artifact")
                {
                    var action = Str(input, "action");
                    if (action != null && action != "publish") continue;
                    if (input.TryGetProperty("asset", out var asset) && asset.ValueKind == JsonValueKind.True) continue;
                    descriptions[id] = new Call(Str(input, "description"), null);
                }
                else if (name.StartsWith("mcp__", StringComparison.Ordinal) && McpPublishTools.Any(t => name.EndsWith(t.Trim('"'), StringComparison.Ordinal)))
                {
                    descriptions[id] = new Call(null, McpIndexPath(input));
                }
            }
        }
        catch (JsonException) { }
    }

    /// <summary>publish_files names the page's file on disk; the other MCP publishes send content inline.</summary>
    private static string? McpIndexPath(JsonElement input)
    {
        if (!input.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array) return null;
        foreach (var f in files.EnumerateArray())
            if (Str(f, "as") == "index.html") return Str(f, "path");
        return null;
    }

    private static void ReadResult(string line, Dictionary<string, Call> descriptions, List<Publish> found)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (!root.TryGetProperty("toolUseResult", out var result)) return;

            string? toolUseId = null;
            if (root.TryGetProperty("message", out var msg) &&
                msg.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
                foreach (var block in content.EnumerateArray())
                    toolUseId ??= Str(block, "tool_use_id");

            if (toolUseId == null || !descriptions.TryGetValue(toolUseId, out var call)) return;

            var when = DateTime.TryParse(Str(root, "timestamp"), null, System.Globalization.DateTimeStyles.RoundtripKind, out var t)
                ? t.ToLocalTime()
                : DateTime.MinValue;

            if (result.ValueKind == JsonValueKind.Object)
            {
                if (Str(result, "artifact_id") is not { } id || Str(result, "url") is not { } url) return;
                found.Add(new Publish(id, url, Str(result, "title"), call.Description, Str(result, "path"), when));
            }
            else if (result.ValueKind == JsonValueKind.Array)
            {
                // The MCP server answers with text blocks: a JSON object, then advice in prose
                foreach (var block in result.EnumerateArray())
                {
                    if (Str(block, "text") is not { } text || !text.StartsWith('{')) continue;
                    var reader = new Utf8JsonReader(System.Text.Encoding.UTF8.GetBytes(text));
                    using var reply = JsonDocument.ParseValue(ref reader);
                    var r = reply.RootElement;
                    if (Str(r, "slug") is not { } slug || Str(r, "url") is not { } url) continue;
                    found.Add(new Publish(slug, url, Str(r, "title"), null, call.Path, when));
                    break;
                }
            }
        }
        catch (JsonException) { }
    }

    /// <summary>A rooted local path; UNC and device paths would reach out to other machines when opened.</summary>
    private static bool IsLocalFile(string? path) =>
        !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) &&
        !(path.Length > 1 && (path[0] is '\\' or '/') && (path[1] is '\\' or '/'));

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;
}
