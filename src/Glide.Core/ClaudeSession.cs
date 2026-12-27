using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace Glide.Core;

public abstract record ClaudeEvent
{
    public sealed record MessageStart : ClaudeEvent;
    public sealed record TextDelta(string Text) : ClaudeEvent;
    public sealed record MessageStop : ClaudeEvent;
    /// <summary>A complete message, sent after streaming. Synthetic ones are written by the CLI (error notices).</summary>
    public sealed record Assistant(string Text, bool Synthetic) : ClaudeEvent;
    public sealed record Result(bool IsError, string? Text, int Tokens, bool HitOutputLimit) : ClaudeEvent;
    /// <summary>The process ended in the middle of the turn.</summary>
    public sealed record Exited(string Details) : ClaudeEvent;
}

/// <summary>One message to the model and the events that answer it.</summary>
public sealed class ClaudeTurn
{
    internal readonly Channel<ClaudeEvent> Channel = System.Threading.Channels.Channel.CreateUnbounded<ClaudeEvent>();
    private readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ChannelReader<ClaudeEvent> Events => Channel.Reader;
    /// <summary>Completes once the turn's result arrived, also when it was interrupted and nobody reads its events.</summary>
    public Task Ended => ended.Task;

    public void Post(ClaudeEvent e)
    {
        Channel.Writer.TryWrite(e);
        if (e is not (ClaudeEvent.Result or ClaudeEvent.Exited)) return;
        Channel.Writer.TryComplete();
        ended.TrySetResult();
    }
}

public interface IClaudeSession
{
    bool IsRunning { get; }
    void Start(GlideSettings settings);
    ClaudeTurn Send(string text, byte[]? jpeg);
    void Interrupt();
    void Stop();
}

public sealed class ClaudeNotFoundException() : Exception("Claude Code wasn't found. Install it, then run claude once in a terminal and sign in.");

/// <summary>
/// A long-lived <c>claude -p --input-format stream-json</c> process. The CLI handles messages strictly in order, so events
/// always belong to the oldest turn without a result; interrupted turns stay queued until their result arrives.
/// </summary>
public sealed class ClaudeSession(string workingDirectory) : IClaudeSession, IDisposable
{
    private sealed class Child(Process process)
    {
        public readonly Process Process = process;
        public readonly ConcurrentQueue<ClaudeTurn> Turns = new();
        public readonly Channel<string> Input = Channel.CreateUnbounded<string>();
        public readonly Queue<string> Errors = new();
        public volatile bool Retired;
    }

    private Child? child;

    public bool IsRunning => child is { Process.HasExited: false };

    public static string[] Arguments(GlideSettings s) =>
    [
        "-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose", "--include-partial-messages",
        "--model", s.Model.Trim() is { Length: > 0 } m ? m : "haiku", "--effort", s.Effort.Trim() is { Length: > 0 } e ? e : "low",
        // No tools, MCP servers, hooks, plugins or CLAUDE.md: the model can only answer with Glide commands.
        "--tools", "", "--strict-mcp-config", "--mcp-config", "{\"mcpServers\":{}}", "--safe-mode", "--disable-slash-commands",
        "--no-session-persistence", "--system-prompt", SystemPrompt.Build(s.CustomInstructions),
    ];

    public void Start(GlideSettings settings)
    {
        if (IsRunning) return;
        var (file, prefix) = ClaudeLocator.Find(settings.ClaudePath) ?? throw new ClaudeNotFoundException();
        Directory.CreateDirectory(workingDirectory);
        var utf8 = new UTF8Encoding(false);
        var info = new ProcessStartInfo(file)
        {
            WorkingDirectory = workingDirectory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = utf8, StandardOutputEncoding = utf8, StandardErrorEncoding = utf8,
        };
        foreach (var a in prefix.Concat(Arguments(settings))) info.ArgumentList.Add(a);
        foreach (var key in info.Environment.Keys.Where(IsParentSessionVariable).ToList()) info.Environment.Remove(key);

        var c = new Child(Process.Start(info) ?? throw new InvalidOperationException("Couldn't start Claude Code."));
        child = c;
        _ = Task.Run(() => ReadOutput(c));
        _ = Task.Run(() => ReadErrors(c));
        _ = Task.Run(() => WriteInput(c));
    }

    /// <summary>
    /// Variables a parent Claude Code session sets for itself. The user's own configuration (API provider, credentials,
    /// certificates) is kept.
    /// </summary>
    internal static bool IsParentSessionVariable(string key)
    {
        if (key.StartsWith("CLAUDE_CODE_"))
            return !(key.StartsWith("CLAUDE_CODE_USE_") || key.StartsWith("CLAUDE_CODE_SKIP_") || key.StartsWith("CLAUDE_CODE_CLIENT_")
                     || key is "CLAUDE_CODE_OAUTH_TOKEN" or "CLAUDE_CODE_API_KEY_HELPER_TTL_MS" or "CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"
                         or "CLAUDE_CODE_GIT_BASH_PATH");
        return key is "CLAUDECODE" or "CLAUDE_PID" or "CLAUDE_EFFORT" || key.StartsWith("CLAUDE_AGENT_SDK");
    }

    public ClaudeTurn Send(string text, byte[]? jpeg)
    {
        var c = child;
        if (c is null || c.Process.HasExited) throw new InvalidOperationException("Claude Code isn't running.");
        var turn = new ClaudeTurn();
        c.Turns.Enqueue(turn);
        c.Input.Writer.TryWrite(UserMessage(text, jpeg));
        return turn;
    }

    internal static string UserMessage(string text, byte[]? jpeg)
    {
        var content = new List<object>();
        if (jpeg is not null)
            content.Add(new { type = "image", source = new { type = "base64", media_type = "image/jpeg", data = Convert.ToBase64String(jpeg) } });
        content.Add(new { type = "text", text });
        return JsonSerializer.Serialize(new { type = "user", message = new { role = "user", content }, parent_tool_use_id = (string?)null });
    }

    public void Interrupt()
    {
        if (IsRunning)
            child!.Input.Writer.TryWrite(JsonSerializer.Serialize(
                new { type = "control_request", request_id = $"glide-{Guid.NewGuid()}", request = new { subtype = "interrupt" } }));
    }

    public void Stop()
    {
        var c = child;
        child = null;
        if (c is null) return;
        c.Retired = true;
        c.Input.Writer.TryComplete(); // Closing stdin makes the CLI exit by itself.
        _ = Task.Run(async () =>
        {
            try
            {
                using var limit = new CancellationTokenSource(1000);
                await c.Process.WaitForExitAsync(limit.Token);
            }
            catch (OperationCanceledException) { try { c.Process.Kill(true); } catch (InvalidOperationException) { } }
        });
    }

    public void Dispose()
    {
        var c = child;
        Stop();
        try { if (c is { Process.HasExited: false } && !c.Process.WaitForExit(500)) c.Process.Kill(true); } catch (InvalidOperationException) { }
    }

    private static async Task WriteInput(Child c)
    {
        try
        {
            await foreach (var line in c.Input.Reader.ReadAllAsync())
            {
                await c.Process.StandardInput.WriteAsync(line + "\n");
                await c.Process.StandardInput.FlushAsync();
            }
            c.Process.StandardInput.Close();
        }
        catch (IOException) { } // The process is gone; ReadOutput reports it.
    }

    private static async Task ReadErrors(Child c)
    {
        while (await c.Process.StandardError.ReadLineAsync() is { } line)
        {
            if (line.Trim().Length == 0) continue;
            lock (c.Errors) { c.Errors.Enqueue(line); if (c.Errors.Count > 20) c.Errors.Dequeue(); }
        }
    }

    private static async Task ReadOutput(Child c)
    {
        while (await c.Process.StandardOutput.ReadLineAsync() is { } line)
        {
            var (e, request) = Decode(line);
            // We run without tools, so nothing should ask; decline at once so the CLI never waits.
            if (request is not null)
                c.Input.Writer.TryWrite(JsonSerializer.Serialize(
                    new { type = "control_response", response = new { subtype = "error", request_id = request, error = "Glide doesn't support this request" } }));
            if (e is null || !c.Turns.TryPeek(out var turn)) continue;
            if (e is ClaudeEvent.Result) c.Turns.TryDequeue(out _);
            turn.Post(e);
        }
        await Task.Delay(100); // Let the last error lines arrive.
        string details;
        lock (c.Errors) details = c.Retired ? "" : string.Join("\n", c.Errors);
        while (c.Turns.TryDequeue(out var turn)) turn.Post(new ClaudeEvent.Exited(details));
    }

    /// <summary>Decodes one line of the CLI's output: an event of a turn, or the id of a request that needs an answer.</summary>
    internal static (ClaudeEvent? Event, string? Request) Decode(string line)
    {
        if (!line.StartsWith('{')) return default;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var o = doc.RootElement;
            switch (Str(o, "type"))
            {
                case "stream_event" when o.TryGetProperty("event", out var ev):
                    return Str(ev, "type") switch
                    {
                        "message_start" => (new ClaudeEvent.MessageStart(), null),
                        "message_stop" => (new ClaudeEvent.MessageStop(), null),
                        "content_block_delta" when ev.TryGetProperty("delta", out var d) && Str(d, "type") == "text_delta" =>
                            (new ClaudeEvent.TextDelta(Str(d, "text") ?? ""), null),
                        _ => default,
                    };
                case "assistant" when o.TryGetProperty("message", out var m):
                {
                    var text = m.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array
                        ? string.Concat(content.EnumerateArray().Where(b => Str(b, "type") == "text").Select(b => Str(b, "text"))) : "";
                    return (new ClaudeEvent.Assistant(text, Str(m, "model") == "<synthetic>"), null);
                }
                case "result":
                {
                    var subtype = Str(o, "subtype") ?? "";
                    bool error = o.TryGetProperty("is_error", out var flag) ? flag.ValueKind == JsonValueKind.True : subtype.StartsWith("error");
                    var text = Str(o, "result");
                    if (text is null && o.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array)
                        text = string.Join("; ", errors.EnumerateArray().Select(x => x.ToString()));
                    int tokens = 0;
                    if (o.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                        foreach (var name in new[] { "input_tokens", "output_tokens", "cache_read_input_tokens", "cache_creation_input_tokens" })
                            if (usage.TryGetProperty(name, out var n) && n.TryGetInt32(out var count)) tokens += count;
                    return (new ClaudeEvent.Result(error, text, tokens, Str(o, "terminal_reason") == "max_tokens"), null);
                }
                case "control_request": return (null, Str(o, "request_id") ?? "");
                default: return default;
            }
        }
        catch (JsonException) { return default; }
    }

    private static string? Str(JsonElement o, string name) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

/// <summary>Finds Claude Code: the native installer's claude.exe, or an npm install (whose claude.cmd can't take our arguments).</summary>
public static class ClaudeLocator
{
    public static (string File, string[] Prefix)? Find(string configured)
    {
        var name = OperatingSystem.IsWindows() ? "claude.exe" : "claude";
        if (configured.Trim().Trim('"') is { Length: > 0 } path) return Resolve(path);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var folders = new List<string> { Path.Combine(home, ".local", "bin") };
        folders.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));
        if (OperatingSystem.IsWindows()) folders.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm"));
        foreach (var folder in folders.Select(f => f.Trim('"')).Where(Path.IsPathFullyQualified)) // Never the current folder.
        {
            if (Resolve(Path.Combine(folder, name)) is { } found) return found;
            if (OperatingSystem.IsWindows() && Resolve(Path.Combine(folder, "claude.cmd")) is { } npm) return npm;
        }
        return null;
    }

    internal static (string File, string[] Prefix)? Resolve(string path)
    {
        if (!File.Exists(path)) return null;
        if (!path.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)) return (path, []);
        // cmd.exe would break the multi-line system prompt, so run what the shim points to.
        var package = Path.Combine(Path.GetDirectoryName(path)!, "node_modules", "@anthropic-ai", "claude-code");
        var exe = Path.Combine(package, "bin", "claude.exe");
        if (File.Exists(exe)) return (exe, []);
        var script = Path.Combine(package, "cli.js");
        return File.Exists(script) ? ("node", [script]) : null;
    }
}
