using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Snipyard.Services;

/// <summary>
/// Codex CLI: one rollout file per conversation, ~/.codex/sessions/yyyy/mm/dd/rollout-{time}-{id}.jsonl,
/// whose first line names the folder. Format as of codex 0.144.
/// </summary>
public sealed class CodexSessions : CliTranscripts
{
    public override string ProviderId => "codex";
    public override string Root { get; } = Home(".codex");
    public override string EffortFlag(string level) => "-c model_reasoning_effort=" + level;

    private string SessionsFolder => Path.Combine(Root, "sessions");

    private sealed record Head(string Id, string Cwd, DateTime Created);

    // The first line never changes, and it is long: it carries the whole system prompt
    private readonly ConcurrentDictionary<string, Head?> _heads = new();
    private readonly ConcurrentDictionary<string, string> _paths = new();

    protected override string? IdOf(string path) =>
        Path.GetFileNameWithoutExtension(path) is { Length: > 36 } name && Guid.TryParse(name[^36..], out _) ? name[^36..] : null;

    public override string? FindTranscript(string? sessionId)
    {
        if (!IsSafeId(sessionId)) return null;
        if (_paths.TryGetValue(sessionId!, out var known) && File.Exists(known)) return known;
        if (!Directory.Exists(SessionsFolder)) return null;
        var path = Directory.EnumerateFiles(SessionsFolder, $"rollout-*-{sessionId}.jsonl", SearchOption.AllDirectories).FirstOrDefault();
        if (path != null) _paths[sessionId!] = path;
        return path;
    }

    protected override IEnumerable<Entry> ReadIndex(string? folder)
    {
        if (!Directory.Exists(SessionsFolder)) yield break;
        var names = ReadNames();
        var target = folder == null ? null : NormalizePath(folder);
        foreach (var path in Directory.EnumerateFiles(SessionsFolder, "rollout-*.jsonl", SearchOption.AllDirectories))
            if (ReadHead(path) is { } head && (target == null || SamePath(NormalizePath(head.Cwd), target)))
                yield return ToEntry(path, head, names);
    }

    public override SessionInfo? Get(string sessionId) =>
        FindTranscript(sessionId) is { } path && ReadHead(path) is { } head ? ToEntry(path, head, ReadNames()).Info : null;

    private static Entry ToEntry(string path, Head head, Dictionary<string, string> names) =>
        new(new SessionInfo(head.Id, head.Cwd, FirstPrompt(path), File.GetLastWriteTime(path))
            { Title = names.GetValueOrDefault(head.Id) }, head.Cwd, head.Created);

    /// <summary>Null for a session "codex resume" would not list: one run by exec, an MCP client or an agent.</summary>
    private Head? ReadHead(string path)
    {
        if (_heads.TryGetValue(path, out var known)) return known;
        Head? head = null;
        bool complete = false;
        try
        {
            if (ReadLines(path).FirstOrDefault() is { } line)
                ParseRow(line, row =>
                {
                    complete = true;
                    var p = Prop(row, "payload");
                    if (Str(row, "type") == "session_meta" && Str(p, "id") is { } id && id == IdOf(path)
                        && Str(p, "source") is "cli" or "vscode")
                        head = new Head(id, Str(p, "cwd") ?? "", ParseTime(Str(p, "timestamp")) ?? File.GetCreationTime(path));
                });
        }
        catch (IOException) { }
        if (complete) _heads[path] = head;
        return head;
    }

    private static string? FirstPrompt(string path)
    {
        string? prompt = null;
        try
        {
            // The first prompt follows the preamble; a session without one near the top has none
            foreach (var line in ReadLines(path).Take(60))
            {
                if (!line.Contains("\"user_message\"")) continue;
                ParseRow(line, row => prompt = Str(Prop(row, "payload"), "message"));
                if (prompt != null) break;
            }
        }
        catch (IOException) { }
        return FirstLine(prompt);
    }

    /// <summary>Names given by /rename or generated, the last line for an id winning.</summary>
    private Dictionary<string, string> ReadNames()
    {
        var names = new Dictionary<string, string>();
        var path = Path.Combine(Root, "session_index.jsonl");
        try
        {
            if (File.Exists(path))
                foreach (var line in ReadLines(path))
                    ParseRow(line, row =>
                    {
                        if (Str(row, "id") is { } id && Str(row, "thread_name") is { Length: > 0 } name) names[id] = name;
                    });
        }
        catch (IOException) { }
        return names;
    }

    // ── Messages ──

    protected override void ReadRow(JsonElement row, TranscriptBuilder to)
    {
        var at = ParseTime(Str(row, "timestamp"));
        var p = Prop(row, "payload");
        var id = Str(p, "call_id");
        switch (Str(row, "type"), Str(p, "type"))
        {
            // The response_item of role user also carries what Codex adds to the prompt; this is the prompt alone
            case ("event_msg", "user_message"): to.User(Str(p, "message"), at); break;
            case ("event_msg", "error"): to.Error(Str(p, "message"), at); break;
            case ("event_msg", "turn_aborted" or "task_complete"): to.SettleCalls(); break;
            case ("event_msg", "thread_rolled_back"): to.DropTurns((int)(Num(p, "num_turns") ?? 0)); break;
            case ("response_item", "message") when Str(p, "role") == "assistant": to.Assistant(Text(Prop(p, "content")), at); break;
            case ("response_item", "reasoning"): to.Thinking(Text(Prop(p, "summary")), at); break;
            case ("response_item", "custom_tool_call"):
                to.Tools(new[] { FromScript(id, Str(p, "name") ?? "tool", Str(p, "input") ?? "") }, null, at);
                break;
            case ("response_item", "function_call"):
                to.Tools(new[] { FromFunction(id, Str(p, "name") ?? "tool", Str(p, "arguments") ?? "") }, null, at);
                break;
            case ("response_item", "function_call_output" or "custom_tool_call_output"):
                var output = Prop(p, "output");
                var text = output.ValueKind == JsonValueKind.String ? output.GetString()! : Text(output);
                to.Result(id, OutputHeader.Replace(text, ""), Failed.IsMatch(text));
                break;
        }
    }

    private static readonly Regex OutputHeader = new(
        @"\A(?:Script completed\s+Wall time [^\n]*\s+Output:\s*)?(?:Exit code: 0\s+Wall time: [^\n]*\s+Output:\s*)?", RegexOptions.Compiled);

    private static readonly Regex Failed = new(@"\AScript failed\b|(?:\A|\n)Exit code: (?!0\b)-?\d+\s*\nWall time", RegexOptions.Compiled);

    private static string Text(JsonElement parts) =>
        string.Join("\n", Items(parts).Select(x => Str(x, "text")).Where(t => !string.IsNullOrEmpty(t)));

    private static readonly Regex ShellInScript = new(
        @"tools\.(?:shell_command|exec_command|shell)\(\s*\{[^}]*?\b(?:command|cmd)""?\s*:\s*(""(?:[^""\\]|\\.)*"")", RegexOptions.Compiled);

    private static readonly Regex PatchedFile = new(@"\*\*\* (?:Add|Update|Delete) File: ([^\r\n""\\]+(?:\\\\?[^\r\n""\\n][^\r\n""\\]*)*)", RegexOptions.Compiled);

    /// <summary>
    /// Codex runs its tools from a small script ("exec"), so the command or patch has to be found
    /// inside it. A script of any other kind is shown as it is.
    /// </summary>
    private static ToolCall FromScript(string? id, string name, string script)
    {
        var commands = ShellInScript.Matches(script).Select(m => Unquote(m.Groups[1].Value)).Where(c => c != null).ToList();
        if (commands.Count > 0) return TranscriptBuilder.Command(id, string.Join("\n", commands));
        var patched = PatchedFile.Match(script);
        return TranscriptBuilder.Make(patched.Success ? "apply_patch" : name, id,
            patched.Success ? patched.Groups[1].Value : script,
            new JsonObject { ["input"] = SessionMessageReader.Cap(script, SessionMessageReader.MaxToolInputChars) });
    }

    private static string? Unquote(string literal)
    {
        try { return JsonSerializer.Deserialize<string>(literal); }
        catch (JsonException) { return null; }   // an escape JavaScript has and JSON has not
    }

    private static ToolCall FromFunction(string? id, string name, string arguments)
    {
        ToolCall? call = null;
        ParseRow(arguments, args =>
        {
            var command = Prop(args, "command") is { ValueKind: not JsonValueKind.Undefined } c ? c : Prop(args, "cmd");
            if (name is "shell" or "shell_command" or "exec_command" && command.ValueKind != JsonValueKind.Undefined)
                call = TranscriptBuilder.Command(id, command.ValueKind == JsonValueKind.String ? command.GetString()
                    : string.Join(" ", Items(command).Select(x => x.ToString())));
            else if (name == "update_plan")
                call = TranscriptBuilder.Todos(id, Items(Prop(args, "plan")).Select(s => (Str(s, "step"), Str(s, "status"))).ToList());
            else
                call = TranscriptBuilder.Other(name, id, null, args);
        });
        return call ?? TranscriptBuilder.Other(name, id, arguments, default);
    }

    // ── State ──

    public override bool IsStateLine(string line) =>
        line.AsSpan(0, Math.Min(line.Length, 160)) is var head
        && (head.Contains("\"event_msg\"", StringComparison.Ordinal) || head.Contains("\"turn_context\"", StringComparison.Ordinal));

    public override void ReadState(JsonElement row, CliState state)
    {
        var p = Prop(row, "payload");
        if (Str(row, "type") == "turn_context")
        {
            state.Model = Str(p, "model") ?? state.Model;
            ReadMode(Prop(p, "collaboration_mode"), state);
            state.Effort = Str(p, "effort") ?? state.Effort;
            return;
        }
        switch (Str(p, "type"))
        {
            case "task_started": state.Busy = true; break;
            case "task_complete" or "turn_aborted": state.Busy = false; break;
            case "thread_settings_applied":
                var settings = Prop(p, "thread_settings");
                state.Model = Str(settings, "model") ?? state.Model;
                state.Effort = Str(settings, "reasoning_effort") ?? state.Effort;
                ReadMode(Prop(settings, "collaboration_mode"), state);
                break;
            case "token_count":
                var info = Prop(p, "info");
                if (Num(Prop(info, "last_token_usage"), "input_tokens") is { } used) state.ContextTokens = used;
                if (Num(info, "model_context_window") is { } window) state.ContextWindow = window;
                var limits = Prop(p, "rate_limits");
                if (limits.ValueKind != JsonValueKind.Object) break;
                state.FiveHour = state.LongTerm = null;
                foreach (var name in new[] { "primary", "secondary" })
                    if (ReadLimit(Prop(limits, name)) is { } limit)
                    {
                        if (limit.Length <= TimeSpan.FromHours(5)) state.FiveHour = limit;
                        else state.LongTerm = limit;
                    }
                break;
        }
    }

    private static void ReadMode(JsonElement mode, CliState state)
    {
        state.Mode = Str(mode, "mode") ?? state.Mode;
        state.Effort = Str(Prop(mode, "settings"), "reasoning_effort") ?? state.Effort;
    }

    private static RateLimitWindow? ReadLimit(JsonElement limit) =>
        Num(limit, "used_percent") is { } used && Num(limit, "window_minutes") is { } minutes
            ? new RateLimitWindow
            {
                UtilizationPercent = (int)Math.Clamp(Math.Round(used), 0, 100),
                ResetsAt = Num(limit, "resets_at") is { } at ? DateTimeOffset.FromUnixTimeSeconds((long)at) : null,
                Length = TimeSpan.FromMinutes(minutes),
            }
            : null;

    protected override List<(string Id, string Name)> ReadModels(string exe)
    {
        var models = new List<(string, string)>();
        var path = Path.Combine(Root, "models_cache.json");
        if (File.Exists(path))
            ParseRow(ReadText(path), root =>
            {
                foreach (var m in Items(Prop(root, "models")))
                    if (Str(m, "slug") is { } id && Str(m, "visibility") == "list")
                        models.Add((id, Str(m, "display_name") ?? id));
            });
        return models;
    }
}
