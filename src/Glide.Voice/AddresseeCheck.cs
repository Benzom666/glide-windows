using System.Net.Http.Json;
using System.Text.Json;
using Glide.Core;

namespace Glide.Voice;

/// <summary>
/// Decides whether something overheard was meant for the assistant or for someone else in the room. Uses a small model in
/// Ollama on this PC, so nothing said nearby leaves it to be judged. Anything unclear, or a failure, counts as not meant
/// for the assistant. The Mac version uses Apple's built-in model with the same instructions.
/// </summary>
public sealed class AddresseeCheck(string model, string server = "http://127.0.0.1:11434") : IDisposable
{
    private readonly HttpClient http = new(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(server), Timeout = TimeSpan.FromSeconds(20) };

    /// <summary>Nothing was said to the assistant lately.</summary>
    private const string Cold = """
A voice assistant controls the user's PC. Its microphone hears everything in the room: requests to the assistant, the user chatting with friends or on the phone, and TV. Decide who one overheard sentence is meant for. People talk casually, ramble and make speech-recognition errors.
Answer "assistant" when the sentence asks for something done on a computer or online, or asks a question an AI could answer: apps, websites, tabs, files, clicking, typing, searching, video, music, volume, messages, notes, facts, help with work, what is on the screen. Casual phrasing counts: "I want you to", "can you", "let's", "I need", "why is it not".
Answer "other" for talk between people: someone's life, plans, feelings or day, gossip and stories, reactions, TV dialogue, physical errands, and meaningless fragments.
Examples:
"open YouTube and search for lofi music" -> assistant
"can you text Anna that I'm on my way" -> assistant
"okay so I want you to go on Chrome and find me some cheap shoes" -> assistant
"scroll up a little" -> assistant
"turn the sound down" -> assistant
"are you coming tonight" -> other
"what are you up to this weekend" -> other
"pass me the charger" -> other
"yeah I told him that already" -> other
""";

    /// <summary>The user is in the middle of working with the assistant.</summary>
    private const string Conversation = """
A user is in the middle of a spoken conversation with a voice assistant that controls their PC. You get the last exchange and the next sentence heard. Most sentences now are for the assistant, but the user may turn to a friend, take a call, or a TV may be on.
Answer "assistant" for anything that could be said to the assistant: a request, question, answer, correction, complaint, feedback or thanks about what it is doing, or a change of mind.
Answer "other" only when it is clearly for another person or from a TV: someone's life, plans, food, feelings or day, gossip and stories about people, greeting a friend, physical errands.
Examples:
"no not that one the other tab" -> assistant
"why did you do that" -> assistant
"yes go ahead" -> assistant
"that's wrong try again" -> assistant
"it's still not working" -> assistant
"bro are you hungry" -> other
"she told me she's not coming" -> other
"can you pass me the water" -> other
""";

    /// <summary>Whether Ollama is running here and has the model.</summary>
    public async Task<bool> IsAvailable()
    {
        try
        {
            using var tags = JsonDocument.Parse(await http.GetStringAsync("/api/tags"));
            return tags.RootElement.GetProperty("models").EnumerateArray().Select(m => m.GetProperty("name").GetString()).Any(n => n == model || n == model + ":latest");
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException) { return false; }
    }

    public async Task<bool> IsForAssistant(string text, RecentExchange? recent)
    {
        var prompt = $"\"{Tail(text, 600)}\" ->";
        if (recent is not null)
            prompt = $"User asked the assistant: \"{Tail(recent.Request, 200)}\"\nAssistant said: \"{(recent.Reply.Length == 0 ? "(working on it)" : recent.Reply[..Math.Min(200, recent.Reply.Length)])}\"\nNext sentence: {prompt}";
        try
        {
            using var response = await http.PostAsJsonAsync("/api/chat", new
            {
                model, stream = false, keep_alive = "30m", options = new { temperature = 0, num_predict = 4 },
                messages = new[] { new { role = "system", content = recent is null ? Cold : Conversation }, new { role = "user", content = prompt } },
            });
            response.EnsureSuccessStatusCode();
            using var answer = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return answer.RootElement.GetProperty("message").GetProperty("content").GetString()!.Contains("assistant", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException) { return false; }
    }

    private static string Tail(string s, int max) => s.Length <= max ? s : s[^max..];

    public void Dispose() => http.Dispose();
}
