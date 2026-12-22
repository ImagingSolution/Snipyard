using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Snipyard.Services;

/// <summary>
/// Reads the conversations Antigravity CLI (agy) keeps under ~/.gemini/antigravity-cli and turns
/// them into the same types the Claude Code readers produce, so the session list and Chat View
/// need not know which CLI wrote them. Read-only.
/// </summary>
public static class AntigravitySessions
{
    public const string ProviderId = "antigravity";

    /// <summary>
    /// True while agy is the active CLI. The provider is app-wide and cannot change while a
    /// window is open, so the static session readers can branch on this.
    /// </summary>
    public static bool Enabled { get; set; }

    internal static string Root { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity-cli");

    private const string LogsFolder = ".system_generated";

    // ── Listing ──

    /// <summary>The conversations started in a folder, most recent first.</summary>
    public static List<SessionInfo> List(string projectFolder)
    {
        var target = NormalizePath(projectFolder);
        return ReadIndex()
            .Where(e => SamePath(NormalizePath(e.Workspace), target))
            .Select(e => e.Info)
            .OrderByDescending(s => s.Timestamp ?? DateTime.MinValue)
            .ToList();
    }

    public static SessionInfo? Get(string sessionId) =>
        ReadIndex().Select(e => e.Info).FirstOrDefault(s => s.Id == sessionId);

    /// <summary>Folders agy has been used in, with the time of the latest conversation in each.</summary>
    public static IEnumerable<(string Folder, DateTime At)> RecentFolders() =>
        ReadIndex().Where(e => e.Workspace.Length > 0)
            .Select(e => (e.Workspace, e.Info.Timestamp ?? DateTime.MinValue));

    /// <summary>The conversation created in a folder since a launch, for a window with no status relay.</summary>
    public static string? FindCreatedAfter(string projectFolder, DateTime after, ICollection<string>? taken)
    {
        try
        {
            return List(projectFolder)
                .Where(s => taken == null || !taken.Contains(s.Id))
                .FirstOrDefault(s => FindTranscript(s.Id) is { } path && File.GetCreationTime(path) >= after)?.Id;
        }
        catch { return null; }
    }

    private sealed record IndexEntry(SessionInfo Info, string Workspace);

    private static List<IndexEntry> ReadIndex()
    {
        var entries = new Dictionary<string, IndexEntry>();
        var hidden = new HashSet<string>();
        try
        {
            using var doc = JsonDocument.Parse(ReadShared(Path.Combine(Root, "cache", "conversation_metadata.json")));
            if (doc.RootElement.TryGetProperty("conversations", out var all) && all.ValueKind == JsonValueKind.Object)
            {
                foreach (var item in all.EnumerateObject())
                {
                    if (item.Value.ValueKind != JsonValueKind.Object
                        || !item.Value.TryGetProperty("summary", out var s) || s.ValueKind != JsonValueKind.Object) continue;
                    // The desktop app and IDE share this index but keep their transcripts elsewhere
                    if (Str(s, "AppDataDir") != "antigravity-cli" || IsTrue(s, "Internal") || IsTrue(s, "Archived")
                        || IsTrue(item.Value, "is_internal"))
                    {
                        hidden.Add(item.Name);
                        continue;
                    }
                    if (!Exists(item.Name)) continue;
                    string workspace = s.TryGetProperty("WorkspaceURIs", out var uris) && uris.ValueKind == JsonValueKind.Array
                        && uris.GetArrayLength() > 0 && uris[0].ValueKind == JsonValueKind.String
                        ? UriToPath(uris[0].GetString()!) : "";
                    entries[item.Name] = new IndexEntry(
                        new SessionInfo(item.Name, workspace, Str(s, "Preview"),
                            ParseTime(Str(s, "UpdatedAt")) ?? TranscriptTime(item.Name)) { Title = Str(s, "Title") },
                        workspace);
                }
            }
        }
        catch (Exception ex) { Debug.WriteLine($"[AntigravitySessions] index: {ex.Message}"); }

        // The index is a cache agy refreshes in its own time; the prompt history is appended at once
        try
        {
            foreach (var line in ReadShared(Path.Combine(Root, "history.jsonl")).Split('\n'))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var row = doc.RootElement;
                    if (Str(row, "conversationId") is not { Length: > 0 } id || Str(row, "type") == "slash_command"
                        || hidden.Contains(id) || entries.ContainsKey(id) || !Exists(id)) continue;
                    var workspace = Str(row, "workspace") ?? "";
                    entries[id] = new IndexEntry(
                        new SessionInfo(id, workspace, Str(row, "display"), TranscriptTime(id)), workspace);
                }
                catch (JsonException) { }
            }
        }
        catch (Exception ex) { Debug.WriteLine($"[AntigravitySessions] history: {ex.Message}"); }

        return entries.Values.ToList();
    }

    private static bool Exists(string id) =>
        IsSafeId(id) && (File.Exists(Path.Combine(Root, "conversations", id + ".db")) || FindTranscript(id) != null);

    /// <summary>The id names files, so anything that is not a plain id is refused.</summary>
    internal static bool IsSafeId(string? id) =>
        !string.IsNullOrEmpty(id) && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    // ── Transcript ──

    /// <summary>The untruncated transcript of a conversation, else the short one, else null.</summary>
    public static string? FindTranscript(string? sessionId)
    {
        if (!IsSafeId(sessionId)) return null;
        var logs = Path.Combine(Root, "brain", sessionId!, LogsFolder, "logs");
        foreach (var name in new[] { "transcript_full.jsonl", "transcript.jsonl" })
        {
            var path = Path.Combine(logs, name);
            if (File.Exists(path)) return path;
        }
        return null;
    }

    /// <summary>Whether a transcript path is one of agy's: brain/{id}/.system_generated/logs/….</summary>
    public static bool Owns(string? path) => IdFromPath(path) != null;

    private static string? IdFromPath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        var parts = path.Replace('\\', '/').Split('/');
        return parts.Length >= 4 && parts[^2] == "logs" && parts[^3] == LogsFolder ? parts[^4] : null;
    }

    public static SessionMeta ReadMeta(string path)
    {
        var info = IdFromPath(path) is { } id ? Get(id) : null;
        return new SessionMeta(info?.DisplayTitle, info?.Cwd);
    }

    private static readonly Regex UserRequest = new(@"<USER_REQUEST>\r?\n?(.*?)\r?\n?</USER_REQUEST>",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex ResultHeader = new(@"\A(?:(?:Created|Completed) At: [^\n]*\n)+",
        RegexOptions.Compiled);

    /// <summary>The messages of a transcript, one per row and not yet folded into groups.</summary>
    public static List<ConversationMessage> ReadMessages(string path)
    {
        var messages = new List<ConversationMessage>();
        // Results carry no call id; they follow the response that made the calls, in call order.
        var waiting = new Queue<ToolCall>();
        foreach (var line in ReadShared(path).Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                ReadRow(doc.RootElement, messages, waiting);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException) { }   // the row being written right now
        }
        return messages;
    }

    private static void ReadRow(JsonElement row, List<ConversationMessage> messages, Queue<ToolCall> waiting)
    {
        if (row.ValueKind != JsonValueKind.Object) return;
        var type = Str(row, "type");
        var at = ParseTime(Str(row, "created_at"));
        var content = Str(row, "content") ?? "";

        if (type == "USER_INPUT")
        {
            Settle(waiting);
            var match = UserRequest.Match(content);
            var text = (match.Success ? match.Groups[1].Value : content).Trim();
            if (text.Length > 0)
                messages.Add(new ConversationMessage(MessageRole.User, text, at, null, false, false));
        }
        else if (type == "PLANNER_RESPONSE")
        {
            Settle(waiting);
            if (Str(row, "thinking") is { } thinking && !string.IsNullOrWhiteSpace(thinking))
                messages.Add(new ConversationMessage(MessageRole.Assistant, thinking.Trim(), at, null, false, true));

            var tools = new List<ToolCall>();
            if (row.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
            {
                string step = row.TryGetProperty("step_index", out var s) ? s.GetRawText() : messages.Count.ToString();
                foreach (var call in calls.EnumerateArray())
                {
                    if (Str(call, "name") is not { Length: > 0 } name) continue;
                    var tool = ToToolCall(name, call, $"{step}.{tools.Count}");
                    tools.Add(tool);
                    waiting.Enqueue(tool);
                }
            }

            if (tools.Count > 0)
                messages.Add(new ConversationMessage(MessageRole.Assistant, $"[Tool: {tools[0].Name}]", at,
                    tools[0].Name, true, false, Tools: tools,
                    Narration: string.IsNullOrWhiteSpace(content) ? null : content.Trim()));
            else if (!string.IsNullOrWhiteSpace(content))
                messages.Add(new ConversationMessage(MessageRole.Assistant, content, at, null, false, false));
        }
        else if (type == "ERROR_MESSAGE")
        {
            var error = Str(row, "error") ?? content;
            if (!string.IsNullOrWhiteSpace(error))
                messages.Add(new ConversationMessage(MessageRole.System, "⚠ " + error.Trim(), at, null, false, false));
        }
        else if (Str(row, "source") == "MODEL" && waiting.TryDequeue(out var done))
        {
            var error = Str(row, "error");
            done.IsError = !string.IsNullOrEmpty(error) || Str(row, "status") == "ERROR"
                || (row.TryGetProperty("exit_code", out var exit) && exit.ValueKind == JsonValueKind.Number
                    && exit.TryGetInt32(out var code) && code != 0);
            var result = ResultHeader.Replace(content, "").Trim();
            done.Result = SessionMessageReader.Cap(
                result.Length > 0 ? result : error ?? "", SessionMessageReader.MaxToolResultChars);
        }
    }

    /// <summary>Calls the turn moved on from without a result are over, not still running.</summary>
    private static void Settle(Queue<ToolCall> waiting)
    {
        while (waiting.TryDequeue(out var call)) call.Result ??= "";
    }

    private static readonly JsonSerializerOptions Readable = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// agy's own tools under the names and argument keys Chat View already draws: a command, a
    /// file read, a file written, the step list. Any other tool keeps its name and arguments.
    /// </summary>
    private static ToolCall ToToolCall(string name, JsonElement call, string id)
    {
        var args = call.TryGetProperty("args", out var a) && a.ValueKind == JsonValueKind.Object ? a : default;
        string? Arg(string key) => args.ValueKind == JsonValueKind.Object ? Str(args, key) : null;

        JsonObject? input = null;
        string? detail = Arg("toolSummary");
        switch (name)
        {
            case "run_command":
                name = "Bash";
                input = new JsonObject { ["command"] = Arg("CommandLine"), ["description"] = detail };
                detail = Arg("CommandLine");
                break;
            case "read_file":
                name = "Read";
                input = new JsonObject { ["file_path"] = Arg("Path") };
                detail = Arg("Path");
                break;
            case "write_file":
                name = "Write";
                // Cut before serializing: cutting the JSON itself would leave the file name unreadable too
                input = new JsonObject
                {
                    ["file_path"] = Arg("Path"),
                    ["content"] = SessionMessageReader.Cap(Arg("Content") ?? "", SessionMessageReader.MaxToolInputChars),
                };
                detail = Arg("Path");
                break;
            case "update_steps" when args.ValueKind == JsonValueKind.Object
                                     && args.TryGetProperty("steps", out var steps) && steps.ValueKind == JsonValueKind.Array:
                name = "TodoWrite";
                input = new JsonObject
                {
                    ["todos"] = new JsonArray(steps.EnumerateArray().Select(s => (JsonNode)new JsonObject
                    {
                        ["content"] = Str(s, "title"),
                        ["status"] = Str(s, "status"),
                    }).ToArray()),
                };
                break;
        }

        if (detail != null)
        {
            detail = detail.Trim();
            int nl = detail.IndexOf('\n');
            if (nl >= 0) detail = detail[..nl].TrimEnd() + " …";
            if (detail.Length > 160) detail = detail[..160] + "…";
        }
        var json = input?.ToJsonString(Readable)
            ?? (args.ValueKind == JsonValueKind.Object
                ? SessionMessageReader.Cap(args.GetRawText(), SessionMessageReader.MaxToolInputChars) : null);
        return new ToolCall(name, detail, id, json);
    }

    // ── Helpers ──

    /// <summary>"file:///c%3A/Users/…" and "file:///C:/Users/…" both as a local path.</summary>
    internal static string UriToPath(string uri)
    {
        if (!uri.StartsWith("file://", StringComparison.OrdinalIgnoreCase)) return uri;
        var path = Uri.UnescapeDataString(uri["file://".Length..]);
        // "/C:/…" on Windows; a POSIX path keeps its leading slash
        if (path.Length > 2 && path[0] == '/' && path[2] == ':') path = path[1..];
        return OperatingSystem.IsWindows() ? path.Replace('/', '\\') : path;
    }

    private static string NormalizePath(string path) =>
        (OperatingSystem.IsWindows() ? path.Replace('/', '\\') : path).TrimEnd('\\', '/');

    private static bool SamePath(string a, string b) => a.Length > 0 && string.Equals(a, b,
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    private static bool IsTrue(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static DateTime? ParseTime(string? text) =>
        DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var at) ? at.LocalDateTime : null;

    private static DateTime? TranscriptTime(string id) =>
        FindTranscript(id) is { } path ? File.GetLastWriteTime(path) : null;
}
