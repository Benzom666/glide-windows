using System.Diagnostics;
using System.Security.Cryptography;

namespace Glide.Voice;

/// <summary>
/// The speech models, downloaded once from the sherpa-onnx project's releases and checked against known hashes.
/// Everything runs on this PC afterwards.
/// </summary>
public sealed class VoiceModels(string folder)
{
    private sealed record Model(string Name, string Url, string Sha256, long Bytes);

    private const string Base = "https://github.com/k2-fsa/sherpa-onnx/releases/download/";
    private const string Speech = "sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8", Voice = "kokoro-int8-multi-lang-v1_0";

    private static readonly Model[] All =
    [
        new("silero_vad.onnx", Base + "asr-models/silero_vad.onnx", "9e2449e1087496d8d4caba907f23e0bd3f78d91fa552479bb9c23ac09cbb1fd6", 643_854),
        new("3dspeaker_speech_campplus_sv_en_voxceleb_16k.onnx", Base + "speaker-recongition-models/3dspeaker_speech_campplus_sv_en_voxceleb_16k.onnx",
            "98daf9bcf1c8abf3db374fec4c27a5eda7c58705bb3f180d057b085a72a88bb5", 29_596_979),
        new(Voice, Base + $"tts-models/{Voice}.tar.bz2", "986f8279096a8feeba7debbb229c9d878cb52caed46ad53279b2a0557bf121d7", 132_371_493),
        new(Speech, Base + $"asr-models/{Speech}.tar.bz2", "32138e576b4f074155bb3c51f3a7c242c741948b5fce2c6e670cfbf43ccd4775", 482_423_982),
    ];

    public string Vad => Path.Combine(folder, "silero_vad.onnx");
    public string Speaker => Path.Combine(folder, "3dspeaker_speech_campplus_sv_en_voxceleb_16k.onnx");
    public string SpeechFolder => Path.Combine(folder, Speech);
    public string VoiceFolder => Path.Combine(folder, Voice);

    public bool Ready => All.All(IsReady);
    private bool IsReady(Model m) => m.Url.EndsWith(".bz2") ? Directory.Exists(Path.Combine(folder, m.Name)) : File.Exists(Path.Combine(folder, m.Name));

    /// <summary>Downloads what is missing (about 650 MB in all), reporting 0 to 1.</summary>
    public async Task Download(IProgress<double> progress, CancellationToken ct)
    {
        Directory.CreateDirectory(folder);
        var missing = All.Where(m => !IsReady(m)).ToList();
        double total = missing.Sum(m => m.Bytes), before = 0;
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        foreach (var m in missing)
        {
            var part = Path.Combine(folder, m.Name + ".part");
            using (var response = await http.GetAsync(m.Url, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                response.EnsureSuccessStatusCode();
                await using var from = await response.Content.ReadAsStreamAsync(ct);
                await using var to = File.Create(part);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[1 << 17];
                long done = 0;
                for (int n; (n = await from.ReadAsync(buffer, ct)) > 0;)
                {
                    hash.AppendData(buffer, 0, n);
                    await to.WriteAsync(buffer.AsMemory(0, n), ct);
                    progress.Report((before + (done += n)) / total);
                }
                if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(m.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"The download of {m.Name} was damaged or changed. Try again.");
            }
            if (m.Url.EndsWith(".bz2")) await Unpack(part, m.Name, ct);
            else File.Move(part, Path.Combine(folder, m.Name), true);
            before += m.Bytes;
        }
    }

    /// <summary>Unpacks into a temporary folder first, so an interrupted run never looks finished.</summary>
    private async Task Unpack(string archive, string name, CancellationToken ct)
    {
        var temp = Path.Combine(folder, name + ".unpacking");
        if (Directory.Exists(temp)) Directory.Delete(temp, true);
        Directory.CreateDirectory(temp);
        // Windows 10 and later include tar; the full path avoids another tar earlier on PATH.
        var tar = OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "tar.exe") : "tar";
        using var process = Process.Start(new ProcessStartInfo(tar, ["-xf", archive, "-C", temp]) { CreateNoWindow = true, UseShellExecute = false })!;
        await process.WaitForExitAsync(ct);
        if (process.ExitCode != 0) throw new InvalidDataException($"Couldn't unpack {name}.");
        Directory.Move(Path.Combine(temp, name), Path.Combine(folder, name));
        Directory.Delete(temp, true);
        File.Delete(archive);
    }
}
