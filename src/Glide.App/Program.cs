using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Glide.Core;
using Glide.Voice;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace Glide.App;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // Numbers in commands and prompts always use a point, whatever the PC's region.
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        if (args is ["--self-test", var report]) return SelfTest.Run(report);
        using var single = new Mutex(true, @"Local\GlideForWindows", out bool first);
        if (!first) return 0;
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        Assistant? assistant = null;
        app.Startup += (_, _) => assistant = new Assistant();
        app.DispatcherUnhandledException += (_, e) => 
        {
            if (assistant is null) return; // It couldn't start: end instead of staying behind unseen.
            assistant.Error("Something went wrong: " + e.Exception.Message);
            e.Handled = true;
        };
        app.Run();
        assistant?.Dispose();
        return 0;
    }
}

/// <summary>Puts the parts together. Everything here runs on the UI thread.</summary>
internal sealed class Assistant : IAgentUI, IDisposable
{
    private static readonly string Roaming = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Glide");
    private static readonly string Local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Glide");
    private static readonly string SettingsFile = Path.Combine(Roaming, "settings.json");

    private readonly Dispatcher ui = Dispatcher.CurrentDispatcher;
    private GlideSettings settings = GlideSettings.Load(SettingsFile);
    private readonly Panel panel = new();
    private readonly Overlay overlay;
    private readonly Desktop desktop;
    private readonly ClaudeSession session;
    private readonly Agent agent;
    private readonly Hooks hooks;
    private readonly Speaker speaker = new();
    private readonly Forms.NotifyIcon tray;
    private readonly DispatcherTimer resume = new() { Interval = TimeSpan.FromSeconds(2.5) }, tuck = new() { Interval = TimeSpan.FromSeconds(12) };
    private SettingsWindow? settingsWindow;

    // Voice; null until it is turned on
    private readonly VoiceModels models = new(Path.Combine(Local, "models"));
    private Task voiceStart = Task.CompletedTask;
    private Listener? listener;
    private SpeechToText? recognizer;
    private KokoroVoice? natural;
    private VoiceID? voiceId;
    private Microphone? microphone;
    private AddresseeCheck? addressee;
    private JarvisMode? jarvis;

    public Assistant()
    {
        overlay = new Overlay(() => settings);
        desktop = new Desktop(() => settings, overlay) { StepAside = panel.StepAside };
        session = new ClaudeSession(Directory.CreateDirectory(Path.Combine(Local, "work")).FullName);
        agent = new Agent(desktop, session, this, () => settings);
        hooks = new Hooks(Call, Stop);
        hooks.ForegroundChanged += desktop.ForegroundChanged;
        hooks.UserActed += () => ui.BeginInvoke(UserActed);
        desktop.ForegroundChanged(Native.GetForegroundWindow());
        resume.Tick += (_, _) => { resume.Stop(); agent.UserResumed(); };
        tuck.Tick += (_, _) => { tuck.Stop(); if (!agent.IsBusy && !panel.IsAsking && !panel.IsActive) panel.Hide(); };
        panel.Submitted += Submit;
        panel.StopPressed += Stop;

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Type a request", null, (_, _) => panel.Reveal(true));
        menu.Items.Add("Stop", null, (_, _) => Stop());
        menu.Items.Add("New conversation", null, (_, _) => agent.NewConversation());
        menu.Items.Add("Settings…", null, (_, _) => ShowSettings());
        menu.Items.Add("Quit Glide", null, (_, _) => Application.Current.Shutdown());
        tray = new Forms.NotifyIcon { Icon = System.Drawing.SystemIcons.Application, Text = "Glide", ContextMenuStrip = menu, Visible = true };
        tray.DoubleClick += (_, _) => panel.Reveal(true);

        panel.Reveal(true);
        panel.Status(hooks.CallRegistered ? "Ctrl+Alt+Space opens Glide. Ctrl+Alt+Backspace stops it." : "Another app uses Ctrl+Alt+Space. Open Glide from its icon next to the clock.");
        agent.Prewarm();
        ApplyVoice();
    }

    private void Call()
    {
        if (settings.JarvisMode && jarvis is not null) { panel.Reveal(false); jarvis.Call(); }
        else panel.Reveal(true);
    }

    private void Submit(string text)
    {
        if (panel.IsAsking && text.Trim().TrimEnd('.', '!').ToLowerInvariant() is var answer)
        {
            if (answer is "yes" or "yes please" or "yes do it" or "go ahead") { panel.Answer(true); return; }
            if (answer is "no" or "no thanks" or "don't") { panel.Answer(false); return; }
        }
        agent.Submit(text);
    }

    private void Stop() { resume.Stop(); speaker.Stop(); if (panel.IsAsking) panel.Answer(false); agent.Stop(); overlay.Clear(); }

    private void UserActed()
    {
        // Typing or clicking in Glide's own bar isn't taking over.
        if (!settings.PauseOnUserInput || panel.IsActive || panel.IsMouseOver) return;
        if (agent.Phase == AgentPhase.Paused) { resume.Stop(); resume.Start(); return; }
        agent.UserTookOver();
        if (agent.Phase != AgentPhase.Paused) return;
        panel.Status("Paused while you use the PC");
        resume.Start();
    }

    // What the agent tells the user; it may call from its worker.
    public void PhaseChanged(AgentPhase phase) => ui.BeginInvoke(() =>
    {
        panel.Busy(phase);
        tuck.Stop();
        if (phase is AgentPhase.Idle or AgentPhase.Error) tuck.Start(); else panel.Reveal(false);
    });
    public void Activity(string? text) => ui.BeginInvoke(() => { if (!panel.IsAsking && text is not null) panel.Status(text); });
    public void TaskStarted(string instruction) => ui.BeginInvoke(() => { overlay.Clear(); panel.Status(Core.Text.Short(instruction, 120)); });
    public void Error(string text) => ui.BeginInvoke(() => { panel.Reveal(false); panel.Status(text, true); });
    public Task<bool> Confirm(string question, CancellationToken ct) => ui.Invoke(() => { if (settings.SpeakReplies) speaker.Say(question); return panel.Ask(question, ct); });
    public void Said(string text) => ui.BeginInvoke(() =>
    {
        panel.Reveal(false);
        panel.Status(text, true);
        if (settings.SpeakReplies) speaker.Say(text);
        jarvis?.Replied(text);
    });

    private void ShowSettings()
    {
        if (settingsWindow is not null) { settingsWindow.Activate(); return; }
        settingsWindow = new SettingsWindow(settings, voiceId?.IsLearned ?? File.Exists(VoiceprintFile), Changed, s => { settings = s; Changed(); }, () => { if (voiceId is not null) voiceId.Forget(); else File.Delete(VoiceprintFile); });
        settingsWindow.Closed += (_, _) => settingsWindow = null;
        settingsWindow.Show();
        settingsWindow.Activate();
    }

    private static string VoiceprintFile => Path.Combine(Local, "voiceprint.json");

    private void Changed()
    {
        settings.Save(SettingsFile);
        using (var run = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
        {
            if (settings.StartWithWindows) run.SetValue("Glide", $"\"{Environment.ProcessPath}\"");
            else run.DeleteValue("Glide", false);
        }
        agent.NewConversation();
        ApplyVoice();
    }

    /// <summary>Starts or stops the voice side to match the settings.</summary>
    private async void ApplyVoice()
    {
        try { await voiceStart; } catch (Exception e) when (e is not OutOfMemoryException) { }
        await (voiceStart = Voice());
    }

    private async Task Voice()
    {
        microphone?.Dispose();
        microphone = null;
        if (!settings.JarvisMode) return;
        try
        {
            if (!models.Ready)
            {
                if (!await panel.Ask("Jarvis needs about 650 MB of speech models. Download them now?", default)) { settings.JarvisMode = false; settings.Save(SettingsFile); return; }
                await models.Download(new Progress<double>(p => panel.Status($"Downloading speech models: {p:P0}")), default);
            }
            if (listener is null)
            {
                panel.Status("Loading speech models…");
                (recognizer, natural, voiceId) = await Task.Run(() => (new SpeechToText(models), new KokoroVoice(models), new VoiceID(models, VoiceprintFile)));
                speaker.Natural = natural;
                listener = new Listener(models, recognizer);
                jarvis = new JarvisMode(() => settings, listener, speaker)
                {
                    Submit = Submit, StopTask = Stop, Say = t => { panel.Reveal(false); panel.Status(t, true); speaker.Say(t); }, Note = t => { panel.Reveal(false); panel.Status(t); tuck.Start(); },
                    Chime = System.Media.SystemSounds.Asterisk.Play, Headphones = AudioDevices.Headphones, VoiceIsLearned = () => voiceId.IsLearned, SaveVoice = voiceId.Save,
                    Embed = (sound, seconds) => Task.Run(() => voiceId.Embed(sound, seconds)), IsUser = sound => Task.Run(() => voiceId.IsUser(sound)),
                };
                listener.PauseAfter = t => ui.Invoke(() => jarvis.PauseAfter(t));
                listener.Hearing += t => ui.BeginInvoke(() => { if (settings.JarvisMode && jarvis.Hearing(t) && !panel.IsAsking) { panel.Reveal(false); panel.Status(t); } });
                listener.Heard += (t, sound) => ui.BeginInvoke(() => jarvis.Heard(t, sound));
            }
            addressee?.Dispose();
            addressee = null;
            jarvis!.Judge = null;
            var hint = "Say “Jarvis” and what you want.";
            if (settings.OpenListening)
            {
                addressee = new AddresseeCheck(settings.AddresseeModel);
                if (await addressee.IsAvailable()) { jarvis.Judge = addressee.IsForAssistant; _ = addressee.IsForAssistant("warm up", null); }
                else hint = $"Ollama with {settings.AddresseeModel} isn't running, so say “Jarvis” before each request.";
            }
            microphone = new Microphone(() => settings.UseBuiltInMicrophone, listener.Accept, Error);
            microphone.Start();
            panel.Status(hint);
        }
        catch (Exception e) when (e is not OutOfMemoryException) { Error("Voice couldn't start: " + e.Message); }
    }

    public void Dispose()
    {
        tray.Dispose();
        hooks.Dispose();
        microphone?.Dispose();
        speaker.Dispose();
        agent.Stop();
        session.Dispose();
    }
}
