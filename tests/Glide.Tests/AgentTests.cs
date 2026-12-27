using System.Diagnostics;

namespace Glide.Tests;

public class AgentTests
{
    private sealed class FakeDesktop : IDesktop
    {
        public readonly List<string> Did = [];
        public List<Element> Elements = Enumerable.Range(1, 15).Select(i => SafetyTests.E(i, "button", $"Item {(char)('a' + i)}")).ToList();
        public string App = "Notepad", Process = "notepad", Window = "one";
        public Element? FocusNow, Default;
        public string? FailOn;
        public bool Reacts = true;
        public ScreenshotMode LastMode;

        private void Do(string what)
        {
            if (what == FailOn) throw new StepFailedException("it broke");
            Did.Add(what);
            if (Reacts) Window += "'";
        }

        public Task<Screen> Observe(ScreenshotMode mode, int maxWidth, CancellationToken ct)
        {
            LastMode = mode;
            return Task.FromResult(SafetyTests.S(App, Process, [.. Elements]) with { Window = Window, Pid = App.GetHashCode() });
        }
        public (string, string) Front() => (App, Process);
        public Task<Element?> Live(int id, CancellationToken ct) => Task.FromResult(Elements.FirstOrDefault(e => e.Id == id));
        public Task<Element?> LiveFocus(CancellationToken ct) => Task.FromResult(FocusNow);
        public Task<Element?> DefaultButton(CancellationToken ct) => Task.FromResult(Default);
        public Task<bool> Focus(int id, CancellationToken ct) { FocusNow = Elements.First(e => e.Id == id); return Task.FromResult(true); }
        public Task PrepareKeyboard(CancellationToken ct) => Task.CompletedTask;
        public Task Click(Pt at, MouseButton button, int count, Mods mods, CancellationToken ct) { Do($"click {at.X},{at.Y}"); return Task.CompletedTask; }
        public Task Move(Pt at, CancellationToken ct) { Do("move"); return Task.CompletedTask; }
        public Task Drag(Pt from, Pt to, CancellationToken ct) { Do("drag"); return Task.CompletedTask; }
        public Task Scroll(Pt? at, int dx, int dy, CancellationToken ct) { Do($"scroll {dy}"); return Task.CompletedTask; }
        public Task Type(string text, CancellationToken ct) { Do($"type {text}"); return Task.CompletedTask; }
        public Task Press(KeyCombo combo, CancellationToken ct) { Do($"press {combo}"); return Task.CompletedTask; }
        public Task<string> Open(string what, Func<string, Task> approve, CancellationToken ct)
        {
            Do($"open {what}");
            if (Reacts) { App = what; Process = what.ToLowerInvariant(); }
            return Task.FromResult($"opened {what}");
        }
        public void Show(DrawKind kind, Box? around, IReadOnlyList<Pt> points, string? label, string? color) => Do($"draw {kind}");
        public void ClearDrawings() { }
    }

    private sealed class FakeClaude(params string?[] replies) : IClaudeSession
    {
        public readonly List<string> Got = [];
        public int Interrupts;
        private int next;
        private ClaudeTurn? hanging;
        public bool IsRunning { get; private set; }
        public void Start(GlideSettings settings) => IsRunning = true;
        public void Stop() => IsRunning = false;
        public void Interrupt() { Interrupts++; hanging?.Post(new ClaudeEvent.Result(false, "interrupted", 0, false)); }

        public ClaudeTurn Send(string text, byte[]? jpeg)
        {
            Got.Add(text);
            var turn = new ClaudeTurn();
            var reply = next < replies.Length ? replies[next++] : "done";
            turn.Post(new ClaudeEvent.MessageStart());
            if (reply is null) { hanging = turn; return turn; } // Still thinking.
            bool hang = reply.EndsWith("<hang>");
            foreach (var c in reply.Replace("<hang>", "").Chunk(5)) turn.Post(new ClaudeEvent.TextDelta(new string(c)));
            if (hang) { hanging = turn; return turn; }
            turn.Post(new ClaudeEvent.MessageStop());
            turn.Post(new ClaudeEvent.Result(false, reply, 100, false));
            return turn;
        }
    }

    private sealed class FakeUI : IAgentUI
    {
        public readonly List<string> Asked = [], Messages = [], Errors = [];
        public Func<string, bool> Answer = _ => true;
        public void PhaseChanged(AgentPhase phase) { }
        public void Activity(string? text) { }
        public void Said(string text) => Messages.Add(text);
        public void Error(string text) => Errors.Add(text);
        public void TaskStarted(string instruction) { }
        public Task<bool> Confirm(string question, CancellationToken ct) { Asked.Add(question); return Task.FromResult(Answer(question)); }
    }

    private readonly FakeDesktop desk = new();
    private readonly FakeUI ui = new();

    private Agent Make(FakeClaude claude, GlideSettings? s = null) => new(desk, claude, ui, () => s ?? new GlideSettings { InstantCommands = false })
    {
        SettleDelay = TimeSpan.Zero, SettlePoll = TimeSpan.FromMilliseconds(2), SettleLimit = TimeSpan.FromMilliseconds(20),
    };

    private async Task Run(FakeClaude claude, string task = "do it", GlideSettings? s = null)
    {
        var agent = Make(claude, s);
        agent.Submit(task);
        await agent.Current.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(agent.IsBusy);
    }

    [Fact]
    public async Task RunsCommandsInOrderAndFinishes()
    {
        var claude = new FakeClaude("click #2\ntype \"hello\"\nlook\nclick #3\n", "done");
        await Run(claude);
        Assert.Equal(["click 120,10", "type hello"], desk.Did);
        Assert.Equal(2, claude.Got.Count);
        Assert.Contains("<user>do it</user>", claude.Got[0]);
        Assert.Contains("1 line(s) after look were not run", claude.Got[1]);
    }

    [Fact]
    public async Task FailureDropsTheRestAndIsReported()
    {
        desk.FailOn = "click 120,10";
        var claude = new FakeClaude("click #1\nclick #2\ntype \"secret plan\"\ndone", "say \"Sorry.\"");
        await Run(claude);
        Assert.Equal(["click 70,10"], desk.Did);
        Assert.Contains("it broke", claude.Got[1]);
        Assert.Contains("skipped 1 later command", claude.Got[1]);
        Assert.Contains("your done was not accepted", claude.Got[1]);
        Assert.Equal(["Sorry."], ui.Messages);
    }

    [Fact]
    public async Task RefusedLineKeepsWhatCameBefore()
    {
        var claude = new FakeClaude("click #1\ntype \"half\nkey enter\ndone", "done");
        await Run(claude);
        Assert.Equal(["click 70,10"], desk.Did);
        Assert.Contains("unterminated quote", claude.Got[1]);
    }

    [Fact]
    public async Task MissingIdsAreRefused()
    {
        await Run(new FakeClaude("click #99\nclick #1", "done"));
        Assert.Empty(desk.Did);
    }

    [Fact]
    public async Task AsksBeforeRiskyStepsAndStopsOnNo()
    {
        desk.Elements.Add(SafetyTests.E(20, "button", "Send"));
        ui.Answer = _ => false;
        await Run(new FakeClaude("click #1\nclick #20\nclick #2\ndone"));
        Assert.Single(ui.Asked);
        Assert.Equal(["click 70,10"], desk.Did);
        Assert.Equal(["Okay, I stopped there."], ui.Messages);
    }

    [Fact]
    public async Task AutoApproveSkipsTheQuestion()
    {
        desk.Elements.Add(SafetyTests.E(20, "button", "Send"));
        ui.Answer = _ => false;
        await Run(new FakeClaude("click #20\ndone"), s: new GlideSettings { InstantCommands = false, AutoApprove = true });
        Assert.Empty(ui.Asked);
        Assert.Single(desk.Did);
    }

    [Fact]
    public async Task ModelConfirmIsNotAskedTwice()
    {
        desk.Elements.Add(SafetyTests.E(20, "button", "Send"));
        await Run(new FakeClaude("confirm \"Send the email to Sam?\"\nclick #20\ndone"));
        Assert.Equal(["Send the email to Sam?"], ui.Asked);
    }

    [Fact]
    public async Task HarmlessConfirmDoesNotCoverDelete()
    {
        desk.Elements.Add(SafetyTests.E(20, "button", "Delete account"));
        await Run(new FakeClaude("confirm \"Open settings?\"\nclick #20\ndone"));
        Assert.Equal(2, ui.Asked.Count);
    }

    [Fact]
    public async Task ChecksTheDialogThatOpenedDuringTheBatch()
    {
        desk.Default = SafetyTests.E(50, "button", "Yes", "Permanently delete this file?");
        await Run(new FakeClaude("key enter\ndone"));
        Assert.Contains("Permanently delete", Assert.Single(ui.Asked));
    }

    [Fact]
    public async Task PasswordFieldsAsk()
    {
        desk.FocusNow = SafetyTests.E(9, "password", "Password");
        await Run(new FakeClaude("type \"abc\"\ndone"));
        Assert.Equal(["Type into a password field?"], ui.Asked);
    }

    [Fact]
    public async Task SetRefusesWhenFocusWentElsewhere()
    {
        await Run(new FakeClaude("set #1 \"x\"", "done")); // #1 is a button, so select-all would hit something else.
        Assert.Empty(desk.Did);
    }

    [Fact]
    public async Task StopsWhenNothingChanges()
    {
        desk.Reacts = false;
        await Run(new FakeClaude("click #1", "click #1", "click #1", "click #1", "click #1"));
        Assert.Equal(3, desk.Did.Count);
        Assert.Contains("kept repeating", Assert.Single(ui.Messages));
    }

    [Fact]
    public async Task StopsAfterRepeatedFailures()
    {
        desk.FailOn = "click 70,10";
        var claude = new FakeClaude(Enumerable.Repeat("click #1", 10).ToArray());
        await Run(claude);
        Assert.Contains("commands kept failing", Assert.Single(ui.Messages));
        Assert.True(claude.Got.Count <= 4);
    }

    [Fact]
    public async Task DoneIsCheckedAgainstTheScreen()
    {
        desk.Reacts = false;
        var claude = new FakeClaude("click #1\ndone", "done");
        await Run(claude);
        Assert.Contains("the screen didn't change", claude.Got[1]);
    }

    [Fact]
    public async Task StepLimitPauses()
    {
        await Run(new FakeClaude(Enumerable.Range(0, 9).Select(i => $"click #{i + 1}").ToArray()), s: new GlideSettings { MaxStepsPerTask = 2, InstantCommands = false });
        Assert.Contains("paused after 2 steps", Assert.Single(ui.Messages));
    }

    [Fact]
    public async Task ProseIsSpokenAndUnusableRepliesGetOneReminder()
    {
        await Run(new FakeClaude("The answer is four."));
        Assert.Equal(["The answer is four."], ui.Messages);
        var claude = new FakeClaude("frobnicate", "frobnicate");
        await Run(claude);
        Assert.Equal(2, claude.Got.Count);
        Assert.Contains("could not be run", claude.Got[1]);
    }

    [Fact]
    public async Task InstantCommandsSkipTheModelAndFallBack()
    {
        var claude = new FakeClaude("done");
        await Run(claude, "open Calculator", new GlideSettings());
        Assert.Equal(["open Calculator"], desk.Did);
        Assert.Empty(claude.Got);
        desk.FailOn = "open Nothing";
        await Run(claude, "open Nothing", new GlideSettings());
        Assert.Contains("it broke", Assert.Single(claude.Got));
    }

    [Fact]
    public async Task ScreenshotsOnRequest()
    {
        await Run(new FakeClaude("look screenshot", "done"));
        Assert.Equal(ScreenshotMode.Always, desk.LastMode);
    }

    [Fact]
    public async Task SteeringInterruptsAndFollowsTheNewInstruction()
    {
        var claude = new FakeClaude("click #1\n<hang>", "done");
        var agent = Make(claude);
        agent.Submit("first");
        await Until(() => desk.Did.Count == 1);
        agent.Submit("second");
        await agent.Current.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, claude.Interrupts);
        Assert.Contains("New instruction while you were working", claude.Got[1]);
        Assert.Contains("<user>second</user>", claude.Got[1]);
    }

    [Fact]
    public async Task StopEndsTheTask()
    {
        var claude = new FakeClaude((string?)null);
        var agent = Make(claude);
        agent.Submit("first");
        await Until(() => claude.Got.Count == 1);
        agent.Stop();
        await agent.Current.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal((false, AgentPhase.Idle, 1), (agent.IsBusy, agent.Phase, claude.Interrupts));
        Assert.Empty(ui.Errors);
    }

    [Fact]
    public async Task TakeoverPausesThenLooksAgain()
    {
        var claude = new FakeClaude("click #1\n<hang>", "done");
        var agent = Make(claude);
        agent.Submit("first");
        await Until(() => desk.Did.Count == 1);
        agent.UserTookOver();
        Assert.Equal(AgentPhase.Paused, agent.Phase);
        agent.UserResumed();
        await agent.Current.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains("The user took over", claude.Got[1]);
    }

    private static async Task Until(Func<bool> met)
    {
        var watch = Stopwatch.StartNew();
        while (!met()) { Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10)); await Task.Delay(5); }
    }

    /// <summary>One short task with the real Claude Code CLI and a pretend desktop. Runs only when GLIDE_CLAUDE is set, since it uses the account signed in there.</summary>
    [Fact]
    public async Task RealClaudeFollowsTheProtocol()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GLIDE_CLAUDE"))) return;
        desk.Elements = [SafetyTests.E(1, "button", "Open"), SafetyTests.E(2, "button", "Print"), SafetyTests.E(3, "textarea", "Text")];
        using var session = new ClaudeSession(Directory.CreateTempSubdirectory("glide").FullName);
        var agent = new Agent(desk, session, ui, () => new GlideSettings { InstantCommands = false });
        agent.Submit("click into the text area, type the word banana, and that's all");
        await agent.Current.WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Empty(ui.Errors);
        Assert.Contains("type banana", desk.Did);
    }

    [Fact]
    public void DecodesTheCliStream()
    {
        Assert.Equal(new ClaudeEvent.TextDelta("hi"),
            ClaudeSession.Decode("""{"type":"stream_event","event":{"type":"content_block_delta","delta":{"type":"text_delta","text":"hi"}}}""").Event);
        Assert.Equal(new ClaudeEvent.Result(false, "ok", 12, false),
            ClaudeSession.Decode("""{"type":"result","subtype":"success","is_error":false,"result":"ok","usage":{"input_tokens":5,"output_tokens":7}}""").Event);
        Assert.Equal("r1", ClaudeSession.Decode("""{"type":"control_request","request_id":"r1","request":{}}""").Request);
        Assert.Null(ClaudeSession.Decode("garbage").Event);
        Assert.Contains("isn't signed in", Agent.ErrorMessage("Not logged in · Please run /login", null));
        Assert.True(ClaudeSession.IsParentSessionVariable("CLAUDE_CODE_ENTRYPOINT"));
        Assert.False(ClaudeSession.IsParentSessionVariable("CLAUDE_CODE_USE_BEDROCK"));
    }
}
