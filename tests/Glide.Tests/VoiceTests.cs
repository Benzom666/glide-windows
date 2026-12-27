using System.Diagnostics;
using Xunit.Abstractions;
using Glide.Voice;

namespace Glide.Tests;

/// <summary>
/// Runs the real models on speech made by the assistant's own voice, so no recording of a person is needed. Skipped unless
/// GLIDE_MODELS names a folder; an empty folder is filled by the app's own downloader.
/// </summary>
public class VoiceTests(ITestOutputHelper output)
{
    private static readonly string? Folder = Environment.GetEnvironmentVariable("GLIDE_MODELS");

    private static float[] To16k((float[] Samples, int Rate) sound)
    {
        var result = new float[(long)sound.Samples.Length * 16_000 / sound.Rate];
        for (int i = 0; i < result.Length; i++)
        {
            double at = (double)i * sound.Rate / 16_000;
            int j = (int)at;
            result[i] = (float)(sound.Samples[j] + (sound.Samples[Math.Min(j + 1, sound.Samples.Length - 1)] - sound.Samples[j]) * (at - j));
        }
        return result;
    }

    [Fact]
    public async Task ListensAndSpeaks()
    {
        if (string.IsNullOrEmpty(Folder)) { output.WriteLine("SKIPPED: GLIDE_MODELS is not set"); return; }
        var models = new VoiceModels(Folder);
        if (!models.Ready) await models.Download(new Progress<double>(), default);
        Assert.True(models.Ready);

        using var voice = new KokoroVoice(models);
        using var ears = new SpeechToText(models);
        var watch = Stopwatch.StartNew();
        var first = voice.Speak("Jarvis, write a letter to my friend,");
        output.WriteLine($"spoke {(double)first.Samples.Length / first.Rate:F1} s in {watch.ElapsedMilliseconds} ms");
        var second = voice.Speak("and tell him about the new garden.");
        var other = voice.Speak("Jarvis, open Notepad.");

        // A request with a pause for thought in the middle, a long silence, then a short one.
        float[] sound = [.. new float[16_000], .. To16k(first), .. new float[16_000 * 3 / 2], .. To16k(second), .. new float[16_000 * 4], .. To16k(other), .. new float[16_000 * 3]];
        var heard = new List<(string Text, float[] Sound)>();
        var live = new List<string>();
        using (var listener = new Listener(models, ears) { PauseAfter = t => WakeWord.Pause(t, 0.8) })
        {
            listener.Hearing += live.Add;
            listener.Heard += (t, s) => heard.Add((t, s));
            foreach (var chunk in sound.Chunk(1600)) listener.Accept(chunk);
            await listener.Finish();
        }
        foreach (var (text, _) in heard) output.WriteLine($"heard: {text}");
        Assert.Equal(2, heard.Count);
        Assert.Contains("letter", heard[0].Text);
        Assert.Contains("garden", heard[0].Text);
        Assert.StartsWith("write a letter", WakeWord.Match(heard[0].Text));
        Assert.Equal("open Notepad", WakeWord.Match(heard[1].Text), ignoreCase: true);
        Assert.Contains(live, t => t.Length > 0);

        watch.Restart();
        ears.Transcribe(heard[0].Sound);
        output.WriteLine($"transcribed {heard[0].Sound.Length / 16_000.0:F1} s in {watch.ElapsedMilliseconds} ms");

        var file = Path.Combine(Path.GetTempPath(), $"glide-voice-{Guid.NewGuid()}.json");
        using var id = new VoiceID(models, file);
        Assert.False(id.IsUser(heard[0].Sound));
        id.Save([id.Embed(heard[0].Sound, 1.2)!]);
        Assert.True(id.IsUser(heard[1].Sound));
        id.Forget();
        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task JudgesWhoIsMeant()
    {
        if (Environment.GetEnvironmentVariable("GLIDE_OLLAMA") is not { Length: > 0 } server) { output.WriteLine("SKIPPED: GLIDE_OLLAMA is not set"); return; }
        using var check = new AddresseeCheck(new GlideSettings().AddresseeModel, server);
        Assert.True(await check.IsAvailable());
        var talk = new RecentExchange("open YouTube and find lofi music", "I opened YouTube and searched for lofi music.");
        (string Text, RecentExchange? Recent, bool Expected)[] cases =
        [
            ("I want you to open Chrome and look up some cheap flights", null, true), ("can you make the volume a bit lower", null, true),
            ("what's the capital of Peru", null, true), ("dude I'm so tired today", null, false), ("did you call your mom yet", null, false),
            ("she said she's coming over at eight", null, false), ("no the second one", talk, true), ("why did you open that", talk, true),
            ("scroll down a little", talk, true), ("hey do you want some pizza", talk, false), ("yeah he told me about that party", talk, false),
        ];
        int right = 0;
        foreach (var (text, recent, expected) in cases)
        {
            var watch = Stopwatch.StartNew();
            bool got = await check.IsForAssistant(text, recent);
            output.WriteLine($"{(got == expected ? "ok   " : "WRONG")} {got,-5} {watch.ElapsedMilliseconds,5} ms  {text}");
            if (got == expected) right++;
        }
        Assert.True(right >= cases.Length - 2, $"{right} of {cases.Length}");
    }

    [Fact]
    public void SplitsRepliesIntoSentences() =>
        Assert.Equal(["I opened the link.", "Is that right?", "Done"], KokoroVoice.Sentences("I opened **https://example.com/a?b**. Is that right?\n\n- \n`Done`"));

    [Fact]
    public async Task WithoutOllamaNothingIsForTheAssistant()
    {
        using var check = new AddresseeCheck("x", "http://127.0.0.1:9");
        Assert.False(await check.IsAvailable());
        Assert.False(await check.IsForAssistant("open Notepad", null));
    }
}
