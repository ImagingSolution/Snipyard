using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Snipyard.Services;

/// <summary>
/// Grok CLI: ~/.grok/sessions/{encoded folder}/{id}/, with summary.json as the index entry,
/// updates.jsonl as the conversation (Agent Client Protocol session updates) and events.jsonl for
/// the turn lifecycle. Written from the CLI's bundled docs and the field names in grok 1.0.30.
/// </summary>
public sealed class GrokSessions : CliTranscripts
{
    public override string ProviderId => "grok";
    public override string Root { get; } = Home(".grok");
    public override string? NewSessionIdFlag => "--session-id";
    public override bool HasEffortCommand => true;

    private string SessionsFolder => Path.Combine(Root, "sessions");

    protected override string? IdOf(string path) => Path.GetFileName(Path.GetDirectoryName(path));

    /// <summary>The group folder's name is an encoding of the path, so it is searched rather than rebuilt.</summary>
    private string? SessionFolder(string? id) => IsSafeId(id) && Directory.Exists(SessionsFolder)
        ? Directory.EnumerateDirectories(SessionsFolder).Select(g => Path.Combine(g, id!)).FirstOrDefault(Directory.Exists) : null;

    public override string? FindTranscript(string? sessionId) =>
        SessionFolder(sessionId) is { } dir && Path.Combine(dir, "updates.jsonl") is var path && File.Exists(path) ? path : null;

    protected override IEnumerable<Entry> ReadIndex(string? folder)
    {
        if (!Directory.Exists(SessionsFolder)) yield break;
        foreach (var dir in Directory.EnumerateDirectories(SessionsFolder).SelectMany(Directory.EnumerateDirectories))
            if (ReadEntry(dir) is { } entry) yield return entry;
    }

    public override SessionInfo? Get(string sessionId) => SessionFolder(sessionId) is { } dir ? ReadEntry(dir)?.Info : null;

    /// <summary>Null for a hidden session and for one nothing was said in, which has no title.</summary>
    private static Entry? ReadEntry(string dir)
    {
        Entry? entry = null;
        ReadJson(Path.Combine(dir, "summary.json"), s =>
        {
            var title = Str(s, "generated_title") is { Length: > 0 } t ? t : Str(s, "session_summary");
            if (string.IsNullOrWhiteSpace(title) || IsTrue(s, "hidden")) return;
            var cwd = Str(Prop(s, "info"), "cwd") ?? "";
            entry = new Entry(
                new SessionInfo(Path.GetFileName(dir), cwd, FirstLine(title), ParseTime(Str(s, "updated_at"))) { Title = FirstLine(title) },
                cwd, ParseTime(Str(s, "created_at")) ?? DateTime.MinValue);
        });
        return entry;
    }

    private static void ReadJson(string path, Action<JsonElement> read)
    {
        try { if (File.Exists(path)) ParseRow(ReadText(path), read); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // ── Messages ──

    protected override void ReadRow(JsonElement row, TranscriptBuilder to)
    {
        var at = Num(row, "timestamp") is { } seconds ? DateTimeOffset.FromUnixTimeSeconds((long)seconds).LocalDateTime : (DateTime?)null;
        var u = Prop(Prop(row, "params"), "update");
        var text = Str(Prop(u, "content"), "text");
        switch (Str(u, "sessionUpdate"))
        {
            case "user_message_chunk": Append(to, MessageRole.User, false, text, at); break;
            case "agent_message_chunk": Append(to, MessageRole.Assistant, false, text, at); break;
            case "agent_thought_chunk": Append(to, MessageRole.Assistant, true, text, at); break;
            case "plan":
                to.Tools(new[] { TranscriptBuilder.Todos(null, Items(Prop(u, "entries")).Select(e => (Str(e, "content"), Str(e, "status"))).ToList()) }, null, at);
                to.Messages[^1].Tools![0].Result = "";
                break;
            case "tool_call" or "tool_call_update" when Str(u, "toolCallId") is { } id:
                if (!to.HasCall(id)) to.Tools(new[] { ToToolCall(id, u) }, null, at);
                else if (Prop(u, "rawInput").ValueKind == JsonValueKind.Object) to.Replace(id, ToToolCall(id, u));
                if (Str(u, "status") is "completed" or "failed")
                    to.Result(id, ContentText(u), Str(u, "status") == "failed");
                break;
        }
    }

    /// <summary>A message is logged in chunks; one that continues the last message is joined to it.</summary>
    private static void Append(TranscriptBuilder to, MessageRole role, bool thinking, string? text, DateTime? at)
    {
        if (string.IsNullOrEmpty(text)) return;
        if (to.Messages.Count > 0 && to.Messages[^1] is { IsToolUse: false } last && last.Role == role && last.IsThinking == thinking)
            to.Messages[^1] = last with { Text = last.Text + text };
        else
        {
            if (role == MessageRole.User) to.SettleCalls();
            to.Messages.Add(new ConversationMessage(role, text, at, null, false, thinking));
        }
    }

    private static ToolCall ToToolCall(string id, JsonElement u)
    {
        var input = Prop(u, "rawInput");
        var title = Str(u, "title");
        var path = Str(input, "file_path") ?? Str(input, "path") ?? Str(input, "target_file")
            ?? Items(Prop(u, "locations")).Select(l => Str(l, "path")).FirstOrDefault();
        var diff = Items(Prop(u, "content")).FirstOrDefault(c => Str(c, "type") == "diff");
        if (diff.ValueKind == JsonValueKind.Object)
            return TranscriptBuilder.Edit(id, Str(diff, "path") ?? path, Str(diff, "oldText"), Str(diff, "newText"));
        return Str(u, "kind") switch
        {
            "execute" => TranscriptBuilder.Command(id, Str(input, "command") ?? title, Str(input, "description")),
            "read" when path != null => TranscriptBuilder.Read(id, path),
            _ => TranscriptBuilder.Other(title ?? "tool", id, path, input),
        };
    }

    private static string ContentText(JsonElement u)
    {
        var sb = new StringBuilder();
        foreach (var c in Items(Prop(u, "content")))
            if (Str(Prop(c, "content"), "text") is { } text) sb.AppendLine(text);
        return sb.Length > 0 ? sb.ToString()
            : Prop(u, "rawOutput") is { ValueKind: not JsonValueKind.Undefined and not JsonValueKind.Null } raw ? raw.ToString() : "";
    }

    // ── State ──

    public override string StateLog(string transcript) => Path.Combine(Path.GetDirectoryName(transcript)!, "events.jsonl");

    public override void ReadState(JsonElement row, CliState state)
    {
        switch (Str(row, "type"))
        {
            case "turn_started":
                state.Busy = true;
                state.Model = Str(row, "model_id") ?? state.Model;
                break;
            case "turn_ended":
                state.Busy = false;
                state.OpenPermissions.Clear();
                break;
            // One dialog at a time, and the id's name in these rows is not known for certain
            case "permission_requested": state.OpenPermissions.Add("open"); break;
            case "permission_resolved": state.OpenPermissions.Clear(); break;
        }
    }

    public override void ReadStateFiles(string transcript, CliState state)
    {
        var dir = Path.GetDirectoryName(transcript)!;
        ReadJson(Path.Combine(dir, "summary.json"), s =>
        {
            state.Model = Str(s, "current_model_id") ?? state.Model;
            state.Effort = Str(s, "reasoning_effort") ?? state.Effort;
        });
        ReadJson(Path.Combine(dir, "signals.json"), s =>
        {
            state.ContextTokens = Num(s, "contextTokensUsed") ?? state.ContextTokens;
            state.ContextWindow = Num(s, "contextWindowTokens") ?? state.ContextWindow;
        });
    }

    /// <summary>"grok models" lists them as "  * id (default)" and "  - id", signed in or not.</summary>
    protected override List<(string Id, string Name)> ReadModels(string exe) =>
        Regex.Matches(ProcessRunner.Run(exe, Home(), "", 30_000, null, "models").StdOut, @"^\s*[*-] ([A-Za-z0-9._:/-]+)", RegexOptions.Multiline)
            .Select(m => (m.Groups[1].Value, m.Groups[1].Value)).ToList();
}
