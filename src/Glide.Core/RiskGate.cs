using System.Text.RegularExpressions;
using static Glide.Core.GlideAction;

namespace Glide.Core;

/// <summary>A question for the user, and the words a model-written confirm must contain to stand in for it.</summary>
/// <param name="Waiver">Every one of these words must appear in the confirm. Empty: no confirm can stand in for it.</param>
public sealed record RiskQuestion(string Text, IReadOnlySet<string> Waiver)
{
    public RiskQuestion(string text, params string[] waiver) : this(text, new HashSet<string>(waiver)) { }

    /// <summary>
    /// Whether an approved confirm names the same step. A wrong "no" costs one extra prompt; a wrong "yes" skips a
    /// safety question, so this matches the target's own words rather than synonyms.
    /// </summary>
    public bool CoveredBy(string? confirm) =>
        confirm is not null && (confirm == Text || (Waiver.Count > 0 && Waiver.All(Glide.Core.Text.Words(confirm).ToHashSet().Contains)));
}

/// <summary>
/// A safety net that doesn't depend on the model: the prompt asks for <c>confirm</c> before anything outward-facing or
/// destructive, and when that line is missing, Glide asks the user itself. Labels are matched in English only.
/// </summary>
public static class RiskGate
{
    /// <summary>Roles that commit something when clicked. A chat field's placeholder ("Send a message") is not a button.</summary>
    private static readonly HashSet<string> Committing = ["button", "menuitem", "menubutton", "link"];

    /// <param name="openedApp">The target of an <c>open</c> earlier in the batch: later keys probably go there.</param>
    public static RiskQuestion? Question(GlideAction action, Screen? screen, string? openedApp)
    {
        var app = openedApp ?? screen?.App ?? "the app";
        switch (action)
        {
            case Click { Button: MouseButton.Left } click when screen is not null && ElementAt(click.At, screen, true) is { } e:
                if (RiskyLabel(e) is { } label) return new RiskQuestion($"Click “{label}” in {screen.App}?", WaiverWords(label));
                return ConfirmsWarning(e, screen) is { } warning
                    ? new RiskQuestion($"Click “{Text.Clean(e.Label, 40)}” in {screen.App}? The {(e.Dialog is null ? "screen" : "dialog")} says “{warning}”.") : null;

            case Drag drag when screen is not null && ElementAt(drag.To, screen, false) is { } bin && IsTrash(bin.Label):
                return new RiskQuestion($"Drag to “{Text.Clean(bin.Label, 40)}” in {screen.App}? It deletes what you drop.");

            case TypeText or SetText:
            {
                var text = action is TypeText t ? t.Text : ((SetText)action).Text;
                if (DangerousCommand(text) is { } command)
                    return new RiskQuestion($"Type “{Text.Short(command, 40)}” in {app}? It can change or delete files.");
                return (text.Contains('\n') || text.Contains('\r')) && IsMessaging(screen, openedApp)
                    ? new RiskQuestion($"Type “{Text.Short(text, 40)}” in {app}? Enter sends the message.", "send") : null;
            }

            case Keys keys:
            {
                if (screen is not null && openedApp is null && keys.Combos.Any(PressesButton) && screen.Focused is { } focused)
                {
                    if (RiskyLabel(focused) is { } risky) return new RiskQuestion($"Press “{risky}” in {screen.App}? It's the focused button.", WaiverWords(risky));
                    if (focused.Dialog is not null && ConfirmsWarning(focused, null) is { } says)
                        return new RiskQuestion($"Press “{Text.Clean(focused.Label, 40)}” in {screen.App}? The dialog says “{says}”.");
                }
                foreach (var k in keys.Combos)
                {
                    if (k.Key == "enter" && k.Mods.HasFlag(Mods.Ctrl)) return new RiskQuestion($"Press {k} in {app}? It usually sends or submits.", "send");
                    if (k.Key == "enter" && (k.Mods & (Mods.Shift | Mods.Alt)) == 0 && IsMessaging(screen, openedApp))
                        return new RiskQuestion($"Press Enter in {app}? It sends the message.", "send");
                    if (k is { Key: "s", Mods: Mods.Alt } && IsMail(screen, openedApp)) return new RiskQuestion("Send the message (Alt+S)?", "send");
                }
                return null;
            }
            default: return null;
        }
    }

    /// <summary>Shortcuts that always ask with an exact prompt; a model-written confirm never stands in for these.</summary>
    public static string? GuardedShortcut(KeyCombo k, string app, string process) => k switch
    {
        { Key: "f4", Mods: Mods.Alt } => $"Close {app} (Alt+F4)?",
        { Key: "l", Mods: Mods.Win } => "Lock the screen (Win+L)?",
        { Key: "delete", Mods: Mods.Shift } when process == "explorer" => "Delete the selected items permanently (Shift+Delete)?",
        { Key: "delete", Mods: Mods.None } when process == "explorer" => "Move the selected items to the Recycle Bin (Delete)?",
        { Key: "d", Mods: Mods.Ctrl } when process == "explorer" => "Move the selected items to the Recycle Bin (Ctrl+D)?",
        _ => null,
    };

    /// <summary>Enter or Space without modifiers: keys that press a button.</summary>
    public static bool PressesButton(KeyCombo k) => k.Mods == Mods.None && k.Key is "enter" or "space";

    /// <summary>
    /// The check right before Enter or Space, against the live focus and the dialog's default button. The gate judged
    /// the screen the model saw, which misses a dialog that an earlier command of the same batch opened.
    /// </summary>
    public static RiskQuestion? LiveKeyQuestion(string key, Element? focused, Element? defaultButton, string app)
    {
        if (focused is not null && Committing.Contains(focused.Role))
        {
            if (RiskyLabel(focused) is { } risky) return new RiskQuestion($"Press “{risky}” in {app}? It's the focused button.", WaiverWords(risky));
            if (focused.Dialog is not null && ConfirmsWarning(focused, null) is { } w)
                return new RiskQuestion($"Press “{Text.Clean(focused.Label, 40)}” in {app}? The dialog says “{w}”.");
        }
        if (key != "enter" || focused?.Role == "textarea" || defaultButton is not { Enabled: true }) return null;
        if (RiskyLabel(defaultButton) is { } label)
            return new RiskQuestion($"Press Enter in {app}? It clicks “{label}”, the default button.", WaiverWords(label));
        return defaultButton.Dialog is not null && ConfirmsWarning(defaultButton, null) is { } warning
            ? new RiskQuestion($"Press Enter in {app}? It clicks “{Text.Clean(defaultButton.Label, 40)}”, and the dialog says “{warning}”.") : null;
    }

    /// <summary>
    /// Whether an element's label changed in a way that matters between the screen the model acted on and now
    /// ("Cancel" became "Delete").
    /// </summary>
    public static bool LabelChangeMatters(string role, string before, string now)
    {
        var a = Text.Words(before);
        var b = Text.Words(now);
        if (a.Count == 0 || b.Count == 0 || a.SequenceEqual(b)) return false;
        bool wasRisky = RiskyLabel(new Element { Id = 0, Role = role, Label = before }) is not null;
        bool isRisky = RiskyLabel(new Element { Id = 0, Role = role, Label = now }) is not null;
        return wasRisky != isRisky || (wasRisky && a[0] != b[0]);
    }

    private static readonly HashSet<string> Stopwords = ["to", "the", "a", "an", "your", "my", "now", "this", "it"];

    /// <summary>The words of a risky label a confirm must repeat. Hints in brackets ("Send (Ctrl+Enter)") are left out.</summary>
    internal static HashSet<string> WaiverWords(string label)
    {
        var core = Text.Words(Regex.Replace(label, @"\([^)]*\)|\[[^\]]*\]", " ")).Where(w => !Stopwords.Contains(w)).ToHashSet();
        return core.Count > 0 ? core : Text.Words(label).Where(w => !Stopwords.Contains(w)).ToHashSet();
    }

    private static readonly string[][] RiskyPhrases = new[]
    {
        "send", "post", "publish", "submit", "reply", "tweet", "buy", "purchase", "pay", "place order", "place your order", "order now",
        "checkout", "check out", "proceed to checkout", "transfer", "delete", "remove", "erase", "discard", "empty recycle bin", "empty trash",
        "empty bin", "move to recycle bin", "move to trash", "move to bin", "uninstall", "sign out", "log out", "format", "reset this pc",
        "shut down", "restart",
    }.Select(p => p.Split(' ')).ToArray();

    private static bool StartsWith(List<string> words, string[] phrase) => words.Count >= phrase.Length && words.Take(phrase.Length).SequenceEqual(phrase);

    /// <summary>The element's label when clicking it looks outward-facing or destructive.</summary>
    internal static string? RiskyLabel(Element e)
    {
        if (!Committing.Contains(e.Role)) return null;
        var words = Text.Words(e.Label);
        // Short labels only: a long link text that merely mentions "delete" is not a Delete button.
        return words.Count is > 0 and <= 4 && RiskyPhrases.Any(p => StartsWith(words, p)) ? Text.Clean(e.Label, 40) : null;
    }

    private static readonly HashSet<string> ConfirmLabels = ["ok", "yes", "continue", "confirm", "proceed", "agree", "allow", "i understand"];
    private static readonly HashSet<string> ConfirmWords = ["yes", "ok", "continue", "confirm", "proceed"];
    private static readonly HashSet<string> CommittingVerbs =
        ["delete", "erase", "remove", "discard", "replace", "overwrite", "empty", "uninstall", "send", "pay", "purchase"];
    private static readonly string[][] BackOut =
        [["cancel"], ["no"], ["not", "now"], ["close"], ["back"], ["go", "back"], ["dismiss"], ["keep"], ["don", "t"], ["do", "not"]];
    private static readonly Regex Warnings = new(
        @"\b(delete|erase|permanently|cannot be undone|can't be undone|can not be undone|remove|discard|overwrite|replace the existing|replace it|"
        + @"replace the file|will be lost|send|purchase|pay|empty the recycle bin|uninstall|factory reset|sign out|log out)\b",
        RegexOptions.IgnoreCase);

    internal static bool AcceptsWarning(string label)
    {
        var words = Text.Words(label);
        if (words.Count == 0 || BackOut.Any(p => StartsWith(words, p))) return false;
        return ConfirmLabels.Contains(string.Join(" ", words)) || ConfirmWords.Contains(words[0]) || (words.Count <= 5 && words.Any(CommittingVerbs.Contains));
    }

    /// <summary>
    /// The warning a click on this element would accept. With a dialog's text, only that text counts. Without one, only
    /// a generic confirm button asks, when any visible text warns.
    /// </summary>
    internal static string? ConfirmsWarning(Element e, Screen? screen)
    {
        if (!Committing.Contains(e.Role)) return null;
        if (e.Dialog is not null) return AcceptsWarning(e.Label) ? Warning(e.Dialog) : null;
        if (screen is null || !ConfirmLabels.Contains(string.Join(" ", Text.Words(e.Label)))) return null;
        return screen.Elements.Where(x => x.Role is "text" or "heading").Select(x => $"{x.Label} {x.Value}").Append(screen.Window)
            .Select(Warning).FirstOrDefault(w => w is not null);
    }

    private static string? Warning(string text)
    {
        var cleaned = Text.Clean(text, 200);
        return Warnings.IsMatch(cleaned) ? Text.Short(cleaned, 60) : null;
    }

    internal static Element? ElementAt(Target target, Screen screen, bool committingOnly)
    {
        if (target is Target.Element id) return screen.Elements.FirstOrDefault(e => e.Id == id.Id);
        var at = screen.Canvas.ToScreen(((Target.Point)target).At);
        return screen.Elements.Where(e => (!committingOnly || Committing.Contains(e.Role)) && e.Frame.Contains(at)).MinBy(e => e.Frame.W * e.Frame.H);
    }

    private static bool IsTrash(string label) => Text.Words(label).Any(w => w is "recycle" or "trash" or "bin" or "delete");

    private static readonly Regex[] Dangerous = new[]
    {
        // PowerShell and cmd
        @"\b(remove-item|clear-disk|format-volume|clear-recyclebin|stop-computer|restart-computer|set-executionpolicy)\b",
        @"(^|[\s;&|(])(del|erase|rd|rmdir)\s+.*(/[sqf]\b|\*)", @"(^|[\s;&|(])(ri|rm|del|rd|rmdir)\s+.*-(r|recurse|fo|force)\b",
        @"(^|[\s;&|(])format(\.com)?\s+[a-z]:", @"\bdiskpart\b", @"\breg(\.exe)?\s+(delete|add|import)\b", @"\bshutdown(\.exe)?\s+[/-]",
        @"\b(iwr|irm|curl|wget|invoke-webrequest|invoke-restmethod)\b[^\n|]*\|\s*(iex|invoke-expression)\b", @"\b(iex|invoke-expression)\b",
        @"\bpowershell(\.exe)?\b.*\s-e(nc|ncodedcommand)?\b", @"\bvssadmin\b", @"\bbcdedit\b", @"\bcipher\s+/w",
        // WSL and Git Bash
        @"(^|[\s;&|(])sudo\s", @"(^|[\s;&|(])rm\s+-[a-z]*[rf]", @"(curl|wget)[^\n|]*\|\s*(sudo\s+)?(ba|z)?sh\b", @"(^|[\s;&|(])mkfs",
        @"(^|[\s;&|(])dd\s+if=", @"ch(mod|own)\s+-r\s", @":\(\)\s*\{", @"git\s+push\s+(-f|--force)",
    }.Select(p => new Regex(p, RegexOptions.IgnoreCase | RegexOptions.Multiline)).ToArray();

    /// <summary>The line of typed text that would run a command able to change or delete files.</summary>
    internal static string? DangerousCommand(string text) =>
        text.Split('\n', '\r').Select(l => l.Trim()).FirstOrDefault(line => Dangerous.Any(d => d.IsMatch(line)));

    private static string Name(string app)
    {
        var n = app.Trim().ToLowerInvariant();
        return n.EndsWith(".exe") ? n[..^4] : n;
    }

    private static bool IsMessaging(Screen? screen, string? opened) => opened is not null
        ? KnownApps.MessagingNames.Contains(Name(opened)) || KnownApps.Messaging.Contains(Name(opened))
        : screen is not null && (KnownApps.Messaging.Contains(screen.Process) || KnownApps.MessagingNames.Contains(Name(screen.App)));

    private static bool IsMail(Screen? screen, string? opened) =>
        opened is not null ? KnownApps.Mail.Contains(Name(opened)) : screen is not null && KnownApps.Mail.Contains(screen.Process);
}
