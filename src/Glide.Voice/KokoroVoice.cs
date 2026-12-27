using System.Text.RegularExpressions;
using SherpaOnnx;

namespace Glide.Voice;

/// <summary>Kokoro, a natural-sounding voice that runs on this PC: the British voice "George", as in the Mac version.</summary>
public sealed partial class KokoroVoice : IDisposable
{
    private const int George = 26; // bm_george in kokoro-multi-lang-v1_0
    private const float Speed = 1.05f;
    private readonly OfflineTts tts;

    public KokoroVoice(VoiceModels models)
    {
        var c = new OfflineTtsConfig();
        c.Model.Kokoro.Model = Path.Combine(models.VoiceFolder, "model.int8.onnx");
        c.Model.Kokoro.Voices = Path.Combine(models.VoiceFolder, "voices.bin");
        c.Model.Kokoro.Tokens = Path.Combine(models.VoiceFolder, "tokens.txt");
        c.Model.Kokoro.DataDir = Path.Combine(models.VoiceFolder, "espeak-ng-data");
        c.Model.Kokoro.Lexicon = Path.Combine(models.VoiceFolder, "lexicon-gb-en.txt");
        c.Model.NumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
        tts = new OfflineTts(c);
    }

    public (float[] Samples, int Rate) Speak(string text)
    {
        var audio = tts.Generate(text, Speed, George);
        try { return (Louder(audio.Samples), audio.SampleRate); }
        finally { audio.Dispose(); }
    }

    /// <summary>Kokoro speaks quietly. Brings speech to about -14 dB, rounding off the peaks so they don't distort.</summary>
    internal static float[] Louder(float[] samples)
    {
        var voiced = samples.Where(s => Math.Abs(s) > 0.01f).ToArray();
        if (voiced.Length == 0) return samples;
        double gain = Math.Clamp(0.2 / Math.Sqrt(voiced.Average(s => (double)s * s)), 1, 6);
        return samples.Select(s =>
        {
            double x = Math.Abs(s * gain);
            return (float)(Math.Sign(s) * (x <= 0.6 ? x : 0.6 + 0.37 * Math.Tanh((x - 0.6) / 0.37)));
        }).ToArray();
    }

    [GeneratedRegex(@"https?://[^\s*_`<>]*[^\s*_`<>.,!?;:)]")] private static partial Regex Link();
    [GeneratedRegex(@"[*_`#>|]+")] private static partial Regex Markdown();
    [GeneratedRegex(@"(?<=[.!?…])\s+|\n+")] private static partial Regex SentenceEnd();

    /// <summary>What reads well aloud: no markdown, and one piece per sentence so the first starts sooner.</summary>
    public static List<string> Sentences(string text) =>
        SentenceEnd().Split(Markdown().Replace(Link().Replace(text, "the link"), "")).Select(s => s.Trim()).Where(s => s.Any(char.IsLetterOrDigit)).ToList();

    public void Dispose() => tts.Dispose();
}
