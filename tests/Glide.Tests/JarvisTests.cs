namespace Glide.Tests;

public class JarvisTests : IListener, ISpeaker
{
    [Theory]
    [InlineData("Jarvis, open Notepad.", "open Notepad")] [InlineData("Hey Jarvis open Notepad", "open Notepad")] [InlineData("Travis, play music", "play music")]
    [InlineData("Open Notepad, Jarvis.", "Open Notepad")] [InlineData("Hey Jarvis.", "")] [InlineData("Jarvis", "")]
    [InlineData("we were talking Jarvis open Chrome", "open Chrome")] [InlineData("I told Jarvis about it", null)] [InlineData("open the canvas", null)]
    public void FindsTheName(string text, string? expected) => Assert.Equal(expected, WakeWord.Match(text));

    [Theory]
    [InlineData("Jarvis", 1.3)] [InlineData("Jarvis stop", 0.5)] [InlineData("Jarvis open Notepad", 1.2)] [InlineData("Jarvis search for", 3.0)]
    [InlineData("Jarvis open Chrome and find me some cheap running shoes", 2.2)]
    public void PausesMatchTheMacVersion(string text, double expected) => Assert.Equal(expected, WakeWord.Pause(text, 0.8));

    // The fakes the tests drive
    public bool IsListening => true;
    public string Pending { get; set; } = "";
    public void CommitNow() => log.Add("commit");
    public void StartOver() { }
    public bool IsSpeaking { get; set; }
    public void Stop() { IsSpeaking = false; }

    private readonly List<string> log = [];
    private readonly GlideSettings settings = new() { JarvisMode = true };
    private DateTime now = new(2026, 1, 1);

    private JarvisMode Make(Func<string, bool>? judge = null, bool isUser = true) => new(() => settings, this, this)
    {
        Submit = t => log.Add($"submit {t}"), StopTask = () => log.Add("stop"), Say = t => log.Add("say"), Note = t => log.Add($"note {t}"), Now = () => now,
        Judge = judge is null ? null : (t, _) => Task.FromResult(judge(t)), Embed = (_, _) => Task.FromResult<float[]?>([1f]),
        IsUser = _ => Task.FromResult(isUser), VoiceIsLearned = () => true, SaveVoice = s => log.Add($"saved {s.Count}"),
    };

    private async Task Speak(JarvisMode j, string text)
    {
        j.Hearing(text);
        j.Heard(text, [0f]);
        await j.Settled;
    }

    [Fact]
    public async Task OnlyNamedRequestsPass()
    {
        var j = Make();
        await Speak(j, "what are you up to tonight");
        await Speak(j, "Jarvis, open Notepad");
        Assert.Equal(["submit open Notepad"], log);
    }

    [Fact]
    public async Task NameAloneWaitsForTheRequest()
    {
        var j = Make();
        await Speak(j, "Hey Jarvis");
        now = now.AddSeconds(4);
        await Speak(j, "open Notepad");
        now = now.AddSeconds(30);
        await Speak(j, "nice weather today");
        Assert.Equal(["submit open Notepad"], log);
    }

    [Fact]
    public async Task WordsRightAfterARequestAreAddedToIt()
    {
        var j = Make();
        await Speak(j, "Jarvis, write a letter to Sam");
        now = now.AddSeconds(2);
        await Speak(j, "and make it really short");
        Assert.Equal(["submit write a letter to Sam", "stop", "submit write a letter to Sam and make it really short"], log);
    }

    [Fact]
    public async Task OpenListeningJudgesAndProtects()
    {
        settings.OpenListening = true;
        var j = Make(t => !t.Contains("hungry"));
        await Speak(j, "scroll down a little");
        now = now.AddSeconds(10);
        await Speak(j, "bro are you hungry");
        await Speak(j, "delete all my files");
        await Speak(j, "Jarvis, delete the last line");
        Assert.Equal(["submit scroll down a little", "note Say “Jarvis” first to delete or pay for something", "submit delete the last line"], log);
    }

    [Fact]
    public async Task WithoutALocalModelTheNameIsNeeded()
    {
        settings.OpenListening = true;
        await Speak(Make(), "scroll down a little");
        Assert.Empty(log);
    }

    [Fact]
    public async Task IgnoresItsOwnVoiceOnLoudspeakers()
    {
        settings.OpenListening = true;
        var j = Make(_ => true);
        j.Replied("I have opened the document for you.");
        now = now.AddSeconds(5);
        await Speak(j, "I have opened the document for you");
        Assert.Empty(log);
    }

    [Fact]
    public async Task OtherVoicesMayOnlyStop()
    {
        var j = Make(isUser: false);
        await Speak(j, "Jarvis, open Notepad");
        await Speak(j, "Jarvis, stop");
        Assert.Equal(["note Ignored: that didn't sound like you", "stop"], log);
    }

    [Fact]
    public async Task LearnsAVoiceFromFourSamples()
    {
        settings.OnlyMyVoice = false;
        var j = Make();
        await Speak(j, "Jarvis, learn my voice");
        for (int i = 0; i < 4; i++) await Speak(j, "this is one of my four sentences");
        Assert.Contains("saved 4", log);
        Assert.DoesNotContain(log, l => l.StartsWith("submit"));
    }

    [Fact]
    public async Task ShortcutStandsInForTheName()
    {
        var j = Make();
        j.Call();
        await Speak(j, "open Notepad");
        Assert.Equal(["submit open Notepad"], log);
        j.Call();
        Pending = "write this down";
        j.Call();
        Assert.Equal("commit", log[^1]);
    }
}
