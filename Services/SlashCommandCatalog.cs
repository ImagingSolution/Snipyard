using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Snipyard.Services;

public record SlashCommand(string Name, string Description, string DescriptionJa, bool NeedsArgument = false);

/// <summary>
/// Lists slash commands for the active AI CLI, so the UI can offer completion/help without
/// the user having to remember them. Built-ins are hard-coded per provider; a user can extend
/// or override them via %AppData%\Snipyard\slashcommands.json without a rebuild.
/// </summary>
public static class SlashCommandCatalog
{
    private static readonly string OverridesFile = Path.Combine(CliProviderService.ConfigFolderPath, "slashcommands.json");

    // Order is deliberate (most-used first) and preserved as-is - the catalog is not re-sorted.
    private static readonly List<SlashCommand> ClaudeBuiltins = new()
    {
        new("/help", "Show available commands and usage help.", "利用可能なコマンドと使い方を表示します。"),
        new("/clear", "Clear the conversation history and start a fresh context.", "会話履歴をクリアして新しいコンテキストを開始します。"),
        new("/compact", "Summarize the conversation so far to free up context space.", "これまでの会話を要約し、コンテキストの空き容量を増やします。"),
        new("/model", "Switch the Claude model used for this session.", "このセッションで使用する Claude モデルを切り替えます。"),
        new("/init", "Generate or update a CLAUDE.md file for this project.", "このプロジェクト用の CLAUDE.md を生成・更新します。"),
        new("/review", "Ask Claude to review code, a pull request, or the current changes.", "コードや Pull Request、現在の変更をレビューさせます。"),
        new("/code-review", "Review the current diff, a pull request, or a path for correctness bugs.", "現在の差分や Pull Request、パスのコードをレビューし、不具合を検出します。"),
        new("/simplify", "Suggest simplifications and cleanups for the current diff.", "現在の差分に対する簡潔化・整理の提案を行います。"),
        new("/security-review", "Review the current diff for security vulnerabilities.", "現在の差分にセキュリティ上の脆弱性がないかレビューします。"),
        new("/verify", "Generate and run tests to verify the current diff or PR.", "現在の差分や PR に対してテストを生成・実行して検証します。"),
        new("/agents", "Manage the subagents available to this session.", "このセッションで使えるサブエージェントを管理します。"),
        new("/plan", "Enter plan mode to design an approach before making changes.", "変更を加える前にプランモードへ入り、実装方針を設計します。"),
        new("/effort", "Set the reasoning effort level (low/medium/high/xhigh/max).", "推論のエフォートレベル（low/medium/high/xhigh/max）を設定します。"),
        new("/mcp", "View and manage connected MCP servers.", "接続中の MCP サーバーを表示・管理します。"),
        new("/config", "View or change Claude Code settings.", "Claude Code の設定を表示・変更します。"),
        new("/cost", "Show token usage and an estimated cost for this session.", "このセッションのトークン使用量と概算コストを表示します。"),
        new("/status", "Show account, model, and connection status.", "アカウント・モデル・接続状況を表示します。"),
        new("/memory", "Edit the project or user memory files.", "プロジェクト/ユーザーのメモリファイルを編集します。"),
        new("/resume", "Resume a previous conversation.", "過去の会話を再開します。"),
        new("/rewind", "Roll the conversation and/or files back to an earlier point.", "会話やファイルを以前の状態に巻き戻します。"),
        new("/context", "Show what is currently taking up the context window.", "コンテキストウィンドウの使用内訳を表示します。"),
        new("/diff", "Review the changes in the working tree.", "作業ツリーの変更内容をレビューします。"),
        new("/cd", "Move the session to a new working directory.", "セッションの作業ディレクトリを変更します。", NeedsArgument: true),
        new("/todos", "List, complete, or create todos for this session.", "このセッションの Todo を一覧・完了・作成します。"),
        new("/permissions", "View or edit tool permission rules.", "ツールの許可ルールを表示・編集します。"),
        new("/hooks", "View or manage configured hooks.", "設定済みのフックを表示・管理します。"),
        new("/doctor", "Check the Claude Code installation for problems.", "Claude Code のインストール状態を診断します。"),
        new("/login", "Sign in to your Claude account.", "Claude アカウントにサインインします。"),
        new("/logout", "Sign out of the current account.", "現在のアカウントからサインアウトします。"),
        new("/exit", "Exit Claude Code.", "Claude Code を終了します。"),
        new("/vim", "Toggle Vim key bindings for input.", "入力の Vim キーバインドを切り替えます。"),
        new("/terminal-setup", "Configure terminal integration (e.g. Shift+Enter for newline).", "ターミナル連携を設定します（例: Shift+Enter での改行）。"),
        new("/output-style", "Switch the output style used for responses.", "応答に使用する出力スタイルを切り替えます。"),
        new("/ide", "Manage IDE integration and show its status.", "IDE 連携を管理し、状態を表示します。"),
        new("/add-dir", "Add an additional working directory to this session.", "このセッションに作業ディレクトリを追加します。", NeedsArgument: true),
        new("/export", "Export the current conversation to a file.", "現在の会話をファイルへ書き出します。"),
        new("/release-notes", "Show the latest Claude Code release notes.", "最新の Claude Code リリースノートを表示します。"),
        new("/upgrade", "Show available Claude Code version upgrades.", "利用可能な Claude Code のアップグレードを表示します。"),
        new("/bug", "Report a bug or share this session with Anthropic.", "バグ報告やこのセッションの共有を行います。"),
        new("/privacy-settings", "Manage what data Claude Code saves and sends.", "Claude Code が保存・送信するデータを管理します。"),
    };

    // From https://antigravity.google/docs/cli/reference (agy 1.6.2)
    private static readonly List<SlashCommand> AntigravityBuiltins = new()
    {
        new("/help", "Show available commands and shortcuts.", "利用可能なコマンドとショートカットを表示します。"),
        new("/clear", "Clear the conversation and start a fresh context.", "会話をクリアして新しいコンテキストを開始します。"),
        new("/compact", "Summarize the conversation so far to free up context space.", "これまでの会話を要約し、コンテキストの空き容量を増やします。"),
        new("/model", "Choose the model.", "使用するモデルを選択します。"),
        new("/effort", "Set the reasoning effort level.", "推論のエフォートレベルを設定します。"),
        new("/plan", "Explore the code and draft an implementation plan to review.", "コードを調査し、レビュー用の実装計画を作成します。"),
        new("/resume", "Resume a previous conversation.", "過去の会話を再開します。"),
        new("/rewind", "Roll the conversation and its file changes back to an earlier message.", "会話とファイルの変更を以前のメッセージまで巻き戻します。"),
        new("/fork", "Branch the conversation into a new session.", "会話を新しいセッションへ分岐します。"),
        new("/rename", "Rename the conversation.", "会話の名前を変更します。", NeedsArgument: true),
        new("/context", "Show what is taking up the context window.", "コンテキストウィンドウの使用内訳を表示します。"),
        new("/usage", "Show the remaining model quota.", "モデルの残りクォータを表示します。"),
        new("/diff", "View changes in the interactive diff viewer.", "変更内容を差分ビューアーで表示します。"),
        new("/artifact", "Open the artifact review panel.", "成果物のレビューパネルを開きます。"),
        new("/btw", "Ask a side question without interrupting the conversation.", "会話を中断せずに別の質問をします。", NeedsArgument: true),
        new("/goal", "Work autonomously until the goal is verified complete.", "目標の達成を確認するまで自律的に作業します。", NeedsArgument: true),
        new("/grill-me", "Have the agent interview you before it starts work.", "作業を始める前にエージェントから質問を受けます。"),
        new("/agents", "Switch agents and watch background subagents.", "エージェントの切り替えとサブエージェントの確認を行います。"),
        new("/tasks", "Watch background tasks.", "バックグラウンドタスクを確認します。"),
        new("/mcp", "Manage MCP servers.", "MCP サーバーを管理します。"),
        new("/skills", "Browse the loaded skills.", "読み込まれているスキルを一覧します。"),
        new("/plugin", "Manage plugins.", "プラグインを管理します。"),
        new("/hooks", "Browse the active hooks.", "有効なフックを一覧します。"),
        new("/permissions", "Manage tool permissions.", "ツールの許可設定を管理します。"),
        new("/config", "Open the settings editor.", "設定エディターを開きます。"),
        new("/add-dir", "Add a directory to the workspace.", "ワークスペースにディレクトリを追加します。", NeedsArgument: true),
        new("/copy", "Copy the last response.", "直前の応答をコピーします。"),
        new("/changelog", "Show the release notes.", "リリースノートを表示します。"),
        new("/logout", "Sign out of the current account.", "現在のアカウントからサインアウトします。"),
        new("/exit", "Exit Antigravity CLI.", "Antigravity CLI を終了します。"),
    };

    // From the command table in codex 0.144.5
    private static readonly List<SlashCommand> CodexBuiltins = new()
    {
        new("/new", "Start a new chat.", "新しい会話を開始します。"),
        new("/clear", "Clear the terminal and start a new chat.", "画面をクリアして新しい会話を開始します。"),
        new("/compact", "Summarize the conversation to free up context space.", "会話を要約し、コンテキストの空き容量を増やします。"),
        new("/model", "Choose the model and reasoning effort.", "モデルと推論のエフォートを選択します。"),
        new("/plan", "Switch to Plan mode.", "プランモードに切り替えます。"),
        new("/permissions", "Choose what Codex is allowed to do.", "Codex に許可する操作を選択します。"),
        new("/review", "Review the current changes and find issues.", "現在の変更をレビューし、問題点を探します。"),
        new("/diff", "Show the git diff, including untracked files.", "未追跡ファイルを含む git の差分を表示します。"),
        new("/resume", "Resume a saved chat.", "保存された会話を再開します。"),
        new("/fork", "Fork the current chat.", "現在の会話を分岐します。"),
        new("/rename", "Rename the current chat.", "現在の会話の名前を変更します。"),
        new("/status", "Show the session configuration and token usage.", "セッションの設定とトークン使用量を表示します。"),
        new("/usage", "Show account usage.", "アカウントの使用量を表示します。"),
        new("/goal", "Set or view the goal of a long-running task.", "長時間タスクの目標を設定・表示します。"),
        new("/side", "Start a side conversation.", "本筋とは別の会話を始めます。"),
        new("/init", "Create an AGENTS.md file with instructions for Codex.", "Codex 向けの AGENTS.md を作成します。"),
        new("/mention", "Mention a file.", "ファイルを参照します。"),
        new("/skills", "Use skills.", "スキルを使用します。"),
        new("/mcp", "List the configured MCP tools.", "設定済みの MCP ツールを一覧します。"),
        new("/plugins", "Browse plugins.", "プラグインを一覧します。"),
        new("/hooks", "View and manage hooks.", "フックを表示・管理します。"),
        new("/ps", "List background terminals.", "バックグラウンドのターミナルを一覧します。"),
        new("/copy", "Copy the last response as Markdown.", "直前の応答を Markdown でコピーします。"),
        new("/logout", "Log out of Codex.", "Codex からログアウトします。"),
        new("/quit", "Exit Codex.", "Codex を終了します。"),
    };

    // From "copilot help commands" (1.0.83)
    private static readonly List<SlashCommand> CopilotBuiltins = new()
    {
        new("/help", "Show help for interactive commands.", "コマンドのヘルプを表示します。"),
        new("/new", "Start a new conversation.", "新しい会話を開始します。"),
        new("/clear", "Abandon this session and start fresh.", "このセッションを破棄して新しく始めます。"),
        new("/compact", "Summarize the conversation to free up context space.", "会話を要約し、コンテキストの空き容量を増やします。"),
        new("/model", "Select the model.", "使用するモデルを選択します。"),
        new("/plan", "Create an implementation plan before coding.", "実装の前に計画を作成します。"),
        new("/autopilot", "Toggle autopilot mode.", "オートパイロットモードを切り替えます。"),
        new("/permissions", "Switch between permission modes.", "許可モードを切り替えます。"),
        new("/resume", "Switch to a different session.", "別のセッションに切り替えます。"),
        new("/rename", "Rename the session.", "セッションの名前を変更します。"),
        new("/fork", "Fork the session into a new one.", "セッションを新しいセッションへ分岐します。"),
        new("/rewind", "Rewind the last turn and revert its file changes.", "直前のターンを巻き戻し、ファイルの変更を元に戻します。"),
        new("/context", "Show what is taking up the context window.", "コンテキストウィンドウの使用内訳を表示します。"),
        new("/usage", "Show session usage.", "セッションの使用状況を表示します。"),
        new("/session", "View and manage sessions.", "セッションを表示・管理します。"),
        new("/review", "Review the changes with an agent.", "エージェントで変更をレビューします。"),
        new("/security-review", "Look for vulnerabilities in the changes.", "変更に脆弱性がないか分析します。"),
        new("/diff", "Review the changes in the current directory.", "現在のフォルダの変更を確認します。"),
        new("/pr", "Work on the pull request of this branch.", "このブランチの Pull Request を操作します。"),
        new("/delegate", "Hand the session to GitHub to create a pull request.", "セッションを GitHub に渡して Pull Request を作成します。"),
        new("/research", "Run a deep research investigation.", "詳しい調査を実行します。"),
        new("/ask", "Ask a side question outside the conversation.", "会話の履歴に残さずに質問します。", NeedsArgument: true),
        new("/tasks", "View and manage subagents and shell commands.", "サブエージェントとシェルコマンドを管理します。"),
        new("/agent", "Browse and select agents.", "エージェントを選択します。"),
        new("/skills", "Manage skills.", "スキルを管理します。"),
        new("/mcp", "Manage MCP servers.", "MCP サーバーを管理します。"),
        new("/plugin", "Manage plugins.", "プラグインを管理します。"),
        new("/add-dir", "Allow access to another directory.", "別のディレクトリへのアクセスを許可します。", NeedsArgument: true),
        new("/init", "Set up Copilot instructions for this repository.", "このリポジトリ用の Copilot の指示を作成します。"),
        new("/share", "Share the session as a file, gist or link.", "セッションをファイルやリンクで共有します。"),
        new("/copy", "Copy the last response.", "直前の応答をコピーします。"),
        new("/settings", "Open the settings.", "設定を開きます。"),
        new("/login", "Log in to Copilot.", "Copilot にログインします。"),
        new("/logout", "Log out.", "ログアウトします。"),
        new("/exit", "Exit the CLI.", "CLI を終了します。"),
    };

    // From the guide bundled with grok 1.0.30
    private static readonly List<SlashCommand> GrokBuiltins = new()
    {
        new("/new", "Start a new session.", "新しいセッションを開始します。"),
        new("/clear", "Start a new session.", "新しいセッションを開始します。"),
        new("/compact", "Compact the conversation history.", "会話の履歴を圧縮します。"),
        new("/model", "Switch models.", "モデルを切り替えます。"),
        new("/effort", "Set the reasoning effort (low/medium/high/xhigh).", "推論のエフォート（low/medium/high/xhigh）を設定します。"),
        new("/plan", "Switch to plan mode.", "プランモードに切り替えます。"),
        new("/always-approve", "Skip all permission prompts.", "許可の確認をすべて省略します。"),
        new("/resume", "Resume a previous session.", "過去のセッションを再開します。"),
        new("/rewind", "Rewind the conversation to an earlier turn.", "会話を以前のターンまで巻き戻します。"),
        new("/fork", "Branch the session.", "セッションを分岐します。"),
        new("/rename", "Rename the session.", "セッションの名前を変更します。", NeedsArgument: true),
        new("/session-info", "Show the model, context usage and other details.", "モデルやコンテキスト使用量などの詳細を表示します。"),
        new("/skills", "List skills.", "スキルを一覧します。"),
        new("/plugins", "Manage plugins, hooks and MCP servers.", "プラグイン・フック・MCP サーバーを管理します。"),
        new("/quit", "End the session and quit.", "セッションを終了します。"),
    };

    // Other CLIs' slash-command sets are not documented as reliably as Claude Code's, so only
    // the handful of commands that are safe to assume across providers are listed here.
    private static readonly List<SlashCommand> MinimalBuiltins = new()
    {
        new("/help", "Show available commands and usage help.", "利用可能なコマンドと使い方を表示します。"),
        new("/clear", "Clear the conversation history and start a fresh context.", "会話履歴をクリアして新しいコンテキストを開始します。"),
        new("/exit", "Exit the CLI.", "CLI を終了します。"),
    };

    /// <summary>Built-in commands for the given provider id, plus any user overrides.</summary>
    public static IReadOnlyList<SlashCommand> ForProvider(string providerId)
    {
        var builtins = providerId == CliProviderService.ClaudeId ? ClaudeBuiltins
            : providerId switch
            {
                AntigravitySessions.Id => AntigravityBuiltins,
                "codex" => CodexBuiltins,
                "copilot" => CopilotBuiltins,
                CliProviderService.GrokId => GrokBuiltins,
                _ => MinimalBuiltins,
            };

        var overrides = LoadOverrides();
        if (!overrides.TryGetValue(providerId, out var providerOverrides) || providerOverrides.Count == 0)
            return builtins;

        // An override with a name matching a built-in replaces it in place, keeping the
        // curated ordering; anything new is appended after.
        var result = new List<SlashCommand>(builtins);
        foreach (var over in providerOverrides)
        {
            var idx = result.FindIndex(c => string.Equals(c.Name, over.Name, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0) result[idx] = over;
            else result.Add(over);
        }
        return result;
    }

    /// <summary>Project-local custom commands read from {projectFolder}\.claude\commands\*.md (Claude Code only).</summary>
    public static IReadOnlyList<SlashCommand> ForProject(string providerId, string? projectFolder)
    {
        if (providerId != CliProviderService.ClaudeId || string.IsNullOrWhiteSpace(projectFolder))
            return Array.Empty<SlashCommand>();

        try
        {
            var commandsDir = Path.Combine(projectFolder, ".claude", "commands");
            if (!Directory.Exists(commandsDir))
                return Array.Empty<SlashCommand>();

            var result = new List<SlashCommand>();
            foreach (var file in Directory.EnumerateFiles(commandsDir, "*.md"))
            {
                try
                {
                    var name = "/" + Path.GetFileNameWithoutExtension(file);
                    var description = ReadDescription(file);
                    result.Add(new SlashCommand(name, description, description));
                }
                catch { }
            }
            return result;
        }
        catch
        {
            return Array.Empty<SlashCommand>();
        }
    }

    /// <summary>
    /// Personal commands (~/.claude/commands/*.md) and the skills the CLI can run as a slash
    /// command, from ~/.claude/skills and the project's .claude/skills (Claude Code only).
    /// </summary>
    public static IReadOnlyList<SlashCommand> ForUserAndSkills(string providerId, string? projectFolder)
    {
        if (providerId != CliProviderService.ClaudeId) return Array.Empty<SlashCommand>();
        var result = new List<SlashCommand>();
        var home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
        try
        {
            var dir = Path.Combine(home, "commands");
            if (Directory.Exists(dir))
                foreach (var file in Directory.EnumerateFiles(dir, "*.md"))
                {
                    try
                    {
                        var d = ReadDescription(file);
                        result.Add(new SlashCommand("/" + Path.GetFileNameWithoutExtension(file), d, d));
                    }
                    catch { }
                }
        }
        catch { }

        var skillRoots = new List<string> { Path.Combine(home, "skills") };
        if (!string.IsNullOrWhiteSpace(projectFolder)) skillRoots.Add(Path.Combine(projectFolder, ".claude", "skills"));
        foreach (var root in skillRoots)
        {
            try
            {
                if (!Directory.Exists(root)) continue;
                foreach (var skillDir in Directory.EnumerateDirectories(root))
                {
                    var file = Path.Combine(skillDir, "SKILL.md");
                    if (!File.Exists(file)) continue;
                    try
                    {
                        var d = ReadDescription(file);
                        result.Add(new SlashCommand("/" + Path.GetFileName(skillDir), d, d));
                    }
                    catch { }
                }
            }
            catch { }
        }
        return result;
    }

    /// <summary>Pulls "description:" out of a leading YAML frontmatter block, else the first non-empty line.</summary>
    private static string ReadDescription(string filePath)
    {
        var lines = File.ReadAllLines(filePath);
        var bodyStart = 0;

        if (lines.Length > 0 && lines[0].Trim() == "---")
        {
            bodyStart = lines.Length; // no closing "---" found - treat the whole file as frontmatter
            for (var i = 1; i < lines.Length; i++)
            {
                if (lines[i].Trim() == "---")
                {
                    bodyStart = i + 1;
                    break;
                }

                var line = lines[i];
                var colonIdx = line.IndexOf(':');
                if (colonIdx > 0 && line[..colonIdx].Trim().Equals("description", StringComparison.OrdinalIgnoreCase))
                {
                    var value = line[(colonIdx + 1)..].Trim().Trim('"', '\'');
                    if (value.Length > 0) return Truncate(value);
                }
            }
        }

        for (var i = bodyStart; i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim();
            if (trimmed.Length > 0) return Truncate(trimmed);
        }

        return "";
    }

    private static string Truncate(string value) => value.Length <= 80 ? value : value[..80];

    private static Dictionary<string, List<SlashCommand>> LoadOverrides()
    {
        try
        {
            if (!File.Exists(OverridesFile))
                return EmptyOverrides;

            var json = File.ReadAllText(OverridesFile);
            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var shape = JsonSerializer.Deserialize<OverridesFileShape>(json, options);
            return shape?.Providers ?? EmptyOverrides;
        }
        catch
        {
            return EmptyOverrides;
        }
    }

    private static readonly Dictionary<string, List<SlashCommand>> EmptyOverrides = new();

    private class OverridesFileShape
    {
        public Dictionary<string, List<SlashCommand>>? Providers { get; set; }
    }
}
