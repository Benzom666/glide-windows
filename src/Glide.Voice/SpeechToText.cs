using SherpaOnnx;

namespace Glide.Voice;

/// <summary>Parakeet speech recognition on this PC. English.</summary>
public sealed class SpeechToText : IDisposable
{
    private readonly OfflineRecognizer recognizer;

    public SpeechToText(VoiceModels models)
    {
        var c = new OfflineRecognizerConfig();
        c.ModelConfig.Transducer.Encoder = Path.Combine(models.SpeechFolder, "encoder.int8.onnx");
        c.ModelConfig.Transducer.Decoder = Path.Combine(models.SpeechFolder, "decoder.int8.onnx");
        c.ModelConfig.Transducer.Joiner = Path.Combine(models.SpeechFolder, "joiner.int8.onnx");
        c.ModelConfig.Tokens = Path.Combine(models.SpeechFolder, "tokens.txt");
        c.ModelConfig.ModelType = "nemo_transducer";
        c.ModelConfig.NumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
        recognizer = new OfflineRecognizer(c);
    }

    public string Transcribe(float[] samples16k)
    {
        using var stream = recognizer.CreateStream();
        stream.AcceptWaveform(16_000, samples16k);
        recognizer.Decode(stream);
        return stream.Result.Text.Trim();
    }

    public void Dispose() => recognizer.Dispose();
}
