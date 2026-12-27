using System.Text.Json;
using SherpaOnnx;

namespace Glide.Voice;

/// <summary>
/// Tells the user's voice from other people's, on this PC, by comparing voiceprints (CAM++ embeddings). Only the
/// voiceprint is stored, in the user's own profile folder, never sound.
/// </summary>
public sealed class VoiceID : IDisposable
{
    /// <summary>Cosine similarity needed to count as the same person. Carried over from the Mac version.</summary>
    public const float Threshold = 0.40f;
    private const int Rate = 16_000;

    private readonly string file;
    private readonly SpeakerEmbeddingExtractor extractor;
    private float[]? voiceprint;

    public VoiceID(VoiceModels models, string file)
    {
        this.file = file;
        extractor = new SpeakerEmbeddingExtractor(new SpeakerEmbeddingExtractorConfig { Model = models.Speaker, NumThreads = 1 });
        try { if (File.Exists(file)) voiceprint = JsonSerializer.Deserialize<float[]>(File.ReadAllText(file)); }
        catch (Exception e) when (e is IOException or JsonException) { }
        if (voiceprint?.Length != extractor.Dim) voiceprint = null;
    }

    public bool IsLearned => voiceprint is not null;

    public void Save(IReadOnlyList<float[]> samples)
    {
        var sum = new float[samples[0].Length];
        foreach (var s in samples) for (int i = 0; i < sum.Length; i++) sum[i] += s[i];
        voiceprint = Normalize(sum);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, JsonSerializer.Serialize(voiceprint));
    }

    public void Forget() { voiceprint = null; File.Delete(file); }

    /// <summary>The voiceprint of a clip, or null when it holds too little speech.</summary>
    public float[]? Embed(float[] sound, double minimumSeconds)
    {
        var speech = SpeechOnly(sound);
        if (speech.Count < minimumSeconds * Rate) return null;
        // Very short clips give unstable voiceprints: repeat them up to 3 seconds.
        var clip = new List<float>(speech);
        while (clip.Count < 3 * Rate) clip.AddRange(speech);
        lock (extractor)
        {
            using var stream = extractor.CreateStream();
            stream.AcceptWaveform(Rate, clip.TakeLast(12 * Rate).ToArray());
            stream.InputFinished();
            return extractor.IsReady(stream) ? Normalize(extractor.Compute(stream)) : null;
        }
    }

    /// <summary>Whether the learned user is speaking. Anything that can't be checked counts as someone else.</summary>
    public bool IsUser(float[]? sound) => voiceprint is not null && sound is not null && Embed(sound, 0.4) is { } candidate && Similarity(voiceprint, candidate) >= Threshold;

    public static float Similarity(float[] a, float[] b) => a.Zip(b, (x, y) => x * y).Sum();

    private static float[] Normalize(float[] v)
    {
        var norm = MathF.Max(MathF.Sqrt(v.Sum(x => x * x)), 1e-9f);
        return v.Select(x => x / norm).ToArray();
    }

    /// <summary>Drops the quiet parts, judged against the loudest part of the clip.</summary>
    private static List<float> SpeechOnly(float[] sound)
    {
        var frames = sound.Chunk(Rate / 33).Select(f => (Frame: f, Level: Math.Sqrt(f.Average(x => (double)x * x)))).ToList();
        var peak = frames.Count == 0 ? 0 : frames.Max(f => f.Level);
        return peak < 0.001 ? [] : frames.Where(f => f.Level > peak * 0.08).SelectMany(f => f.Frame).ToList();
    }

    public void Dispose() => extractor.Dispose();
}
