using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Snipyard.Services;

/// <summary>
/// GitHub Copilot CLI: ~/.copilot/session-state/{id}/, with workspace.yaml naming the folder and
/// events.jsonl holding the conversation. Event shapes are in the CLI's own
/// schemas/session-events.schema.json (1.0.83).
/// </summary>
public sealed class CopilotSessions : CliTranscripts
{
    public override string ProviderId => "copilot";
    public override string Root { get; } = Home(".copilot");
    public override string? NewSessionIdFlag => "--session-id";

    /// <summary>The token count is logged, the size of the window it goes into is not.</summary>
    public override bool ReportsContext => false;

    private string StateFolder => Path.Combine(Root, "session-state");

    protected override string? IdOf(string path) => Path.GetFileName(Path.GetDirectoryName(path));

    public override string? FindTranscript(string? sessionId)
    {
        if (!IsSafeId(sessionId)) return null;
        var path = Path.Combine(StateFolder, sessionId!, "events.jsonl");
        return File.Exists(path) ? path : null;
    }

    protected override IEnumerable<Entry> ReadIndex(string? folder)
    {
        if (!Directory.Exists(StateFolder)) yield break;
        foreach (var dir in Directory.EnumerateDirectories(StateFolder))
            if (ReadEntry(dir) is { } entry) yield return entry;
    }

    public override SessionInfo? Get(string sessionId) =>
        IsSafeId(sessionId) ? ReadEntry(Path.Combine(StateFolder, sessionId))?.Info : null;

    /// <summary>Null for a session nothing was said in, which leaves the folder but no name.</summary>
    private static Entry? ReadEntry(string dir)
    {
        try
        {
            var yaml = Path.Combine(dir, "workspace.yaml");
            if (!File.Exists(yaml) || !File.Exists(Path.Combine(dir, "events.jsonl"))) return null;
            var fields = ReadYaml(ReadLines(yaml));
            var cwd = fields.GetValueOrDefault("cwd") ?? "";
            if (FirstLine(fields.GetValueOrDefault("name")) is not { } name) return null;
            return new Entry(
                new SessionInfo(Path.GetFileName(dir), cwd, name, ParseTime(fields.GetValueOrDefault("updated_at"))) { Title = name },
                cwd, ParseTime(fields.GetValueOrDefault("created_at")) ?? DateTime.MinValue);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// shortcut: top-level "key: value" lines and block scalars only, which is all the CLI writes
    /// there; a real parser once it nests.
    /// </summary>
    internal static Dictionary<string, string> ReadYaml(IEnumerable<string> lines)
    {
        var fields = new Dictionary<string, string>();
        string? block = null;
        foreach (var line in lines)
        {
            if (line.StartsWith(' '))
            {
                if (block != null) fields[block] += line.Trim() + "\n";
                continue;
            }
            block = null;
            int colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var (key, value) = (line[..colon], line[(colon + 1)..].Trim());
            if (Regex.IsMatch(value, @"\A[|>][+-]?\z")) { block = key; value = ""; }
            else if (value.Length > 1 && value[0] == '\'' && value[^1] == '\'') value = value[1..^1].Replace("''", "'");
            else if (value.Length > 1 && value[0] == '"' && value[^1] == '"')
                try { value = JsonSerializer.Deserialize<string>(value) ?? value; } catch (JsonException) { }
            fields[key] = value;
        }
        return fields;
    }

    // ── Messages ──

    protected override void ReadRow(JsonElement row, TranscriptBuilder to)
    {
        // A subagent's events share the file but are not part of this conversation
        if (Str(row, "agentId") is { Length: > 0 }) return;
        var at = ParseTime(Str(row, "timestamp"));
        var d = Prop(row, "data");
        switch (Str(row, "type"))
        {
            // A source marks text the CLI put in for the user, such as a skill's body
            case "user.message" when Str(d, "source") is null or "" or "user": to.User(Str(d, "content"), at); break;
            case "assistant.message":
                to.Thinking(Str(d, "reasoningText"), at);
                to.Tools(Items(Prop(d, "toolRequests")).Where(t => Str(t, "name") != "report_intent").Select(ToToolCall).ToList(),
                    Str(d, "content"), at);
                break;
            case "tool.execution_complete":
                var result = Prop(d, "result");
                bool ok = Prop(d, "success").ValueKind != JsonValueKind.False;
                to.Result(Str(d, "toolCallId"), ok ? Str(result, "content") : Str(Prop(d, "error"), "message") ?? Str(result, "content"), !ok);
                break;
            case "session.error": to.Error(Str(d, "message"), at); break;
            case "abort" or "session.shutdown": to.SettleCalls(); break;
        }
    }

    private static ToolCall ToToolCall(JsonElement request)
    {
        var id = Str(request, "toolCallId");
        var name = Str(request, "name") ?? "tool";
        var args = Prop(request, "arguments");
        var path = Str(args, "path");
        return name switch
        {
            "powershell" or "bash" => TranscriptBuilder.Command(id, Str(args, "command"), Str(args, "description")),
            "view" => TranscriptBuilder.Read(id, path),
            "create" => TranscriptBuilder.Write(id, path, Str(args, "file_text")),
            "edit" => TranscriptBuilder.Edit(id, path, Str(args, "old_str"), Str(args, "new_str")),
            _ => TranscriptBuilder.Other(name, id, Str(request, "intentionSummary") ?? Str(args, "pattern") ?? path, args),
        };
    }

    // ── State ──

    public override bool IsStateLine(string line) =>
        !line.StartsWith("{\"type\":\"hook.", StringComparison.Ordinal) && !line.StartsWith("{\"type\":\"model.", StringComparison.Ordinal);

    public override void ReadState(JsonElement row, CliState state)
    {
        if (Str(row, "agentId") is { Length: > 0 }) return;
        var d = Prop(row, "data");
        switch (Str(row, "type"))
        {
            case "session.start" or "session.resume":
                state.Model = Concrete(Str(d, "selectedModel")) ?? state.Model;
                state.Effort = Str(d, "reasoningEffort") ?? state.Effort;
                break;
            case "session.model_change":
                state.Model = Concrete(Str(d, "newModel")) ?? state.Model;
                state.Effort = Str(d, "reasoningEffort");
                break;
            case "session.auto_mode_resolved": state.Model = Str(d, "chosenModel") ?? state.Model; break;
            case "session.mode_changed": state.Mode = Str(d, "newMode"); break;
            case "user.message" or "assistant.turn_start": state.Busy = true; break;
            case "assistant.message":
                state.Model = Str(d, "model") ?? state.Model;
                state.ToolsPending = Items(Prop(d, "toolRequests")).Any();
                break;
            case "assistant.turn_end": state.Busy = state.ToolsPending; break;
            case "permission.requested": if (Str(d, "requestId") is { } asked) state.OpenPermissions.Add(asked); break;
            case "permission.completed": if (Str(d, "requestId") is { } done) state.OpenPermissions.Remove(done); break;
            case "abort" or "session.error" or "session.shutdown":
                state.Busy = false;
                state.OpenPermissions.Clear();
                break;
        }
    }

    /// <summary>"auto" leaves the choice open; the model it settles on comes in its own event.</summary>
    private static string? Concrete(string? model) => model is null or "auto" ? null : model;

    protected override List<(string Id, string Name)> ReadModels(string exe) =>
        ParseModels(ProcessRunner.Run(exe, Home(), "", 30_000, null, "help", "config").StdOut);

    /// <summary>The quoted names listed under the `model` setting in "copilot help config".</summary>
    internal static List<(string Id, string Name)> ParseModels(string help)
    {
        var section = Regex.Match(help, @"^ *`model`:.*\r?\n((?: *- ""[^""\r\n]+"".*(?:\r?\n|\z))+)", RegexOptions.Multiline);
        return Regex.Matches(section.Groups[1].Value, "\"([A-Za-z0-9._-]+)\"").Select(m => (m.Groups[1].Value, m.Groups[1].Value))
            .Prepend(("auto", "auto")).Where(_ => section.Success).ToList();
    }
}
