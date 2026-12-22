using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Snipyard.Services;

/// <summary>
/// Antigravity CLI (agy): transcripts under ~/.gemini/antigravity-cli/brain/{id}, indexed by a
/// metadata cache and the prompt history.
/// </summary>
public sealed class AntigravitySessions : CliTranscripts
{
    public const string Id = "antigravity";
    public override string ProviderId => Id;

    internal static readonly string DataFolder = Home(".gemini", "antigravity-cli");
    public override string Root => DataFolder;

    /// <summary>agy reports its state to a status line command; see <see cref="AntigravityStatus"/>.</summary>
    public override bool HasLogState => false;
    public override bool HasEffortCommand => true;

    private const string LogsFolder = ".system_generated";

    // ── Listing ──

    protected override IEnumerable<Entry> ReadIndex(string? folder)
    {
        var entries = new Dictionary<string, Entry>();
        var hidden = new HashSet<string>();
        try
        {
            using var doc = JsonDocument.Parse(ReadText(Path.Combine(Root, "cache", "conversation_metadata.json")));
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
                    entries[item.Name] = new Entry(
                        new SessionInfo(item.Name, workspace, Str(s, "Preview"),
                            ParseTime(Str(s, "UpdatedAt")) ?? TranscriptTime(item.Name)) { Title = Str(s, "Title") },
                        workspace, TranscriptCreated(item.Name));
                }
            }
        }
        catch (Exception ex) { Debug.WriteLine($"[AntigravitySessions] index: {ex.Message}"); }

        // The index is a cache agy refreshes in its own time; the prompt history is appended at once
        try
        {
            foreach (var line in ReadLines(Path.Combine(Root, "history.jsonl")))
            {
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var row = doc.RootElement;
                    if (Str(row, "conversationId") is not { Length: > 0 } id || Str(row, "type") == "slash_command"
                        || hidden.Contains(id) || entries.ContainsKey(id) || !Exists(id)) continue;
                    var workspace = Str(row, "workspace") ?? "";
                    entries[id] = new Entry(
                        new SessionInfo(id, workspace, Str(row, "display"), TranscriptTime(id)), workspace, TranscriptCreated(id));
                }
                catch (JsonException) { }
            }
        }
        catch (Exception ex) { Debug.WriteLine($"[AntigravitySessions] history: {ex.Message}"); }

        return entries.Values;
    }

    private bool Exists(string id) =>
        IsSafeId(id) && (File.Exists(Path.Combine(Root, "conversations", id + ".db")) || FindTranscript(id) != null);

    // ── Transcript ──

    /// <summary>The untruncated transcript of a conversation, else the short one, else null.</summary>
    public override string? FindTranscript(string? sessionId)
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

    protected override string? IdOf(string path)
    {
        var parts = path.Replace('\\', '/').Split('/');
        return parts.Length >= 4 && parts[^2] == "logs" && parts[^3] == LogsFolder ? parts[^4] : null;
    }

    private static readonly Regex UserRequest = new(@"<USER_REQUEST>\r?\n?(.*?)\r?\n?</USER_REQUEST>",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex ResultHeader = new(@"\A(?:(?:Created|Completed) At: [^\n]*\n)+",
        RegexOptions.Compiled);

    protected override void ReadRow(JsonElement row, TranscriptBuilder to)
    {
        var type = Str(row, "type");
        var at = ParseTime(Str(row, "created_at"));
        var content = Str(row, "content") ?? "";

        if (type == "USER_INPUT")
        {
            var match = UserRequest.Match(content);
            to.User(match.Success ? match.Groups[1].Value : content, at);
        }
        else if (type == "PLANNER_RESPONSE")
        {
            to.SettleCalls();
            to.Thinking(Str(row, "thinking"), at);
            string step = Prop(row, "step_index") is { ValueKind: JsonValueKind.Number } s ? s.GetRawText() : to.Messages.Count.ToString();
            to.Tools(Items(Prop(row, "tool_calls")).Where(c => Str(c, "name") is { Length: > 0 })
                .Select((c, i) => ToToolCall(Str(c, "name")!, Prop(c, "args"), $"{step}.{i}")).ToList(), content, at);
        }
        else if (type == "ERROR_MESSAGE")
        {
            to.Error(Str(row, "error") ?? content, at);
        }
        // Results carry no call id; they follow the response that made the calls, in call order.
        else if (Str(row, "source") == "MODEL" && to.NextOpenCall() is { } id)
        {
            var error = Str(row, "error");
            var result = ResultHeader.Replace(content, "").Trim();
            to.Result(id, result.Length > 0 ? result : error,
                !string.IsNullOrEmpty(error) || Str(row, "status") == "ERROR" || Num(row, "exit_code") is { } code && code != 0);
        }
    }

    private static ToolCall ToToolCall(string name, JsonElement args, string id) => name switch
    {
        "run_command" => TranscriptBuilder.Command(id, Str(args, "CommandLine"), Str(args, "toolSummary")),
        "read_file" => TranscriptBuilder.Read(id, Str(args, "Path")),
        "write_file" => TranscriptBuilder.Write(id, Str(args, "Path"), Str(args, "Content")),
        "update_steps" => TranscriptBuilder.Todos(id, Items(Prop(args, "steps")).Select(s => (Str(s, "title"), Str(s, "status"))).ToList()),
        _ => TranscriptBuilder.Other(name, id, Str(args, "toolSummary"), args),
    };

    /// <summary>One "id{tab}name" per line, under a progress line that has no tab. Costs no quota.</summary>
    protected override List<(string Id, string Name)> ReadModels(string exe) =>
        ProcessRunner.Run(exe, Home(), "", 30_000, null, "models").StdOut.Split('\n').Select(l => l.Trim().Split('\t', 2))
            .Where(p => p.Length == 2)
            .Select(p => (p[0], p[1].Trim())).ToList();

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

    private DateTime? TranscriptTime(string id) =>
        FindTranscript(id) is { } path ? File.GetLastWriteTime(path) : null;

    private DateTime TranscriptCreated(string id) =>
        FindTranscript(id) is { } path ? File.GetCreationTime(path) : DateTime.MinValue;
}
