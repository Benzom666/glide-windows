using System.Text.RegularExpressions;

namespace Glide.Core;

/// <summary>Finds "Jarvis" in what was said, and works out how long a silence ends a request. Pure text logic.</summary>
public static partial class WakeWord
{
    private static readonly HashSet<string> Names = ["jarvis", "jervis", "jarvus", "jarvas", "jarves", "travis", "darius", "jarius", "darvis", "jairus"];
    private static readonly HashSet<string> NotNames = ["jars", "java", "jarvi", "canvas", "carves", "curves", "carvings", "carving"];
    private static readonly HashSet<string> Soundalikes = ["davis", "jarvi", "jar", "service", "harvest", "charvis"];
    private static readonly HashSet<string> Greetings = ["hey", "hi", "hello", "ok", "okay", "yo", "please", "and", "so", "um", "uh"];

    /// <summary>The name, or what a recognizer makes of it ("Javis", "Charvis", "Travis").</summary>
    internal static bool IsName(string word)
    {
        if (Names.Contains(word)) return true;
        if (word.Length is < 5 or > 8 || !"jgc".Contains(word[0]) || NotNames.Contains(word)) return false;
        return Distance(word, "jarvis") <= (word[0] == 'j' ? 2 : 1) || (word.StartsWith("ch") && Distance(word[1..], "harvis") <= 1);
    }

    private static int Distance(string a, string b)
    {
        var row = Enumerable.Range(0, b.Length + 1).ToArray();
        for (int i = 1; i <= a.Length; i++)
        {
            int previous = row[0];
            row[0] = i;
            for (int j = 1; j <= b.Length; j++)
                (row[j], previous) = (Math.Min(Math.Min(row[j] + 1, row[j - 1] + 1), previous + (a[i - 1] == b[j - 1] ? 0 : 1)), row[j]);
        }
        return row[b.Length];
    }

    [GeneratedRegex(@"[\p{L}\p{N}]+(?:['’][\p{L}]+)*")] private static partial Regex WordPattern();

    private readonly record struct Word(string Text, int Start, int End);

    private static List<Word> Split(string text) => WordPattern().Matches(text).Select(m =>
    {
        var w = m.Value.ToLowerInvariant();
        if (w.EndsWith("'s") || w.EndsWith("’s")) w = w[..^2];
        return new Word(w, m.Index, m.Index + m.Length);
    }).ToList();

    public static int Count(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;

    private static readonly HashSet<string> RequestStarts =
    [
        "open", "close", "play", "pause", "search", "find", "go", "click", "type", "write", "show", "scroll", "stop", "cancel", "quit", "launch",
        "what", "turn", "create", "take", "copy", "paste", "press", "select",
    ];

    public static bool HasName(string text) => Split(text).Any(w => IsName(w.Text));
    public static bool MightContain(string text) => Split(text).Any(w => IsName(w.Text) || Soundalikes.Contains(w.Text));

    /// <summary>
    /// The request that goes with the name: "" when the name was said alone (the request comes next), null when nobody was
    /// addressed. The name counts at the start, after a greeting or punctuation, or as the last word: "I told Jarvis about
    /// it" does not. The last such mention wins.
    /// </summary>
    public static string? Match(string text)
    {
        var all = Split(text);
        for (int i = all.Count - 1; i >= 0; i--)
        {
            if (!IsName(all[i].Text)) continue;
            var after = Clean(text[all[i].End..]);
            if (after.StartsWith("'s ") || after.StartsWith("’s ")) after = after[3..];
            bool addressed = i == 0 || Greetings.Contains(all[i - 1].Text) || text[all[i - 1].End..all[i].Start].Any(c => ".,!?;:\n…".Contains(c));
            if (!addressed && i + 1 < all.Count && RequestStarts.Contains(all[i + 1].Text)) return after;
            if (addressed && after.Length > 0) return after;
            if (after.Length > 0) continue;
            // Name last: the request is the sentence before it, if there is one.
            var before = text[..all[i].Start].Trim(' ', ',', ';', ':', '.', '!', '?', '\n');
            var sentence = before.Split('.', '!', '?', '\n').Last();
            return Split(sentence).Any(w => !Greetings.Contains(w.Text)) ? Clean(sentence) : "";
        }
        return null;
    }

    private static string Clean(string s) => s.Trim(' ', ',', ';', ':', '.', '!', '?', '-', '–', '—', '\n', '…');

    /// <summary>Words a request doesn't end with: the speaker is still thinking.</summary>
    private static readonly HashSet<string> Unfinished =
    [
        "open", "close", "search", "find", "go", "click", "type", "write", "send", "play", "show", "tell", "make", "create", "put", "add", "move",
        "turn", "set", "look", "check", "the", "a", "an", "my", "your", "to", "for", "of", "in", "on", "at", "with", "from", "about", "and", "or",
        "then", "but", "so", "because", "can", "you", "could", "would", "please", "i", "want", "need", "is", "are", "what", "how", "um", "uh",
        "called", "if", "when", "while", "which", "also", "like", "after", "before", "by", "its", "their", "some", "as", "into", "maybe", "should",
        "will", "was", "were", "using", "sure", "next", "first", "hmm",
    ];

    /// <summary>
    /// How long a silence, in seconds, ends what was said: longer while it sounds unfinished, so a pause for thought doesn't
    /// send half a request.
    /// </summary>
    public static double Pause(string text, double normal)
    {
        var match = Match(text);
        if (match == "") return Math.Max(normal, 1.3); // "Jarvis…": the request usually follows.
        var request = match ?? text;
        if (IsStop(request)) return Math.Min(normal, 0.5);
        var words = Split(request);
        if (words.Count > 0 && Unfinished.Contains(words[^1].Text)) return Math.Max(normal, 3.0);
        return Math.Max(normal, words.Count <= 5 ? 1.2 : 2.2);
    }

    public static bool IsStop(string command) => Clean(command).ToLowerInvariant()
        is "stop" or "stop it" or "stop that" or "cancel" or "cancel that" or "never mind" or "nevermind" or "quiet" or "be quiet" or "enough";

    public static bool IsLearnVoice(string command)
    {
        var t = command.ToLowerInvariant();
        return new[] { "learn my voice", "remember my voice", "relearn my voice", "train my voice" }.Any(t.Contains);
    }

    /// <summary>Things that can't be undone need the name, so a friend's remark or the TV can't trigger them.</summary>
    public static bool NeedsName(string text) => Text.Words(text)
        .Any(w => w is "delete" or "erase" or "buy" or "purchase" or "pay" or "transfer" or "checkout" or "uninstall" or "wipe" or "format");
}
