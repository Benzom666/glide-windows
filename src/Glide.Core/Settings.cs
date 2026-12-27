using System.Text.Json;
using System.Text.Json.Serialization;

namespace Glide.Core;

/// <summary>
/// The user's settings, saved as JSON. The names match the Mac version's settings, so <c>settings/jarvis-settings.json</c>
/// can be imported directly. No keys or sign-ins are stored here: Claude Code keeps its own.
/// </summary>
public sealed class GlideSettings
{
    public string Model { get; set; } = "haiku";
    public string Effort { get; set; } = "low";
    public int MaxStepsPerTask { get; set; } = 40;
    /// <summary>auto, always or never.</summary>
    public string ScreenshotPolicy { get; set; } = "auto";
    public int ScreenshotWidth { get; set; } = 1280;
    /// <summary>instant, fast, balanced or deliberate.</summary>
    public string MouseSpeed { get; set; } = "fast";
    public string CustomInstructions { get; set; } = "";
    /// <summary>Path of claude.exe; empty finds it automatically.</summary>
    public string ClaudePath { get; set; } = "";
    public bool InstantCommands { get; set; } = true;
    public bool PauseOnUserInput { get; set; } = true;
    public bool KeepAnnotations { get; set; } = true;
    /// <summary>Answers every confirmation with yes, without asking.</summary>
    public bool AutoApprove { get; set; }
    public bool SpeakReplies { get; set; }
    public double VoiceCommitPause { get; set; } = 0.8;
    /// <summary>Always listening for "Jarvis".</summary>
    public bool JarvisMode { get; set; }
    /// <summary>In Jarvis mode, also act without the name when a local model finds the words are meant for the assistant.</summary>
    public bool OpenListening { get; set; }
    /// <summary>In Jarvis mode, ignore other voices once the user's voice has been learned.</summary>
    public bool OnlyMyVoice { get; set; } = true;
    /// <summary>Listen through the PC's own microphone even when a headset is connected ("useMacMicrophone" on the Mac).</summary>
    [JsonPropertyName("useMacMicrophone")] public bool UseBuiltInMicrophone { get; set; }
    /// <summary>The Ollama model that judges whether overheard words were meant for the assistant.</summary>
    public string AddresseeModel { get; set; } = "llama3.2:3b";
    public bool StartWithWindows { get; set; }

    [JsonIgnore] public TimeSpan PointerTravel => TimeSpan.FromSeconds(MouseSpeed switch { "instant" => 0, "balanced" => 0.18, "deliberate" => 0.45, _ => 0.07 });

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true,
    };

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary>Reads settings; unknown names are ignored and missing ones keep their defaults.</summary>
    public static GlideSettings FromJson(string json)
    {
        var s = JsonSerializer.Deserialize<GlideSettings>(json, Json) ?? new GlideSettings();
        s.MaxStepsPerTask = Math.Clamp(s.MaxStepsPerTask, 1, 500);
        s.ScreenshotWidth = Math.Clamp(s.ScreenshotWidth, 640, 2048);
        s.VoiceCommitPause = Math.Clamp(s.VoiceCommitPause, 0.25, 5);
        s.Model ??= "haiku"; s.Effort ??= "low"; s.CustomInstructions ??= ""; s.ClaudePath ??= ""; s.MouseSpeed ??= "fast";
        s.ScreenshotPolicy ??= "auto"; s.AddresseeModel ??= "";
        return s;
    }

    public static GlideSettings Load(string path)
    {
        try { return File.Exists(path) ? FromJson(File.ReadAllText(path)) : new GlideSettings(); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return new GlideSettings(); }
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path + ".new", ToJson());
        File.Move(path + ".new", path, true);
    }
}
