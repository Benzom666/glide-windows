using System.Collections.Concurrent;
using System.Speech.Synthesis;
using Glide.Core;
using Glide.Voice;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

#pragma warning disable CS0618 // NAudio prefers its new recorder and player; the classic ones do all that is needed here.
namespace Glide.App;

internal static class AudioDevices
{
    // PKEY_AudioEndpoint_FormFactor: 1 speakers, 3 headphones, 4 microphone, 5 headset
    private static readonly PropertyKey FormFactor = new(new Guid("1da5d803-d492-4edd-8c23-e0c0ffee7f0e"), 0);

    private static int Kind(MMDevice d)
    {
        try { return d.Properties.Contains(FormFactor) ? Convert.ToInt32(d.Properties[FormFactor].Value) : 0; }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or InvalidCastException) { return 0; }
    }

    /// <summary>Whether replies play through headphones, as far as Windows knows (USB headsets report it, some jacks don't).</summary>
    public static bool Headphones()
    {
        try
        {
            using var all = new MMDeviceEnumerator();
            return all.TryGetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia, out var d) && Kind(d) is 3 or 5;
        }
        catch (System.Runtime.InteropServices.COMException) { return false; }
    }

    public static MMDevice? Microphone(bool builtIn)
    {
        using var all = new MMDeviceEnumerator();
        if (builtIn && all.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active).FirstOrDefault(d => Kind(d) == 4 && !d.FriendlyName.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase)) is { } own) return own;
        return all.TryGetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications, out var usual) ? usual : null;
    }
}

/// <summary>The microphone as 16 kHz mono. Starts again by itself when a device is unplugged.</summary>
internal sealed class Microphone(Func<bool> builtIn, Action<float[]> sound, Action<string> problem) : IDisposable
{
    private WasapiCapture? capture;
    private volatile bool wanted;

    public void Start() { wanted = true; Open(); }

    private void Open()
    {
        try
        {
            var device = AudioDevices.Microphone(builtIn()) ?? throw new InvalidOperationException("no microphone found");
            var c = capture = new WasapiCapture(device);
            var buffer = new BufferedWaveProvider(c.WaveFormat) { ReadFully = false, DiscardOnBufferOverflow = true };
            ISampleProvider samples = buffer.ToSampleProvider();
            if (samples.WaveFormat.Channels > 1) samples = new Mono(samples);
            samples = new WdlResamplingSampleProvider(samples, 16_000);
            var block = new float[1600];
            c.DataAvailable += (_, e) =>
            {
                buffer.AddSamples(e.Buffer, 0, e.BytesRecorded);
                for (int n; (n = samples.Read(block)) > 0;) sound(block[..n]);
            };
            c.RecordingStopped += async (_, e) =>
            {
                c.Dispose();
                if (!wanted || capture != c) return;
                await Task.Delay(1500);
                if (wanted && capture == c) Open();
            };
            c.StartRecording();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            problem($"The microphone couldn't be used ({e.Message}). Check Settings > Privacy & security > Microphone.");
        }
    }

    public void Dispose() { wanted = false; capture?.StopRecording(); }

    /// <summary>The average of all channels.</summary>
    private sealed class Mono(ISampleProvider source) : ISampleProvider
    {
        private readonly int channels = source.WaveFormat.Channels;
        private float[] all = [];
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 1);
        public int Read(Span<float> buffer)
        {
            int count = buffer.Length;
            if (all.Length < count * channels) all = new float[count * channels];
            int frames = source.Read(all.AsSpan(0, count * channels)) / channels;
            for (int i = 0; i < frames; i++) { float sum = 0; for (int c = 0; c < channels; c++) sum += all[i * channels + c]; buffer[i] = sum / channels; }
            return frames;
        }
    }
}

/// <summary>Speaks replies sentence by sentence with Kokoro, or with Windows' own voice until that is installed.</summary>
internal sealed class Speaker : ISpeaker, IDisposable
{
    private readonly BlockingCollection<(string Text, int Turn)> queue = [];
    private readonly object gate = new();
    private volatile KokoroVoice? natural;
    private WasapiOut? output;
    private SpeechSynthesizer? system;
    private volatile int turn, waiting;

    public Speaker() => new Thread(Work) { IsBackground = true, Name = "Speech" }.Start();

    public KokoroVoice? Natural { set => natural = value; }
    public bool IsSpeaking => waiting > 0;

    public void Say(string text)
    {
        Stop();
        foreach (var s in KokoroVoice.Sentences(text)) { Interlocked.Increment(ref waiting); queue.Add((s, turn)); }
    }

    public void Stop()
    {
        lock (gate) { turn++; output?.Stop(); system?.SpeakAsyncCancelAll(); }
    }

    private void Work()
    {
        foreach (var (text, mine) in queue.GetConsumingEnumerable())
        {
            try { if (mine == turn) Speak(text, mine); }
            catch (Exception e) when (e is not OutOfMemoryException) { } // No sound device: the text is on screen anyway.
            finally { Interlocked.Decrement(ref waiting); }
        }
    }

    private void Speak(string text, int mine)
    {
        if (natural is not { } voice)
        {
            using var s = new SpeechSynthesizer();
            lock (gate) { if (mine != turn) return; system = s; }
            try { s.Speak(text); } catch (OperationCanceledException) { } finally { lock (gate) system = null; }
            return;
        }
        var (samples, rate) = voice.Speak(text);
        var bytes = new byte[samples.Length * 4];
        Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
        using var stream = new RawSourceWaveStream(bytes, 0, bytes.Length, WaveFormat.CreateIeeeFloatWaveFormat(rate, 1));
        using var player = new WasapiOut(AudioClientShareMode.Shared, 100);
        using var done = new ManualResetEventSlim();
        player.PlaybackStopped += (_, _) => done.Set();
        player.Init(stream);
        lock (gate) { if (mine != turn) return; output = player; player.Play(); }
        done.Wait(TimeSpan.FromSeconds(samples.Length / (double)rate + 3));
        lock (gate) output = null;
    }

    public void Dispose() { Stop(); queue.CompleteAdding(); }
}
