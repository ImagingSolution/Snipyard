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
using System.Threading.Tasks;

namespace Snipyard.Services;

/// <summary>
/// Reads the conversations a CLI other than Claude Code keeps on disk and turns them into the
/// types the Claude Code readers produce, so the session list, Chat View and status bar need not
/// know which CLI wrote them. One subclass per CLI. Read-only.
/// </summary>
public abstract class CliTranscripts
{
    private static readonly CliTranscripts[] All =
        { new AntigravitySessions(), new CodexSessions(), new CopilotSessions(), new GrokSessions() };

    /// <summary>
    /// The active CLI's reader, or null for Claude Code. The provider is app-wide and cannot
    /// change while a window is open, so the static session readers can branch on this.
    /// </summary>
    public static CliTranscripts? Current { get; set; }

    public static CliTranscripts? For(string providerId) => Array.Find(All, t => t.ProviderId == providerId);

    /// <summary>The reader a transcript path belongs to, or null for one of Claude Code's.</summary>
    public static CliTranscripts? OwnerOf(string? path) =>
        string.IsNullOrEmpty(path) ? null : Array.Find(All, t => NormalizePath(path).StartsWith(
            NormalizePath(t.Root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));

    // ── What a CLI has to say about itself ──

    public abstract string ProviderId { get; }

    /// <summary>The CLI's data folder.</summary>
    public abstract string Root { get; }

    /// <summary>Flag that gives a new session the id we choose, or null when the CLI has none.</summary>
    public virtual string? NewSessionIdFlag => null;

    /// <summary>Whether the state comes from the transcript. False for one that reports it live.</summary>
    public virtual bool HasLogState => true;

    /// <summary>Whether the logs say how full the context window is.</summary>
    public virtual bool ReportsContext => true;

    /// <summary>Whether "/effort {level}" sets the effort; without it that is part of /model.</summary>
    public virtual bool HasEffortCommand => false;

    /// <summary>Launch flag for a reasoning effort.</summary>
    public virtual string EffortFlag(string level) => "--effort " + level;

    protected sealed record Entry(SessionInfo Info, string Workspace, DateTime Created);

    /// <summary>Every conversation, or at least all of those started in <paramref name="folder"/> when given.</summary>
    protected abstract IEnumerable<Entry> ReadIndex(string? folder);

    public abstract string? FindTranscript(string? sessionId);

    /// <summary>The id a transcript path stands for.</summary>
    protected abstract string? IdOf(string path);

    protected abstract void ReadRow(JsonElement row, TranscriptBuilder to);

    /// <summary>The models to offer at launch as (id, name). Blocking; may start the CLI.</summary>
    protected virtual List<(string Id, string Name)> ReadModels(string exe) => new();

    // ── Sessions ──

    /// <summary>The conversations started in a folder, most recent first.</summary>
    public List<SessionInfo> List(string projectFolder) =>
        EntriesIn(projectFolder).Select(e => e.Info).OrderByDescending(s => s.Timestamp ?? DateTime.MinValue).ToList();

    private IEnumerable<Entry> EntriesIn(string folder)
    {
        var target = NormalizePath(folder);
        return ReadIndex(folder).Where(e => SamePath(NormalizePath(e.Workspace), target));
    }

    public virtual SessionInfo? Get(string sessionId) =>
        ReadIndex(null).Select(e => e.Info).FirstOrDefault(s => s.Id == sessionId);

    /// <summary>Folders the CLI has been used in, with the time of each conversation there.</summary>
    public IEnumerable<(string Folder, DateTime At)> RecentFolders() =>
        ReadIndex(null).Where(e => e.Workspace.Length > 0)
            .Select(e => (e.Workspace, e.Info.Timestamp ?? DateTime.MinValue));

    /// <summary>
    /// The conversation a window opened between two moments, for a CLI that takes no id at launch.
    /// The upper bound is the next window's launch: without it the first window to look would
    /// take a conversation that a later one started.
    /// </summary>
    public string? FindCreated(string folder, DateTime from, DateTime before, ICollection<string> taken)
    {
        try
        {
            return EntriesIn(folder)
                .Where(e => e.Created >= from && e.Created < before && !taken.Contains(e.Info.Id))
                .OrderBy(e => e.Created).FirstOrDefault()?.Info.Id;
        }
        catch { return null; }
    }

    public SessionMeta ReadMeta(string path)
    {
        var info = IdOf(path) is { } id ? Get(id) : null;
        return new SessionMeta(info?.DisplayTitle, info?.Cwd);
    }

    /// <summary>The messages of a transcript, one per row and not yet folded into groups.</summary>
    public List<ConversationMessage> ReadMessages(string path)
    {
        var to = new TranscriptBuilder();
        foreach (var line in ReadLines(path)) ParseRow(line, row => ReadRow(row, to));
        return to.Messages;
    }

    /// <summary>The id names files and goes onto a shell command line, so anything that is not a plain id is refused.</summary>
    internal static bool IsSafeId(string? id) =>
        !string.IsNullOrEmpty(id) && id[0] != '-' && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    // ── State ──

    /// <summary>The append-only log that carries the state; the transcript itself unless overridden.</summary>
    public virtual string StateLog(string transcript) => transcript;

    /// <summary>Cheap test on the raw line, so that a long log is not parsed for its tool output.</summary>
    public virtual bool IsStateLine(string line) => true;

    public virtual void ReadState(JsonElement row, CliState state) { }

    /// <summary>State kept in small files next to the log. Read whenever the log has grown.</summary>
    public virtual void ReadStateFiles(string transcript, CliState state) { }

    // ── Models ──

    public IReadOnlyList<(string Id, string Name)> Models { get; private set; } = Array.Empty<(string, string)>();

    // A picked id goes onto a shell command line, so nothing a shell would act on gets into the list
    private static readonly Regex ModelId = new(@"\A[A-Za-z0-9][A-Za-z0-9._:/-]*\z", RegexOptions.Compiled);

    public bool LoadModels(string exe)
    {
        var models = ReadModels(exe).Where(m => ModelId.IsMatch(m.Id)).ToList();
        if (models.Count > 0) Models = models;
        return models.Count > 0;
    }

    // ── Helpers ──

    protected static string Home(params string[] parts) => Path.Combine(
        parts.Prepend(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)).ToArray());

    internal static string NormalizePath(string path) =>
        (OperatingSystem.IsWindows() ? path.Replace('/', '\\') : path).TrimEnd('\\', '/');

    protected static bool SamePath(string a, string b) => a.Length > 0 && string.Equals(a, b,
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>The CLI may be writing the file, so it is opened without locking anyone out.</summary>
    protected static IEnumerable<string> ReadLines(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (reader.ReadLine() is { } line)
            if (!string.IsNullOrWhiteSpace(line)) yield return line;
    }

    protected static string ReadText(string path) => string.Join("\n", ReadLines(path));

    /// <summary>Hands a line's JSON object on, skipping one that is still being written or has an odd shape.</summary>
    internal static void ParseRow(string line, Action<JsonElement> read)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            if (doc.RootElement.ValueKind == JsonValueKind.Object) read(doc.RootElement);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException) { }
    }

    internal static JsonElement Prop(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : default;

    internal static string? Str(JsonElement e, string name) =>
        Prop(e, name) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;

    internal static double? Num(JsonElement e, string name) =>
        Prop(e, name) is { ValueKind: JsonValueKind.Number } v ? v.GetDouble() : null;

    internal static bool IsTrue(JsonElement e, string name) => Prop(e, name).ValueKind == JsonValueKind.True;

    internal static IEnumerable<JsonElement> Items(JsonElement e) =>
        e.ValueKind == JsonValueKind.Array ? e.EnumerateArray() : Enumerable.Empty<JsonElement>();

    protected static DateTime? ParseTime(string? text) =>
        DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var at) ? at.LocalDateTime : null;

    /// <summary>The first line of a prompt, as a title for a session that has none.</summary>
    protected static string? FirstLine(string? text)
    {
        var line = text?.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
        return line?.Length > 200 ? line[..200] : line;
    }
}

/// <summary>Collects the messages of a transcript, pairing tool calls with the results that follow.</summary>
public sealed class TranscriptBuilder
{
    public List<ConversationMessage> Messages { get; } = new();
    private readonly Dictionary<string, ToolCall> _calls = new();

    private static readonly JsonSerializerOptions Readable = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public void User(string? text, DateTime? at)
    {
        SettleCalls();
        if (!string.IsNullOrWhiteSpace(text))
            Messages.Add(new ConversationMessage(MessageRole.User, text.Trim(), at, null, false, false));
    }

    public void Assistant(string? text, DateTime? at)
    {
        if (!string.IsNullOrWhiteSpace(text))
            Messages.Add(new ConversationMessage(MessageRole.Assistant, text, at, null, false, false));
    }

    public void Thinking(string? text, DateTime? at)
    {
        if (!string.IsNullOrWhiteSpace(text))
            Messages.Add(new ConversationMessage(MessageRole.Assistant, text.Trim(), at, null, false, true));
    }

    public void Error(string? text, DateTime? at)
    {
        if (!string.IsNullOrWhiteSpace(text))
            Messages.Add(new ConversationMessage(MessageRole.System, "⚠ " + text.Trim(), at, null, false, false));
    }

    public void Tools(IReadOnlyList<ToolCall> tools, string? narration, DateTime? at)
    {
        if (tools.Count == 0) { Assistant(narration, at); return; }
        Messages.Add(new ConversationMessage(MessageRole.Assistant, $"[Tool: {tools[0].Name}]", at,
            tools[0].Name, true, false, Tools: tools,
            Narration: string.IsNullOrWhiteSpace(narration) ? null : narration.Trim()));
        foreach (var tool in tools)
            if (tool.Id != null) _calls[tool.Id] = tool;
    }

    public bool HasCall(string id) => _calls.ContainsKey(id);

    /// <summary>The earliest call still waiting for its result.</summary>
    public string? NextOpenCall() => _calls.FirstOrDefault(c => c.Value.Result == null).Key;

    public void Result(string? id, string? text, bool isError)
    {
        if (id == null || !_calls.TryGetValue(id, out var call)) return;
        call.Result = SessionMessageReader.Cap((text ?? "").Trim(), SessionMessageReader.MaxToolResultChars);
        call.IsError = isError;
    }

    /// <summary>Swaps in a fuller description of a call already listed.</summary>
    public void Replace(string id, ToolCall call)
    {
        if (!_calls.TryGetValue(id, out var old)) return;
        call.Result = old.Result;
        call.IsError = old.IsError;
        for (int i = Messages.Count - 1; i >= 0; i--)
        {
            if (Messages[i].Tools is not { } tools || !tools.Contains(old)) continue;
            Messages[i] = Messages[i] with { Tools = tools.Select(t => ReferenceEquals(t, old) ? call : t).ToList() };
            break;
        }
        _calls[id] = call;
    }

    /// <summary>Calls the turn moved on from without a result are over, not still running.</summary>
    public void SettleCalls()
    {
        foreach (var call in _calls.Values) call.Result ??= "";
    }

    /// <summary>Drops the last prompts and everything after them, which is what a rewind does.</summary>
    public void DropTurns(int turns)
    {
        while (turns-- > 0 && Messages.FindLastIndex(m => m.Role == MessageRole.User) is >= 0 and var at)
            Messages.RemoveRange(at, Messages.Count - at);
    }

    // ── Tool calls in the shape Chat View draws ──

    public static ToolCall Command(string? id, string? command, string? description = null) =>
        Make("Bash", id, command, new JsonObject { ["command"] = command, ["description"] = description });

    public static ToolCall Read(string? id, string? path) =>
        Make("Read", id, path, new JsonObject { ["file_path"] = path });

    // Cut before serializing: cutting the JSON itself would leave the file name unreadable too
    public static ToolCall Write(string? id, string? path, string? content) =>
        Make("Write", id, path, new JsonObject { ["file_path"] = path, ["content"] = Cut(content) });

    public static ToolCall Edit(string? id, string? path, string? before, string? after) =>
        Make("Edit", id, path, new JsonObject
        {
            ["file_path"] = path, ["old_string"] = Cut(before), ["new_string"] = Cut(after),
        });

    /// <summary>The CLI's step list, from (text, status) pairs with Claude Code's status words.</summary>
    public static ToolCall Todos(string? id, IEnumerable<(string? Text, string? Status)> steps) =>
        Make("TodoWrite", id, null, new JsonObject
        {
            ["todos"] = new JsonArray(steps.Select(s =>
                (JsonNode)new JsonObject { ["content"] = s.Text, ["status"] = s.Status }).ToArray()),
        });

    /// <summary>Any other tool, under its own name and arguments.</summary>
    public static ToolCall Other(string name, string? id, string? detail, JsonElement args) =>
        new(name, OneLine(detail), id, args.ValueKind is JsonValueKind.Object or JsonValueKind.Array
            ? SessionMessageReader.Cap(args.GetRawText(), SessionMessageReader.MaxToolInputChars) : null);

    internal static ToolCall Make(string name, string? id, string? detail, JsonObject input) =>
        new(name, OneLine(detail), id, input.ToJsonString(Readable));

    private static string Cut(string? text) => SessionMessageReader.Cap(text ?? "", SessionMessageReader.MaxToolInputChars);

    private static string? OneLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        text = text.Trim();
        int nl = text.IndexOf('\n');
        if (nl >= 0) text = text[..nl].TrimEnd() + " …";
        return text.Length > 160 ? text[..160] + "…" : text;
    }
}

/// <summary>What one window's CLI is doing, by its own account.</summary>
public sealed class CliSnapshot
{
    public string? ConversationId { get; init; }
    public string? ModelName { get; init; }
    public string? Effort { get; init; }
    public int? ContextUsedPercent { get; init; }
    public RateLimitWindow? FiveHour { get; init; }

    /// <summary>The longer of the plan's windows: weekly, or monthly on some plans.</summary>
    public RateLimitWindow? LongTerm { get; init; }
    public bool Busy { get; init; }
    public string? CycleMode { get; init; }

    /// <summary>A dialog is up: a permission, a folder-trust question, sign-in. An Enter would accept it.</summary>
    public bool NeedsTerminal { get; init; }

    public bool IsWorking => Busy && !NeedsTerminal;

    public AiMode Mode => CycleMode switch
    {
        null or "" or "default" or "interactive" or "normal" => AiMode.Normal,
        "accept-edits" or "auto" or "autopilot" => AiMode.AcceptEdits,
        "plan" => AiMode.Plan,
        "always-approve" or "bypassPermissions" => AiMode.BypassPermissions,
        _ => AiMode.Unknown,
    };

    /// <summary>The mode in the wording Claude Code prints, which is what picks the badge's colour.</summary>
    public string ModeText => CycleMode switch
    {
        "accept-edits" => "accept edits",
        "auto" => "auto mode",
        "autopilot" => "autopilot",
        "plan" => "plan mode",
        _ => "",
    };
}

/// <summary>The running tally a reader keeps while going through a log.</summary>
public sealed class CliState
{
    public string? Model;
    public string? Effort;
    public string? Mode;
    public bool Busy;

    /// <summary>Whether the last reply asked for tools, so that the turn goes on after it.</summary>
    public bool ToolsPending;
    public readonly HashSet<string> OpenPermissions = new();
    public double ContextTokens, ContextWindow;
    public RateLimitWindow? FiveHour, LongTerm;
}

/// <summary>Follows one window's log, reading only what has been appended since the last look.</summary>
public sealed class CliLogMonitor
{
    private readonly CliTranscripts _reader;
    private string? _path;
    private long _offset;
    private CliState _state = new();
    private bool _running;

    public CliLogMonitor(CliTranscripts reader) => _reader = reader;

    // The key hints every one of these CLIs prints under a dialog. Looked for at the bottom of the
    // screen only, where a conversation that merely quotes them does not reach.
    private static readonly Regex DialogHint = new(
        @"press enter to (?:continue|confirm)|enter to select\b.*\besc to cancel|enter or y to trust|waiting for approval",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex PlanHint = new(@"plan mode \(shift\+tab", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>The state as of the last read, with what only the screen shows added in.</summary>
    public CliSnapshot Snapshot(string screen)
    {
        var bottom = string.Join("\n", screen.Split('\n').Where(l => !string.IsNullOrWhiteSpace(l)).TakeLast(6));
        var s = _state;
        return new CliSnapshot
        {
            ModelName = s.Model == null ? null
                : _reader.Models.FirstOrDefault(m => m.Id == s.Model).Name ?? s.Model,
            Effort = s.Effort,
            ContextUsedPercent = s.ContextWindow > 0
                ? (int)Math.Clamp(Math.Round(s.ContextTokens / s.ContextWindow * 100), 0, 100) : null,
            FiveHour = s.FiveHour,
            LongTerm = s.LongTerm,
            Busy = s.Busy,
            // A mode picked before the first prompt is not in any log yet
            CycleMode = PlanHint.IsMatch(bottom) ? "plan" : s.Mode,
            NeedsTerminal = s.OpenPermissions.Count > 0 || DialogHint.IsMatch(bottom),
        };
    }

    /// <summary>Reads on in the background. A call made while one is running is dropped; the next poll catches up.</summary>
    public async void Refresh(string? transcript)
    {
        if (_running) return;
        _running = true;
        try { await Task.Run(() => Read(transcript)); }
        catch (Exception ex) { Debug.WriteLine($"[CliLogMonitor] {ex.Message}"); }
        finally { _running = false; }
    }

    internal void Read(string? transcript)
    {
        var log = transcript == null ? null : _reader.StateLog(transcript);
        if (log != _path) { _path = log; _offset = 0; _state = new CliState(); }
        if (log == null || !File.Exists(log)) return;

        using var stream = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length < _offset) { _offset = 0; _state = new CliState(); }   // rewound or replaced
        if (stream.Length == _offset) return;

        stream.Seek(_offset, SeekOrigin.Begin);
        var buffer = new byte[(int)Math.Min(int.MaxValue / 2, stream.Length - _offset)];
        int read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        int end = Array.LastIndexOf(buffer, (byte)'\n', Math.Max(0, read - 1));
        if (read == 0 || end < 0) return;   // the tail may be a row still being written
        _offset += end + 1;

        foreach (var line in Encoding.UTF8.GetString(buffer, 0, end).Split('\n'))
            if (!string.IsNullOrWhiteSpace(line) && _reader.IsStateLine(line))
                CliTranscripts.ParseRow(line, row => _reader.ReadState(row, _state));
        _reader.ReadStateFiles(transcript!, _state);
    }
}
