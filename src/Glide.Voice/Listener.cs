using System.Threading.Channels;
using Glide.Core;
using SherpaOnnx;

namespace Glide.Voice;

/// <summary>
/// Turns 16 kHz mono sound into utterances: finds speech (Silero VAD), writes live words while someone talks, and ends the
/// utterance after a pause whose length depends on the words (<see cref="PauseAfter"/>). All work happens on one
/// background task; events are raised there too.
/// </summary>
public sealed class Listener : IListener, IDisposable
{
    private const int Rate = 16_000, Window = 512;
    private const double LongestSeconds = 35, PreRollSeconds = 0.4, LiveEverySeconds = 0.8, FirstCheckSeconds = 0.35;

    private readonly SpeechToText recognizer;
    private readonly VoiceActivityDetector vad;
    private readonly Channel<object> input = Channel.CreateBounded<object>(new BoundedChannelOptions(3000) { FullMode = BoundedChannelFullMode.DropOldest });
    private readonly Task worker;

    // Only touched by the worker
    private readonly List<float> utterance = [], waiting = [];
    private bool talking;
    private int silence, sinceLive, transcribedAt;

    private volatile string pending = "";
    private volatile bool listening = true;

    private enum Command { Commit, StartOver }

    /// <summary>The words so far while someone talks; empty when the utterance ended.</summary>
    public event Action<string>? Hearing;
    /// <summary>The final words of an utterance and its sound.</summary>
    public event Action<string, float[]>? Heard;
    /// <summary>Seconds of silence that end an utterance with these words.</summary>
    public Func<string, double> PauseAfter { get; set; } = _ => 0.8;

    public Listener(VoiceModels models, SpeechToText recognizer)
    {
        this.recognizer = recognizer;
        var c = new VadModelConfig { SampleRate = Rate };
        c.SileroVad.Model = models.Vad;
        c.SileroVad.MinSilenceDuration = 0.1f;
        c.SileroVad.MinSpeechDuration = 0.1f;
        vad = new VoiceActivityDetector(c, 30);
        worker = Task.Run(Work);
    }

    public bool IsListening { get => listening; set { listening = value; if (!value) StartOver(); } }
    public string Pending => pending;
    public void CommitNow() => input.Writer.TryWrite(Command.Commit);
    public void StartOver() => input.Writer.TryWrite(Command.StartOver);

    /// <summary>Sound from the microphone, 16 kHz mono.</summary>
    public void Accept(float[] samples) { if (listening) input.Writer.TryWrite(samples); }

    /// <summary>Ends the input and waits until everything was handled (tests).</summary>
    public Task Finish() { input.Writer.TryComplete(); return worker; }

    private async Task Work()
    {
        await foreach (var item in input.Reader.ReadAllAsync())
        {
            if (item is Command.StartOver) { Reset(); continue; }
            if (item is Command.Commit) { if (utterance.Count > 0 && talking) Commit(null); continue; }
            waiting.AddRange((float[])item);
            int used = 0;
            for (; waiting.Count - used >= Window; used += Window) Step(waiting.GetRange(used, Window).ToArray());
            waiting.RemoveRange(0, used);
        }
    }

    private void Step(float[] window)
    {
        vad.AcceptWaveform(window);
        while (!vad.IsEmpty()) vad.Pop(); // Only the live state is used; the utterance is cut here.
        bool speech = vad.IsSpeechDetected();
        utterance.AddRange(window);
        if (!talking)
        {
            if (!speech)
            {
                int extra = utterance.Count - (int)(PreRollSeconds * Rate);
                if (extra > 0) utterance.RemoveRange(0, extra);
                return;
            }
            talking = true;
            silence = sinceLive = transcribedAt = 0;
        }
        silence = speech ? 0 : silence + Window;
        sinceLive += Window;
        if (utterance.Count >= LongestSeconds * Rate) { Commit(null); return; }
        if (speech)
        {
            if (sinceLive >= LiveEverySeconds * Rate) Transcribe();
            return;
        }
        if (silence < FirstCheckSeconds * Rate) return;
        // Once per silence: the words decide how long to wait for more.
        if (transcribedAt < utterance.Count - silence + (int)(FirstCheckSeconds * Rate)) Transcribe();
        if (pending.Length == 0) { if (silence >= 0.6 * Rate) Reset(); }
        else if (silence >= PauseAfter(pending) * Rate) Commit(pending);
    }

    private void Transcribe()
    {
        sinceLive = 0;
        transcribedAt = utterance.Count;
        var text = recognizer.Transcribe([.. utterance]);
        if (text == pending) return;
        pending = text;
        if (text.Length > 0) Hearing?.Invoke(text);
    }

    private void Commit(string? text)
    {
        var sound = utterance.ToArray();
        text ??= recognizer.Transcribe(sound);
        Reset(false);
        if (text.Length > 0) Heard?.Invoke(text, sound);
        Hearing?.Invoke("");
    }

    private void Reset(bool announce = true)
    {
        bool had = pending.Length > 0;
        utterance.Clear();
        pending = "";
        talking = false;
        if (had && announce) Hearing?.Invoke("");
    }

    public void Dispose()
    {
        input.Writer.TryComplete();
        worker.Wait(2000);
        vad.Dispose();
    }
}
