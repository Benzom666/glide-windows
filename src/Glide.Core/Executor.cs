using System.Threading.Channels;
using static Glide.Core.GlideAction;

namespace Glide.Core;

/// <summary>A step that can't run. The message goes to the model.</summary>
public sealed class StepFailedException(string message) : Exception(message);

/// <summary>Takes the screenshot of an observation: never, always, or only when the element list isn't enough.</summary>
public enum ScreenshotMode { Never, Always, WhenSparse }

/// <summary>The Windows desktop: reading the screen and acting on it. Implemented by the app, faked in tests.</summary>
public interface IDesktop
{
    Task<Screen> Observe(ScreenshotMode mode, int maxWidth, CancellationToken ct);
    /// <summary>The app that would get the keys: display name and process name. Empty when it is Glide itself.</summary>
    (string App, string Process) Front();
    /// <summary>The element as it is now, or null when it is gone.</summary>
    Task<Element?> Live(int id, CancellationToken ct);
    Task<Element?> LiveFocus(CancellationToken ct);
    /// <summary>The default button of the dialog in front, if there is one.</summary>
    Task<Element?> DefaultButton(CancellationToken ct);
    Task<bool> Focus(int id, CancellationToken ct);
    /// <summary>Makes sure keys go to the user's window, not to Glide's. Throws when they can't.</summary>
    Task PrepareKeyboard(CancellationToken ct);

    Task Click(Pt at, MouseButton button, int count, Mods mods, CancellationToken ct);
    Task Move(Pt at, CancellationToken ct);
    Task Drag(Pt from, Pt to, CancellationToken ct);
    Task Scroll(Pt? at, int dx, int dy, CancellationToken ct);
    Task Type(string text, CancellationToken ct);
    Task Press(KeyCombo combo, CancellationToken ct);
    /// <summary>Opens an app or address and says what happened. <paramref name="approve"/> asks the user first (programs, scripts).</summary>
    Task<string> Open(string what, Func<string, Task> approve, CancellationToken ct);
    /// <summary>Shows a drawing. The rectangle and points are in screen pixels.</summary>
    void Show(DrawKind kind, Box? around, IReadOnlyList<Pt> points, string? label, string? color);
    void ClearDrawings();
}

/// <summary>What the agent tells the user.</summary>
public interface IAgentUI
{
    void PhaseChanged(AgentPhase phase);
    void Activity(string? text);
    void Said(string text);
    void Error(string text);
    void TaskStarted(string instruction);
    Task<bool> Confirm(string question, CancellationToken ct);
}

/// <summary>
/// Runs one batch of commands in order while the model is still writing. When a command that touches the UI fails, the
/// rest of the batch is dropped and reported, since it was planned on that step having worked.
/// </summary>
public sealed class Executor(IDesktop desktop, IAgentUI ui, Func<string, CancellationToken, Task> confirm)
{
    private readonly List<string> feedback = [];
    private readonly List<string> skipped = [];
    private Channel<GlideAction> queue = Channel.CreateUnbounded<GlideAction>();
    private Task worker = Task.CompletedTask;
    private CancellationTokenSource? batch;
    private Screen? screen;
    private string? approved;

    /// <summary>The first command of the batch that failed, and why.</summary>
    public (string Command, string Error)? Failure { get; private set; }

    public void Begin(Screen? seen, CancellationToken ct)
    {
        screen = seen;
        Failure = null;
        approved = null;
        skipped.Clear();
        queue = Channel.CreateUnbounded<GlideAction>();
        var reader = queue.Reader;
        batch = CancellationTokenSource.CreateLinkedTokenSource(ct);
        worker = Run(reader, batch.Token);
    }

    /// <summary>Drops what is left of the batch and waits until the command in progress has stopped.</summary>
    public async Task Abort()
    {
        batch?.Cancel();
        try { await worker; } catch (Exception e) when (e is not OutOfMemoryException) { }
    }

    public void Enqueue(GlideAction action) => queue.Writer.TryWrite(action);

    /// <summary>A line refused before it ran: once the commands before it are done, the rest is dropped as if it had failed.</summary>
    public void Refuse(string command, string error) => Enqueue(new Refused(command, error));

    private sealed record Refused(string Command, string Error) : GlideAction;

    /// <summary>Waits until every queued command finished.</summary>
    public async Task Drain()
    {
        queue.Writer.TryComplete();
        await worker;
        if (skipped.Count == 0) return;
        feedback.Add($"skipped {skipped.Count} later command(s) because “{Failure?.Command}” failed; don't repeat a step that may have worked. "
                     + $"Skipped: {string.Join("; ", skipped.Take(5))}{(skipped.Count > 5 ? "; …" : "")}");
        skipped.Clear();
    }

    public List<string> TakeFeedback()
    {
        var f = feedback.ToList();
        feedback.Clear();
        return f;
    }

    private async Task Run(ChannelReader<GlideAction> reader, CancellationToken ct)
    {
        await foreach (var action in reader.ReadAllAsync(ct))
        {
            if (action is Refused refused) { Failure ??= (refused.Command, refused.Error); continue; }
            if (Failure is not null)
            {
                if (action is not (Confirm or Look or Done)) skipped.Add(action.Describe());
                continue;
            }
            // An approved confirm covers the next command that does something, and only that one.
            var covering = approved;
            if (action.TouchesUI) approved = null;
            try { await Perform(action, covering, ct); }
            catch (StepFailedException e)
            {
                feedback.Add($"{action.Describe()} failed: {e.Message}");
                ui.Activity($"Couldn't {char.ToLowerInvariant(action.Describe()[0])}{action.Describe()[1..]}: {e.Message}");
                if (action.TouchesUI) Failure = (action.Describe(), e.Message);
            }
            ct.ThrowIfCancellationRequested();
        }
    }

    private async Task Perform(GlideAction action, string? covering, CancellationToken ct)
    {
        ui.Activity(Phrase(action));
        switch (action)
        {
            case Click c:
                await desktop.Click(await Resolve(c.At, true, ct), c.Button, c.Count, c.Mods, ct);
                break;
            case Move m: await desktop.Move(await Resolve(m.At, false, ct), ct); break;
            case Drag d: await desktop.Drag(await Resolve(d.From, false, ct), await Resolve(d.To, false, ct), ct); break;
            case Scroll s: await desktop.Scroll(s.At is null ? null : await Resolve(s.At, false, ct), s.Dx, s.Dy, ct); break;

            case TypeText t:
                await desktop.PrepareKeyboard(ct);
                await TypeChecked(t.Text, covering, ct);
                break;

            case SetText t:
            {
                var at = await Resolve(t.At, true, ct);
                await desktop.PrepareKeyboard(ct);
                if (t.At is not Target.Element e || !await desktop.Focus(e.Id, ct)) await desktop.Click(at, MouseButton.Left, 1, Mods.None, ct);
                // Selecting all and typing over it in the wrong place would destroy other text.
                if (await desktop.LiveFocus(ct) is { IsTextInput: false } focus)
                    throw new StepFailedException($"{t.At} didn't take the keyboard focus (a {focus.Role} has it); click it and type instead");
                await desktop.Press(new KeyCombo(Mods.Ctrl, "a"), ct);
                if (t.Text.Length == 0) await desktop.Press(new KeyCombo(Mods.None, "backspace"), ct);
                else await TypeChecked(t.Text, covering, ct);
                break;
            }

            case Keys k:
                await desktop.PrepareKeyboard(ct);
                foreach (var combo in k.Combos)
                {
                    var (app, process) = desktop.Front();
                    if (RiskGate.GuardedShortcut(combo, app, process) is { } prompt && covering != prompt) await confirm(prompt, ct);
                    if (RiskGate.PressesButton(combo)) await CheckButton(combo.Key, covering, ct);
                    await desktop.Press(combo, ct);
                }
                break;

            case Open o:
                feedback.Add(await desktop.Open(o.What, q => confirm(q, ct), ct));
                break;
            case Wait w: await Task.Delay(w.Ms, ct); break;
            case Say s: ui.Said(s.Text); break;
            case Draw d: await ShowDrawing(d.Drawing, ct); break;
            case ClearDrawings: desktop.ClearDrawings(); break;
            case Confirm q:
                await confirm(q.Question, ct);
                approved = q.Question;
                break;
        }
    }

    /// <summary>
    /// Types in parts that end after a run of Tabs or Enters, because those keys can move the focus: from a user name to
    /// a password field, or onto a dialog's button.
    /// </summary>
    private async Task TypeChecked(string text, string? covering, CancellationToken ct)
    {
        int i = 0;
        bool passwordApproved = false;
        while (i < text.Length)
        {
            int end = i;
            while (end < text.Length && text[end] is not ('\n' or '\t' or '\r')) end++;
            if (end > i)
            {
                if (!passwordApproved && await desktop.LiveFocus(ct) is { Role: "password" }
                    && !Text.Words(covering).Any(w => w is "password" or "passcode" or "passwords"))
                {
                    await confirm("Type into a password field?", ct);
                    passwordApproved = true;
                }
                await desktop.Type(text[i..end], ct);
            }
            for (; end < text.Length && text[end] is '\n' or '\t' or '\r'; end++)
            {
                if (text[end] == '\r' && end + 1 < text.Length && text[end + 1] == '\n') continue;
                var key = text[end] == '\t' ? "tab" : "enter";
                if (key == "enter") await CheckButton(key, covering, ct);
                await desktop.Press(new KeyCombo(Mods.None, key), ct);
                if (end + 1 >= text.Length) return;
            }
            i = end;
        }
    }

    private async Task CheckButton(string key, string? covering, CancellationToken ct)
    {
        var question = RiskGate.LiveKeyQuestion(key, await desktop.LiveFocus(ct), await desktop.DefaultButton(ct), desktop.Front().App);
        if (question is not null && !question.CoveredBy(covering)) await confirm(question.Text, ct);
    }

    /// <summary>The screen point of a target, checked against the element as it is now.</summary>
    private async Task<Pt> Resolve(Target target, bool mustBeEnabled, CancellationToken ct)
    {
        if (target is Target.Point p)
        {
            if (screen is null) throw new StepFailedException("there is no screen to point at yet; look first");
            if (!screen.Canvas.Contains(p.At)) throw new StepFailedException($"{p} is outside the {screen.Canvas.Width}x{screen.Canvas.Height} canvas");
            return screen.Canvas.ToScreen(p.At);
        }
        int id = ((Target.Element)target).Id;
        var seen = screen?.Elements.FirstOrDefault(e => e.Id == id) ?? throw new StepFailedException($"no #{id} in the latest screen; use only listed ids");
        Element? live = null;
        // A button that a field typed into a moment ago enables can lag a little behind.
        for (int attempt = 0; attempt < 10; attempt++)
        {
            live = await desktop.Live(id, ct) ?? throw new StepFailedException($"#{id} is gone; look again");
            if (live.Enabled || !mustBeEnabled) break;
            await Task.Delay(30, ct);
        }
        if (mustBeEnabled && !live!.Enabled)
            throw new StepFailedException($"#{id} “{Text.Short(live.Label, 30)}” is disabled (greyed out), so it would do nothing; do what enables it first or look again");
        if (RiskGate.LabelChangeMatters(live!.Role, seen.Label, live.Label))
            throw new StepFailedException($"#{id} changed from “{Text.Clean(seen.Label, 30)}” to “{Text.Clean(live.Label, 30)}”; look again");
        if (live.Frame.W <= 0 || live.Frame.H <= 0) throw new StepFailedException($"#{id} isn't visible now; scroll to it or look again");
        return live.Frame.Center;
    }

    private async Task ShowDrawing(Drawing d, CancellationToken ct)
    {
        Box? around = null;
        if (d.Rect is { } r && screen is not null) around = screen.Canvas.ToScreen(r);
        else if (d.Target is Target.Element e)
            around = (await desktop.Live(e.Id, ct))?.Frame ?? throw new StepFailedException($"#{e.Id} is gone; look again");
        else if (d.Target is not null) { var at = await Resolve(d.Target, false, ct); around = new Box(at.X - 20, at.Y - 20, 40, 40); }
        var points = screen is null ? [] : (d.Points ?? []).Select(screen.Canvas.ToScreen).ToList();
        desktop.Show(d.Kind, around, points, d.Label, d.Color);
    }

    /// <summary>"Click “Save”" reads better than "Click #12".</summary>
    private string Phrase(GlideAction action)
    {
        var text = action.Describe();
        var target = action switch { Click c => c.At, Move m => m.At, SetText t => t.At, Scroll s => s.At, _ => null };
        return target is Target.Element e && screen?.Elements.FirstOrDefault(x => x.Id == e.Id) is { Label.Length: > 0 } element
            ? text.Replace(e.ToString(), $"“{Text.Clean(element.Label, 40)}”") : text;
    }
}
