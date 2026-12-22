using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Snipyard.Services;

/// <summary>
/// Learns what an Antigravity CLI window is doing from the JSON agy pipes to a custom status line
/// command, so nothing has to be scraped off the screen. Every launch gets a token and a session
/// settings file (--settings, never saved by agy) that points the status line at
/// "Snipyard.exe --statusline-agy {token}"; that process saves the few fields the UI needs under
/// the token, and the window reads them back.
/// </summary>
public static class AntigravityStatus
{
    public const string Flag = "--statusline-agy";

    private static string Folder => Path.Combine(AppPaths.Local, "agy-status");
    private static string SettingsPath(string token) => Path.Combine(Folder, token + ".settings.json");
    private static string StatusPath(string token) => Path.Combine(Folder, token + ".status.json");

    private static readonly JsonDocumentOptions LenientJson = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly Regex TokenPattern = new(@"([0-9a-f]{32})\.settings\.json", RegexOptions.Compiled);

    // ── Launch side ──

    /// <summary>
    /// Adds the relay to a launch's flags. A --settings file already there is merged into this
    /// launch's own copy, since only one is read. Anything unexpected - inline JSON, a missing
    /// file, a status line it sets itself - leaves the flags as they were: the launch matters more.
    /// </summary>
    public static string ApplyToArgs(string extra)
    {
        try
        {
            RemoveStaleFiles();

            var settings = new JsonObject();
            var match = StatusLineRelay.SettingsArgRegex.Match(extra);
            if (match.Success)
            {
                var path = Environment.ExpandEnvironmentVariables(match.Groups["path"].Value);
                if (!File.Exists(path)
                    || JsonNode.Parse(File.ReadAllText(path), documentOptions: LenientJson) is not JsonObject own
                    || own.ContainsKey("statusLine")) return extra;
                settings = own;
            }

            var token = Guid.NewGuid().ToString("N");
            var user = UserStatusLine();
            var statusLine = new JsonObject
            {
                ["type"] = "command",
                ["command"] = RelayCommand(token),
                // The relay prints nothing of its own, so the built-in line has to stay
                ["stack_with_default"] = user == null
                    || user["stack_with_default"] is JsonValue stack && stack.TryGetValue<bool>(out var on) && on,
            };
            if (user?["padding"] is { } padding) statusLine["padding"] = padding.DeepClone();
            settings["statusLine"] = statusLine;

            Directory.CreateDirectory(Folder);
            File.WriteAllText(SettingsPath(token), settings.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

            var flag = $"--settings \"{SettingsPath(token)}\"";
            if (match.Success) return extra[..match.Index] + flag + extra[(match.Index + match.Length)..];
            return string.IsNullOrEmpty(extra) ? flag : $"{extra} {flag}";
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[AntigravityStatus] Left the launch flags unchanged: {ex.Message}");
            return extra;
        }
    }

    /// <summary>The token a launch command carries, or null when it was started without the relay.</summary>
    public static string? TokenFrom(string command) =>
        TokenPattern.Match(command) is { Success: true } m ? m.Groups[1].Value : null;

    /// <summary>agy runs this with "cmd /c" on Windows and "sh -c" elsewhere.</summary>
    private static string RelayCommand(string token)
    {
        var exe = Environment.ProcessPath ?? "";
        return OperatingSystem.IsWindows()
            ? $"\"{exe}\" {Flag} {token}"
            : $"'{exe.Replace("'", "'\\''")}' {Flag} {token}";
    }

    /// <summary>The user's own statusLine block, or null when none is set or it is switched off.</summary>
    private static JsonObject? UserStatusLine()
    {
        try
        {
            var path = Path.Combine(AntigravitySessions.DataFolder, "settings.json");
            if (!File.Exists(path)) return null;
            if ((JsonNode.Parse(File.ReadAllText(path), documentOptions: LenientJson) as JsonObject)?["statusLine"]
                is not JsonObject own) return null;
            if (own["enabled"] is JsonValue enabled && enabled.TryGetValue<bool>(out var on) && !on) return null;
            return own["command"] is JsonValue c && c.TryGetValue<string>(out var command)
                   && !string.IsNullOrWhiteSpace(command) && !command.Contains(Flag, StringComparison.Ordinal)
                ? own : null;
        }
        catch { return null; }
    }

    /// <summary>A month is far past any session that could still be reading its file.</summary>
    private static void RemoveStaleFiles()
    {
        if (!Directory.Exists(Folder)) return;
        foreach (var file in Directory.GetFiles(Folder))
        {
            try { if (File.GetLastWriteTimeUtc(file) < DateTime.UtcNow.AddDays(-30)) File.Delete(file); }
            catch { }
        }
    }

    // ── Relay side: "Snipyard.exe --statusline-agy {token}" ──

    /// <summary>
    /// The fields kept. The payload also names the signed-in account (email, plan), which has no
    /// business in a file of ours.
    /// </summary>
    private static readonly string[] SavedFields =
    {
        "conversation_id", "model", "context_window", "quota", "agent_state", "cycle_mode", "tool_confirmation_pending",
    };

    public static int Run(string token)
    {
        byte[] input;
        try
        {
            using var stdin = Console.OpenStandardInput();
            using var buffer = new MemoryStream();
            stdin.CopyTo(buffer);
            input = buffer.ToArray();
        }
        catch { return 0; }

        try
        {
            // The token names a file, so only the shape ApplyToArgs hands out is accepted
            if (Guid.TryParseExact(token, "N", out _) && JsonNode.Parse(input) is JsonObject payload)
            {
                var kept = new JsonObject();
                foreach (var name in SavedFields)
                    if (payload[name] is { } value) kept[name] = value.DeepClone();
                Directory.CreateDirectory(Folder);
                var temp = $"{StatusPath(token)}.{Environment.ProcessId}.tmp";
                File.WriteAllText(temp, kept.ToJsonString());
                File.Move(temp, StatusPath(token), overwrite: true);
            }
        }
        catch { }   // the next refresh writes it again

        if (UserStatusLine()?["command"]?.GetValue<string>() is { } own)
            StatusLineRelay.RunChained(own, input, viaCmd: OperatingSystem.IsWindows());
        return 0;
    }

    // ── Reading back ──

    private static readonly Dictionary<string, (DateTime Written, CliSnapshot Snapshot)> Cache = new();

    /// <summary>The last snapshot a window reported, or null before the first. UI thread only.</summary>
    public static CliSnapshot? Read(string? token)
    {
        if (token == null) return null;
        Cache.TryGetValue(token, out var seen);
        try
        {
            var file = new FileInfo(StatusPath(token));
            if (!file.Exists) return null;
            if (seen.Snapshot != null && seen.Written == file.LastWriteTimeUtc) return seen.Snapshot;

            using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(stream);
            var snapshot = Parse(doc.RootElement);
            Cache[token] = (file.LastWriteTimeUtc, snapshot);
            return snapshot;
        }
        catch { return seen.Snapshot; }
    }

    internal static CliSnapshot Parse(JsonElement root)
    {
        var model = CliTranscripts.Prop(root, "model");
        double? used = CliTranscripts.Num(CliTranscripts.Prop(root, "context_window"), "used_percentage");
        return new CliSnapshot
        {
            ConversationId = CliTranscripts.Str(root, "conversation_id") is { Length: > 0 } id ? id : null,
            ModelName = CliTranscripts.Str(model, "display_name") ?? CliTranscripts.Str(model, "id"),
            Effort = CliTranscripts.Str(model, "effort"),
            ContextUsedPercent = used is { } pct ? (int)Math.Clamp(Math.Round(pct), 0, 100) : null,
            LongTerm = ReadWeekly(CliTranscripts.Prop(root, "quota")),
            Busy = CliTranscripts.Str(root, "agent_state") is "working" or "tool_use",
            CycleMode = CliTranscripts.Str(root, "cycle_mode"),
            // The folder-trust question comes up while initializing
            NeedsTerminal = CliTranscripts.Prop(root, "tool_confirmation_pending").ValueKind == JsonValueKind.True
                || CliTranscripts.Str(root, "agent_state") is "initializing" or "authenticating",
        };
    }

    /// <summary>The weekly bucket closest to running out; other windows have no meter to go in.</summary>
    private static RateLimitWindow? ReadWeekly(JsonElement quota)
    {
        if (quota.ValueKind != JsonValueKind.Object) return null;
        return quota.EnumerateObject()
            .Where(b => b.Name.Contains("weekly", StringComparison.OrdinalIgnoreCase)
                        && CliTranscripts.Prop(b.Value, "disabled").ValueKind != JsonValueKind.True)
            .Select(b => (Left: CliTranscripts.Num(b.Value, "remaining_fraction"), Bucket: b.Value))
            .Where(b => b.Left != null)
            .OrderBy(b => b.Left)
            .Select(b => new RateLimitWindow
            {
                UtilizationPercent = (int)Math.Clamp(Math.Round((1 - b.Left!.Value) * 100), 0, 100),
                ResetsAt = DateTimeOffset.TryParse(CliTranscripts.Str(b.Bucket, "reset_time"), out var at) ? at : null,
            })
            .FirstOrDefault();
    }
}
