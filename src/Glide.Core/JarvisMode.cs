namespace Glide.Core;

/// <summary>The microphone side of Jarvis mode, implemented by the voice listener.</summary>
public interface IListener
{
    bool IsListening { get; }
    /// <summary>The words of the current utterance so far.</summary>
    string Pending { get; }
    void CommitNow();
    void StartOver();
}

public interface ISpeaker
{
    bool IsSpeaking { get; }
    void Stop();
}

/// <summary>The last exchange with the assistant, if it was moments ago.</summary>
public sealed record RecentExchange(string Request, string Reply);

/// <summary>
/// Decides which overheard words are requests. Everything else is dropped on this PC: no cloud model sees it.
/// Call it from one thread.
/// </summary>
public sealed class JarvisMode(Func<GlideSettings> settings, IListener listener, ISpeaker speaker)
{
    public required Action<string> Submit { get; init; }
    public required Action StopTask { get; init; }
    /// <summary>Speaks and shows a message.</summary>
    public required Action<string> Say { get; init; }
    /// <summary>Shows a short note without speaking it.</summary>
    public required Action<string> Note { get; init; }
    /// <summary>A short sound: "I'm listening".</summary>
    public Action Chime { get; init; } = () => { };
    /// <summary>Judges on this PC whether a sentence was meant for the assistant; null when no local model is available.</summary>
    public Func<string, RecentExchange?, Task<bool>>? Judge { get; set; }
    /// <summary>The voiceprint of a clip, or null when it holds too little speech.</summary>
    public Func<float[], double, Task<float[]?>>? Embed { get; init; }
    public Func<float[]?, Task<bool>>? IsUser { get; init; }
    public Func<bool> VoiceIsLearned { get; init; } = () => false;
    public Action<IReadOnlyList<float[]>> SaveVoice { get; init; } = _ => { };
    /// <summary>Whether sound plays through headphones, where the microphone can't pick up replies.</summary>
    public Func<bool> Headphones { get; init; } = () => false;
    public Func<DateTime> Now { get; init; } = () => DateTime.UtcNow;
    /// <summary>What happened to an utterance, without the words themselves.</summary>
    public Action<string> Log { get; init; } = _ => { };

    private const int SamplesNeeded = 4, MaxAdditions = 4;
    /// <summary>New words this soon after a request was sent belong to it.</summary>
    private static readonly TimeSpan ContinuationWindow = TimeSpan.FromSeconds(3);
    /// <summary>How long after the last request or reply the user is still taken to be in conversation.</summary>
    private static readonly TimeSpan ConversationWindow = TimeSpan.FromSeconds(60);

    private DateTime? calledUntil;
    private (List<float[]> Samples, DateTime Until)? learning;
    private (string Text, DateTime At, int Additions)? lastRequest;
    private (string Text, DateTime At)? lastReply;
    private bool continuing, stopped, hadWords, overheardReply;
    private Task tail = Task.CompletedTask;

    private bool IsOpen => settings().OpenListening && Judge is not null;
    public bool IsAwaitingWords => calledUntil > Now() || learning?.Until > Now();
    /// <summary>Completes when every utterance so far has been handled (for tests).</summary>
    public Task Settled => tail;

    private bool IsAddressed(string text) => IsAwaitingWords || continuing || WakeWord.Match(text) is not null;

    /// <summary>How long a silence ends this utterance.</summary>
    public double PauseAfter(string text) =>
        IsAddressed(text) || IsOpen ? WakeWord.Pause(text, settings().VoiceCommitPause) : Math.Max(settings().VoiceCommitPause, 0.9);

    private RecentExchange? Recent
    {
        get
        {
            if (lastRequest is not { } request) return null;
            var reply = lastReply is { } r && r.At >= request.At ? r : ((string Text, DateTime At)?)null;
            return Now() - (reply?.At ?? request.At) < ConversationWindow ? new RecentExchange(request.Text, reply?.Text ?? "") : null;
        }
    }

    private bool AskedQuestion => Recent?.Reply.TrimEnd().EndsWith('?') ?? false;

    /// <summary>The shortcut: same as saying the name. Pressing again sends what was said so far, or cancels.</summary>
    public void Call()
    {
        if (listener.IsListening && listener.Pending.Length > 0 && IsAddressed(listener.Pending)) { listener.CommitNow(); return; }
        speaker.Stop();
        if (calledUntil > Now()) { calledUntil = null; Note("Cancelled"); return; }
        listener.StartOver();
        calledUntil = Now().AddSeconds(12);
        Chime();
    }

    /// <summary>The assistant answered. A question's answer doesn't need the name, except on loudspeakers, where it would hear itself.</summary>
    public void Replied(string text)
    {
        lastReply = (text, Now());
        if (IsOpen || !settings().JarvisMode || !Headphones() || IsAwaitingWords || !text.TrimEnd().EndsWith('?')) return;
        calledUntil = Now().AddSeconds(text.Length / 14.0 + 12); // Time to speak the question, then to answer it.
    }

    /// <summary>
    /// Follows the live words; empty ends the utterance. Returns whether to show them: other people's conversations don't
    /// appear on screen.
    /// </summary>
    public bool Hearing(string text)
    {
        if (text.Length == 0) { hadWords = false; return false; }
        if (speaker.IsSpeaking && WakeWord.HasName(text)) speaker.Stop(); // Saying the name over a reply silences it.
        if (speaker.IsSpeaking && !Headphones()) overheardReply = true;
        bool isStart = !hadWords;
        hadWords = true;
        if (calledUntil is { } until && until > Now())
        {
            var later = Now().AddSeconds(8);
            if (later > until) calledUntil = later;
            return true;
        }
        if (isStart && learning is null && lastRequest is { } last && last.Additions < MaxAdditions && Now() - last.At < ContinuationWindow
            && (!speaker.IsSpeaking || Headphones())) continuing = true;
        // Really talking, not a cough: don't act or answer on half of it.
        if (continuing && !stopped && WakeWord.Match(text) is null && WakeWord.Count(text) >= 3)
        {
            stopped = true;
            Log("Still talking: holding the task");
            speaker.Stop();
            StopTask();
        }
        return IsAddressed(text);
    }

    /// <summary>A finished utterance. Handled strictly in order.</summary>
    public void Heard(string text, float[]? audio)
    {
        var (wasContinuing, wasStopped, echo, before) = (continuing, stopped, overheardReply, tail);
        continuing = stopped = overheardReply = hadWords = false;
        bool relevant = IsAwaitingWords || wasContinuing || WakeWord.MightContain(text)
                        || (IsOpen && (WakeWord.Count(text) >= 2 || WakeWord.IsStop(text) || AskedQuestion));
        if (!relevant) return;
        tail = Next();

        async Task Next()
        {
            await before;
            try { await Handle(text, audio, wasContinuing, wasStopped, echo); }
            catch (Exception e) when (e is not OutOfMemoryException) { Log($"Couldn't handle an utterance: {e.GetType().Name}"); }
        }
    }

    private async Task Handle(string text, float[]? audio, bool wasContinuing, bool wasStopped, bool echo)
    {
        if (!settings().JarvisMode) return;
        int words = WakeWord.Count(text);
        if (learning is { } lesson)
        {
            if (lesson.Until > Now()) { await Learn(lesson.Samples, audio, lesson.Until); return; }
            learning = null;
            Say("I didn't hear enough to learn your voice. Say my name and learn my voice to try again.");
            return;
        }

        var command = WakeWord.Match(text);
        // The name was just said in the user's voice: the request after it isn't checked again, since a couple of words
        // are too short to judge.
        bool isFollowUp = calledUntil > Now();
        if (isFollowUp) command ??= text;

        if (command is null && wasContinuing && lastRequest is { } last)
        {
            if (WakeWord.IsStop(text)) command = text;
            else if (IsOpen && !await Judge!(text, new RecentExchange(last.Text, "")))
            {
                Log($"Not part of the request: {words} words");
                if (wasStopped) Submit(last.Text); // It was held for nothing: carry on.
                return;
            }
            else if (wasStopped || words >= 2)
            {
                // Plain joined text: no notes about how it was joined.
                var whole = last.Text + " " + text;
                lastRequest = (whole, Now(), last.Additions + 1);
                speaker.Stop();
                Log($"Added {words} words to the request");
                Submit(whole);
                return;
            }
        }
        if (command is null && IsOpen && !echo && !IsOwnReply(text))
        {
            if (WakeWord.IsStop(text)) command = text;
            else if (await Judge!(text, Recent))
            {
                if (WakeWord.NeedsName(text)) Note("Say “Jarvis” first to delete or pay for something");
                else command = text;
            }
        }
        if (command is null) { Log($"Ignored {words} words: not addressed"); return; }

        // Anyone may stop it; everything else needs the user's voice once it is known.
        if (WakeWord.IsStop(command))
        {
            calledUntil = null;
            lastRequest = null;
            speaker.Stop();
            StopTask();
            return;
        }
        if (!isFollowUp && settings().OnlyMyVoice && VoiceIsLearned() && IsUser is not null && !await IsUser(audio))
        {
            Note("Ignored: that didn't sound like you");
            return;
        }
        if (command.Length == 0)
        {
            calledUntil = Now().AddSeconds(9);
            Chime(); // A short sound, not words: people go straight on with the request.
        }
        else if (WakeWord.IsLearnVoice(command) && Embed is not null)
        {
            calledUntil = null;
            learning = ([], Now().AddSeconds(120));
            Say("Ready to learn your voice. Please say four sentences, about three seconds each, and pause after each one.");
        }
        else
        {
            calledUntil = null;
            speaker.Stop();
            lastRequest = (command, Now(), 0);
            Log($"Request sent: {WakeWord.Count(command)} words");
            Submit(command);
        }
    }

    /// <summary>On loudspeakers the microphone hears the reply too.</summary>
    private bool IsOwnReply(string text)
    {
        if (Headphones() || lastReply is not { } reply || Now() - reply.At >= ConversationWindow) return false;
        var said = Text.Words(reply.Text).ToHashSet();
        var heard = Text.Words(text);
        return heard.Count > 0 && heard.Count(said.Contains) >= 0.7 * heard.Count;
    }

    private async Task Learn(List<float[]> samples, float[]? audio, DateTime until)
    {
        // On loudspeakers its own voice must not end up in the voiceprint.
        if (speaker.IsSpeaking && !Headphones()) return;
        if (audio is null || await Embed!(audio, 1.2) is not { } sample) { Note("A little longer, please"); return; }
        samples = [.. samples, sample];
        if (samples.Count < SamplesNeeded)
        {
            learning = (samples, until);
            Note($"Learning your voice: {samples.Count} of {SamplesNeeded}");
            Chime();
            return;
        }
        learning = null;
        SaveVoice(samples);
        Say("Voice profile complete. From now on, I answer only to you.");
    }
}
