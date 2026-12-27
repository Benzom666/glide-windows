using System.Diagnostics;
using static Glide.Core.GlideAction;

namespace Glide.Core;

public enum AgentPhase { Idle, Starting, Thinking, Acting, Confirming, Paused, Error }

/// <summary>
/// The agent loop: observe the screen, send it to Claude, run each streamed command the moment its line arrives, observe
/// again, until the model writes <c>done</c>, answers, or the user stops it. Call it from one thread (the UI thread).
/// </summary>
public sealed class Agent
{
    private readonly IDesktop desktop;
    private readonly IClaudeSession session;
    private readonly IAgentUI ui;
    private readonly Func<GlideSettings> settings;
    private readonly Executor executor;

    private CancellationTokenSource? running;
    private ClaudeTurn? turn;
    private string? unsent;       // The task's first message, until it went out.
    private bool pausedWithTask;  // The user took over in the middle of a task.
    private AgentPhase phase = AgentPhase.Idle;

    // Conversation state
    private string launchedWith = "";
    private int turns, tokens;
    private bool hitStepLimit;
    private DateTime lastActivity = DateTime.MinValue;
    private (DateTime At, int Dy)? lastScroll;

    /// <summary>First look after a batch, then how often and how long to wait for its effect.</summary>
    public TimeSpan SettleDelay = TimeSpan.FromMilliseconds(120), SettlePoll = TimeSpan.FromMilliseconds(180), SettleLimit = TimeSpan.FromMilliseconds(1200);
    public const int SparseElements = 12;
    private const int MaxTurns = 20, MaxTokens = 50_000, HardTokens = 150_000, MaxFailedTurns = 3;

    public Agent(IDesktop desktop, IClaudeSession session, IAgentUI ui, Func<GlideSettings> settings)
    {
        (this.desktop, this.session, this.ui, this.settings) = (desktop, session, ui, settings);
        executor = new Executor(desktop, ui, Ask);
    }

    public AgentPhase Phase
    {
        get => phase;
        private set { if (phase != value) { phase = value; ui.PhaseChanged(value); } }
    }

    public bool IsBusy => running is not null || pausedWithTask;
    /// <summary>The current task, for tests.</summary>
    public Task Current { get; private set; } = Task.CompletedTask;

    /// <summary>Starts the CLI ahead of the first task (costs no tokens).</summary>
    public void Prewarm()
    {
        if (!session.IsRunning) try { Launch(); } catch (Exception e) when (e is not OutOfMemoryException) { } // The first task reports it.
    }

    /// <summary>A new task when idle; otherwise steers the running task toward the new instruction.</summary>
    public void Submit(string instruction)
    {
        var text = instruction.Trim();
        if (text.Length == 0) return;
        bool steer = IsBusy;
        if (unsent is not null) { text = $"{unsent}; {text}"; steer = false; } // The first message hasn't gone out: fold the words into it.
        Cancel();
        unsent = steer ? null : text;
        Begin(ct => steer ? Loop(new Outgoing.Steer(text), ct) : StartTask(text, ct));
    }

    public void Stop()
    {
        Cancel();
        executor.TakeFeedback();
        unsent = null;
        Phase = AgentPhase.Idle;
        ui.Activity(null);
    }

    public void NewConversation()
    {
        Stop();
        session.Stop();
        Prewarm();
    }

    /// <summary>The user grabbed the mouse or keyboard: what was planned for the old screen is dropped.</summary>
    public void UserTookOver()
    {
        if (running is null || Phase is AgentPhase.Confirming or AgentPhase.Paused) return;
        Cancel();
        pausedWithTask = true;
        Phase = AgentPhase.Paused;
    }

    /// <summary>The user let go: look again and continue from there.</summary>
    public void UserResumed()
    {
        if (!pausedWithTask) return;
        pausedWithTask = false;
        Begin(ct => unsent is { } text ? Loop(new Outgoing.Task(text), ct) : Loop(new Outgoing.Continue(
            ["The user took over the mouse and keyboard: your commands that hadn't run yet were dropped, and the screen may have changed. Check it before you continue."]), ct));
    }

    private void Cancel()
    {
        pausedWithTask = false;
        if (running is null) return;
        running.Cancel();
        running = null;
        if (turn is { Ended.IsCompleted: false }) session.Interrupt();
    }

    private void Begin(Func<CancellationToken, Task> work)
    {
        var source = running = new CancellationTokenSource();
        var previous = Current;
        Current = Run();
        return;

        async Task Run()
        {
            try
            {
                await previous; // Its last command must be over before a new one starts.
                source.Token.ThrowIfCancellationRequested();
                await work(source.Token);
                if (running == source) Finish();
            }
            catch (OperationCanceledException) { }
            catch (Exception e)
            {
                if (running != source) return;
                Finish();
                executor.TakeFeedback();
                Phase = AgentPhase.Error;
                ui.Error(e.Message);
            }
        }

        void Finish()
        {
            running = null;
            unsent = null;
            ui.Activity(null);
            Phase = AgentPhase.Idle;
        }
    }

    /// <summary>Asks the user. "No" ends the task, even if the model is still writing.</summary>
    private async Task Ask(string question, CancellationToken ct)
    {
        if (settings().AutoApprove) return;
        var before = Phase;
        Phase = AgentPhase.Confirming;
        bool yes = await ui.Confirm(question, ct);
        ct.ThrowIfCancellationRequested();
        if (!yes)
        {
            Stop();
            ui.Said("Okay, I stopped there.");
            throw new OperationCanceledException();
        }
        Phase = before;
    }

    private async Task StartTask(string instruction, CancellationToken ct)
    {
        ui.TaskStarted(instruction);
        executor.TakeFeedback();
        if (settings().InstantCommands && InstantCommands.For(instruction, desktop.Front().Process, lastScroll) is { } instant)
        {
            Phase = AgentPhase.Acting;
            executor.Begin(null, ct);
            if (RiskGate.Question(instant, null, null) is { } question) executor.Enqueue(new Confirm(question.Text));
            executor.Enqueue(instant);
            await executor.Drain();
            if (executor.Failure is null)
            {
                executor.TakeFeedback();
                lastScroll = instant is Scroll s ? (DateTime.UtcNow, s.Dy) : null;
                return;
            }
            // The failure reaches the model as feedback.
        }
        lastScroll = null;
        await Loop(new Outgoing.Task(instruction), ct);
    }

    private static string LaunchKey(GlideSettings s) => $"{s.Model}\n{s.Effort}\n{s.ClaudePath}\n{s.CustomInstructions}";

    private void Launch()
    {
        var s = settings();
        session.Start(s);
        launchedWith = LaunchKey(s);
        (turns, tokens, hitStepLimit, turn) = (0, 0, false, null);
    }

    /// <summary>Starts the CLI, or restarts it when the conversation is stale, too long or runs with other settings.</summary>
    private void LaunchForTask()
    {
        // After the step limit "keep going" needs the history: start over only before the context would overflow.
        bool tooLong = hitStepLimit ? tokens > HardTokens : turns > MaxTurns || tokens > MaxTokens;
        bool stale = turns > 0 && DateTime.UtcNow - lastActivity > TimeSpan.FromMinutes(15);
        if (session.IsRunning && (tooLong || stale || launchedWith != LaunchKey(settings()))) session.Stop();
        if (!session.IsRunning) Launch();
        hitStepLimit = false;
    }

    private abstract record Outgoing
    {
        public sealed record Task(string Instruction) : Outgoing;
        public sealed record Steer(string Instruction) : Outgoing;
        public sealed record Continue(IReadOnlyList<string> Feedback) : Outgoing;
        public sealed record Reminder(IReadOnlyList<string> Problems) : Outgoing;
    }

    private async Task Loop(Outgoing next, CancellationToken ct)
    {
        Phase = session.IsRunning ? AgentPhase.Thinking : AgentPhase.Starting;
        if (next is Outgoing.Task || !session.IsRunning) LaunchForTask();
        int steps = 0, failedTurns = 0, repeats = 0, formatRetries = 0, doneRefusals = 0;
        bool wantScreenshot = false;
        int? actedOn = null;
        List<GlideAction> batch = [], previousBatch = [];
        (string Command, string Error)? failure = null, lastFailure = null;

        while (true)
        {
            var screen = await Look(wantScreenshot, failure is null && batch.Count > 0 ? actedOn : null, batch, ct);
            var seen = screen.Fingerprint();
            var notes = executor.TakeFeedback();
            bool unchanged = batch.Count > 0 && seen is not null && seen == actedOn;

            if (failure is { } f)
            {
                failedTurns = f == lastFailure || unchanged || seen is null ? failedTurns + 1 : 0;
                lastFailure = f;
                if (failedTurns >= MaxFailedTurns)
                {
                    ui.Said($"I stopped: commands kept failing. The last one, “{f.Command}”, failed: {f.Error}");
                    return;
                }
            }
            else if (batch.Count > 0) (failedTurns, lastFailure) = (0, null);

            if (next is Outgoing.Continue c)
            {
                notes.AddRange(c.Feedback);
                repeats = unchanged && batch.SequenceEqual(previousBatch) ? repeats + 1 : 0;
                if (repeats >= 2) { ui.Said("I stopped: the same steps kept repeating without changing anything."); return; }
                if (unchanged && failure is null) notes.Add("the screen looks the same as before your last commands: they may not have worked");
                if (repeats == 1) notes.Add("you repeated the same commands and nothing changed: don't repeat them; try another way or say what is blocking you");
            }
            previousBatch = batch;
            actedOn = seen;

            var text = screen.Format(notes);
            text = next switch
            {
                Outgoing.Task t => SystemPrompt.Task(t.Instruction, text),
                Outgoing.Steer s => SystemPrompt.Steer(s.Instruction, text),
                Outgoing.Reminder r => SystemPrompt.FormatReminder(text, r.Problems),
                _ => SystemPrompt.Continue(text),
            };
            // An interrupted turn ends with its own result; give it a moment, so the new message starts clean.
            if (turn is { Ended.IsCompleted: false }) await Task.WhenAny(turn.Ended, Task.Delay(1500, ct));
            ct.ThrowIfCancellationRequested();
            turn = session.Send(text, screen.Jpeg);
            unsent = null;
            turns++;
            Phase = AgentPhase.Thinking;

            var reply = await RunReply(turn, screen, ct);
            failure = executor.Failure;
            batch = reply.UIActions;

            if (reply.Done && failure is null)
            {
                if (await CheckDone(reply, screen, actedOn, ct) is not { } refusal) return;
                if (++doneRefusals > 1) { ui.Said("I'm not certain the last step worked."); return; }
                steps++;
                batch = []; // The refusal already says nothing changed.
                next = new Outgoing.Continue([$"You wrote done, but {refusal}. Look at the screen: if the task already took effect, reply with done alone; "
                                              + "otherwise try another way. Don't repeat a send or submit that may have worked."]);
                wantScreenshot = false;
                continue;
            }

            bool onlyInvalid = reply.Problems.Count > 0 && !reply.HadOutput;
            if (failure is null && !reply.Look && batch.Count == 0 && !(onlyInvalid && formatRetries < 1))
            {
                if (onlyInvalid) ui.Said("I couldn't turn Claude's reply into commands, so I stopped.");
                return; // Only words or drawings: the model answered.
            }
            if (steps >= settings().MaxStepsPerTask)
            {
                ui.Said($"I paused after {steps} steps. Say \"keep going\" to continue.");
                hitStepLimit = true;
                return;
            }
            steps++;
            wantScreenshot = reply.WantScreenshot;
            if (onlyInvalid) { formatRetries++; next = new Outgoing.Reminder(reply.Problems); }
            else next = new Outgoing.Continue([.. reply.Problems, .. reply.Notes(failure)]);
        }
    }

    /// <summary>
    /// Looks at the screen. After a batch, looks again for a moment while the screen still matches the one the batch acted
    /// on, so a slow app isn't reported as unchanged.
    /// </summary>
    private async Task<Screen> Look(bool wantScreenshot, int? before, List<GlideAction> batch, CancellationToken ct)
    {
        var s = settings();
        var mode = s.ScreenshotPolicy switch
        {
            "never" => ScreenshotMode.Never, "always" => ScreenshotMode.Always,
            _ => wantScreenshot ? ScreenshotMode.Always : ScreenshotMode.WhenSparse,
        };
        if (batch.Count > 0) await Task.Delay(SettleDelay, ct);
        var watch = Stopwatch.StartNew();
        // A click at a point usually lands on a canvas, whose elements can't show the effect.
        bool canShow = batch.LastOrDefault() is not (Click { At: Target.Point } or Drag or Move) && !batch.All(a => a is Move);
        while (true)
        {
            var screen = await desktop.Observe(mode, s.ScreenshotWidth, ct);
            ct.ThrowIfCancellationRequested();
            if (before is null || !canShow || screen.Fingerprint() != before || watch.Elapsed > SettleLimit) return screen;
            await Task.Delay(SettlePoll, ct);
        }
    }

    /// <summary>After a click, Enter or <c>open</c>, waits for the effect. Returns why a "done" can't be accepted, or null.</summary>
    private async Task<string?> CheckDone(Reply reply, Screen acted, int? before, CancellationToken ct)
    {
        var last = reply.UIActions.LastOrDefault();
        bool commits = last is Click { At: Target.Element }
                       || (last is Keys k && k.Combos.Any(x => x.Key == "enter") && acted.Focused?.Role != "textarea");
        string? opened = last is Open o && !o.What.Contains(':') && !o.What.Contains('/') && !o.What.Contains('\\') && !o.What.Contains('.') ? o.What : null;
        if (!commits && opened is null) return null;
        await Task.Delay(SettleDelay, ct);
        var watch = Stopwatch.StartNew();
        while (true)
        {
            var now = await desktop.Observe(ScreenshotMode.Never, settings().ScreenshotWidth, ct);
            ct.ThrowIfCancellationRequested();
            string? refusal = null;
            if (opened is not null && now.App.Length > 0 && now.Pid == acted.Pid && !SameApp(opened, now))
                refusal = $"“{opened}” is not in front ({now.App} is)";
            else if (commits && before is not null && now.Elements.Count >= SparseElements && !now.Truncated && now.Fingerprint() == before)
                refusal = $"the screen didn't change after “{last!.Describe()}”";
            if (refusal is null || watch.Elapsed > SettleLimit) return refusal;
            await Task.Delay(SettlePoll, ct);
        }
    }

    private static bool SameApp(string opened, Screen now)
    {
        static string Compact(string s) => string.Concat(s.ToLowerInvariant().Where(char.IsLetterOrDigit));
        var a = Compact(opened);
        return a.Length == 0 || new[] { now.App, now.Process, now.Window }.Select(Compact).Any(b => b.Length > 0 && (b.Contains(a) || a.Contains(b)));
    }

    /// <summary>What one reply of the model did.</summary>
    private sealed class Reply
    {
        public bool Done, Look, WantScreenshot, HadOutput;
        public readonly List<GlideAction> UIActions = [];
        public readonly List<string> Problems = [];
        public int AfterEnd;
        public string? OpenedApp, LastConfirm;

        public IEnumerable<string> Notes((string Command, string Error)? failure)
        {
            if (AfterEnd > 0)
                yield return $"{AfterEnd} line(s) after {(Done ? "done" : "look")} were not run" + (Done ? "" : ": write commands after you see the new screen");
            if (Done && failure is { } f)
                yield return $"your done was not accepted because “{f.Command}” did not run; check the screen: if the earlier commands already did the task, "
                             + "reply with done alone; don't repeat a step that may have worked";
        }
    }

    private async Task<Reply> RunReply(ClaudeTurn current, Screen screen, CancellationToken ct)
    {
        var reply = new Reply();
        var parser = new StreamingParser();
        bool streamed = false;
        string? notice = null;
        executor.Begin(screen, ct);
        try { await Read(); }
        catch { await executor.Abort(); throw; }
        await executor.Drain();
        ct.ThrowIfCancellationRequested();
        return reply;

        async Task Read()
        {
            await foreach (var e in current.Events.ReadAllAsync(ct))
            {
                ct.ThrowIfCancellationRequested();
                switch (e)
                {
                    case ClaudeEvent.MessageStart: parser.Reset(); streamed = false; break;
                    case ClaudeEvent.TextDelta d: streamed = true; Handle(parser.Feed(d.Text)); break;
                    case ClaudeEvent.MessageStop: Handle(parser.Finish()); break;
                    case ClaudeEvent.Assistant { Synthetic: true } a: notice = a.Text; break;
                    case ClaudeEvent.Assistant a when !streamed && a.Text.Length > 0: Handle(parser.Feed(a.Text)); Handle(parser.Finish()); break;
                    case ClaudeEvent.Exited x:
                        (turns, tokens) = (0, 0);
                        throw new InvalidOperationException(("Claude Code stopped unexpectedly. " + Tail(x.Details)).Trim());
                    case ClaudeEvent.Result r:
                        lastActivity = DateTime.UtcNow;
                        if (r.Tokens > 0) tokens = r.Tokens;
                        if (r.IsError || (!string.IsNullOrEmpty(notice) && !reply.HadOutput && reply.Problems.Count == 0))
                            throw new InvalidOperationException(ErrorMessage(r.Text, notice));
                        if (r.HitOutputLimit && parser.Pending.Trim() is { Length: > 0 } cut) // Never run half a command.
                            reply.Problems.Add($"your reply was cut off at the output limit, so its last line '{Text.Short(cut, 60)}' was not run; keep replies short");
                        else Handle(parser.Finish());
                        break;
                }
            }
        }

        void Handle(List<ParseResult> results)
        {
            foreach (var result in results)
            {
                if (reply.Done || reply.Look) { reply.AfterEnd++; continue; }
                switch (result)
                {
                    case ParseResult.Command { Action: Done }: reply.HadOutput = reply.Done = true; break;
                    case ParseResult.Command { Action: Look look }: reply.HadOutput = reply.Look = true; reply.WantScreenshot = look.Screenshot; break;
                    case ParseResult.Command command: Enqueue(command.Action); break;
                    case ParseResult.Prose prose: Enqueue(new Say(prose.Text)); break;
                    case ParseResult.Invalid bad:
                        reply.Problems.Add($"could not run '{Text.Short(bad.Line, 60)}': {bad.Reason}");
                        // Later lines may depend on this one: a half-typed message must not be sent by the next Enter.
                        if (reply.UIActions.Count > 0 || bad.Reason == ActionParser.UnterminatedQuote) executor.Refuse(Text.Short(bad.Line, 40), bad.Reason);
                        break;
                }
            }
        }

        void Enqueue(GlideAction action)
        {
            reply.HadOutput = true;
            if (action.TouchesUI) reply.UIActions.Add(action);
            // The prompt asks for a confirm before anything risky; when the model left it out, or it names something
            // else, ask the user anyway.
            if (RiskGate.Question(action, screen, reply.OpenedApp) is { } question && !question.CoveredBy(reply.LastConfirm))
                executor.Enqueue(new Confirm(question.Text));
            if (action is Confirm confirm) reply.LastConfirm = confirm.Question;
            else if (action.TouchesUI) reply.LastConfirm = null;
            if (action is Open open) reply.OpenedApp = open.What;
            executor.Enqueue(action);
            if (Phase == AgentPhase.Thinking) Phase = AgentPhase.Acting;
        }
    }

    private static string Tail(string s) => s.Length <= 400 ? s : s[^400..];

    internal static string ErrorMessage(string? result, string? notice)
    {
        var text = new[] { result, notice }.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t))?.Trim() ?? "Claude returned an error";
        var lower = text.ToLowerInvariant();
        return lower.Contains("not logged in") || lower.Contains("/login") || lower.Contains("oauth") || lower.Contains("unauthorized")
            ? "Claude Code isn't signed in. Open a terminal, run claude, and sign in." : Tail(text);
    }
}
