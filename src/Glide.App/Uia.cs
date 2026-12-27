using System.Diagnostics;
using System.Windows.Automation;
using Glide.Core;
using static Glide.App.Native;

namespace Glide.App;

/// <summary>Reads windows through UI Automation, Windows' accessibility interface.</summary>
internal sealed class Uia
{
    private const int MaxElements = 350;
    private static readonly TimeSpan Budget = TimeSpan.FromMilliseconds(1500);

    private readonly Dictionary<string, int> ids = [];
    private readonly Dictionary<int, AutomationElement> elements = [];
    private readonly Dictionary<int, string?> dialogs = [];
    private int nextId = 1;

    private static readonly CacheRequest Cache = MakeCache();

    private static CacheRequest MakeCache()
    {
        var c = new CacheRequest { TreeScope = TreeScope.Element, TreeFilter = Automation.ControlViewCondition };
        foreach (var p in new[]
        {
            AutomationElement.ControlTypeProperty, AutomationElement.LocalizedControlTypeProperty, AutomationElement.NameProperty, AutomationElement.HelpTextProperty,
            AutomationElement.BoundingRectangleProperty, AutomationElement.IsEnabledProperty, AutomationElement.HasKeyboardFocusProperty, AutomationElement.IsPasswordProperty,
            AutomationElement.IsOffscreenProperty, AutomationElement.IsKeyboardFocusableProperty, AutomationElement.IsInvokePatternAvailableProperty,
            AutomationElement.IsValuePatternAvailableProperty, AutomationElement.IsTextPatternAvailableProperty, ValuePattern.ValueProperty, ValuePattern.IsReadOnlyProperty,
            TogglePattern.ToggleStateProperty, SelectionItemPattern.IsSelectedProperty, RangeValuePattern.ValueProperty,
        }) c.Add(p);
        return c;
    }

    private static T? Get<T>(AutomationElement e, AutomationProperty p) => e.GetCachedPropertyValue(p, true) is T v ? v : default;

    /// <summary>The elements of a window and of the menus open above it. The list may be cut short.</summary>
    public (List<Element> Elements, bool Truncated) Read(nint window, IEnumerable<nint> popups)
    {
        lock (ids)
        {
            var found = new List<Element>();
            var watch = Stopwatch.StartNew();
            bool truncated = false;
            elements.Clear();
            dialogs.Clear();
            foreach (var popup in popups) Walk(popup, "menu");
            Walk(window, ClassName(window) == "#32770" ? "dialog" : null);
            return (found, truncated);

            void Walk(nint w, string? layer)
            {
                try
                {
                    var root = AutomationElement.FromHandle(w).GetUpdatedCache(Cache);
                    if (layer is null && root.TryGetCurrentPattern(WindowPattern.Pattern, out var pattern) && ((WindowPattern)pattern).Current.IsModal) layer = "dialog";
                    int start = found.Count;
                    Children(root, layer, "", 0);
                    if (layer == "dialog") DescribeDialog(start, Title(w));
                }
                catch (Exception e) when (IsGone(e)) { }
            }

            void Children(AutomationElement parent, string? layer, string parentLabel, int depth)
            {
                if (depth > 40 || truncated) return;
                AutomationElementCollection children;
                try { using (Cache.Activate()) children = parent.FindAll(TreeScope.Children, Condition.TrueCondition); }
                catch (Exception e) when (IsGone(e)) { return; }
                foreach (AutomationElement child in children)
                {
                    if (found.Count >= MaxElements || watch.Elapsed > Budget) { truncated = true; return; }
                    try { Visit(child, layer, parentLabel, depth); }
                    catch (Exception e) when (IsGone(e)) { }
                }
            }

            void Visit(AutomationElement e, string? layer, string parentLabel, int depth)
            {
                if (Get<bool>(e, AutomationElement.IsOffscreenProperty)) return;
                var type = Get<ControlType>(e, AutomationElement.ControlTypeProperty);
                bool isDialog = layer != "dialog" && (type == ControlType.Window || Get<string>(e, AutomationElement.LocalizedControlTypeProperty) is "dialog" or "alert dialog");
                if (type == ControlType.Menu) layer ??= "menu";
                if (isDialog) layer = "dialog";
                int start = found.Count;
                var element = Describe(e, layer);
                if (element is not null && !(element.Role == "text" && element.Label == parentLabel))
                {
                    elements[element.Id] = e;
                    found.Add(element);
                }
                // The parts of these repeat what they already say.
                if (element?.Role is not ("button" or "text" or "image" or "checkbox" or "radio" or "slider" or "textarea" or "password"))
                    Children(e, layer, element?.Label ?? parentLabel, depth + 1);
                if (isDialog) DescribeDialog(start, Get<string>(e, AutomationElement.NameProperty) ?? "");
            }

            void DescribeDialog(int start, string title)
            {
                var text = string.Join(" ", found.Skip(start).Where(x => x.Role is "text" or "heading").Select(x => x.Label).Prepend(title).Where(x => x.Length > 0));
                for (int i = start; i < found.Count; i++) { found[i] = found[i] with { Dialog = text }; dialogs[found[i].Id] = text; }
            }
        }
    }

    private static bool IsGone(Exception e) =>
        e is ElementNotAvailableException or System.Runtime.InteropServices.COMException or InvalidOperationException or TimeoutException or ArgumentException or UnauthorizedAccessException;

    /// <summary>The element for the model, or null for layout and decoration.</summary>
    private Element? Describe(AutomationElement e, string? layer)
    {
        var type = Get<ControlType>(e, AutomationElement.ControlTypeProperty);
        var frame = Get<System.Windows.Rect>(e, AutomationElement.BoundingRectangleProperty);
        if (type is null || frame.IsEmpty || frame.Width < 2 || frame.Height < 2) return null;
        var name = Get<string>(e, AutomationElement.NameProperty)?.Trim() ?? "";
        if (name.Length == 0) name = Get<string>(e, AutomationElement.HelpTextProperty)?.Trim() ?? "";
        bool hasValue = Get<bool>(e, AutomationElement.IsValuePatternAvailableProperty), readOnly = Get<bool>(e, ValuePattern.IsReadOnlyProperty);
        bool editable = hasValue ? !readOnly : Get<bool>(e, AutomationElement.IsTextPatternAvailableProperty);

        string? role = null;
        if (Get<bool>(e, AutomationElement.IsPasswordProperty)) role = "password";
        else if (type == ControlType.Button) role = "button";
        else if (type == ControlType.SplitButton) role = "menubutton";
        else if (type == ControlType.Edit) role = frame.Height > 60 ? "textarea" : "field";
        // A web page is a read-only document; an editor's text is an editable one.
        else if (type == ControlType.Document) role = editable && Get<bool>(e, AutomationElement.IsKeyboardFocusableProperty) ? "textarea" : null;
        else if (type == ControlType.CheckBox) role = "checkbox";
        else if (type == ControlType.RadioButton) role = "radio";
        else if (type == ControlType.ComboBox) role = "combobox";
        else if (type == ControlType.Hyperlink) role = "link";
        else if (type == ControlType.MenuItem) role = "menuitem";
        else if (type == ControlType.TabItem) role = "tab";
        else if (type == ControlType.ListItem || type == ControlType.TreeItem || type == ControlType.DataItem) role = "row";
        else if (type == ControlType.HeaderItem) role = "header";
        else if (type == ControlType.Slider) role = "slider";
        else if (type == ControlType.Spinner) role = "stepper";
        else if (name.Length == 0) return null;
        else if (type == ControlType.Text) role = "text";
        else if (type == ControlType.Image) role = "image";
        else if (type == ControlType.ProgressBar) role = "progress";
        else if (Get<bool>(e, AutomationElement.IsInvokePatternAvailableProperty)) role = "button";
        if (role is null) return null;

        string? value = role switch
        {
            "password" => null,
            "checkbox" or "radio" when Get<object>(e, TogglePattern.ToggleStateProperty) is ToggleState t => t == ToggleState.On ? "1" : "0",
            "radio" => Get<bool>(e, SelectionItemPattern.IsSelectedProperty) ? "1" : "0",
            "slider" or "stepper" or "progress" when Get<object>(e, RangeValuePattern.ValueProperty) is double d => d.ToString("0.##"),
            "field" or "textarea" or "combobox" or "row" when hasValue => Get<string>(e, ValuePattern.ValueProperty),
            "field" or "textarea" => DocumentText(e),
            _ => null,
        };
        var key = string.Join(".", e.GetRuntimeId());
        if (!ids.TryGetValue(key, out int id)) ids[key] = id = nextId++;
        return new Element
        {
            Id = id, Role = role, Label = name.Length > 300 ? name[..300] : name, Value = value?.Length > 2000 ? value[..2000] : value,
            Frame = new Box(frame.X, frame.Y, frame.Width, frame.Height), Enabled = Get<bool>(e, AutomationElement.IsEnabledProperty),
            Focused = Get<bool>(e, AutomationElement.HasKeyboardFocusProperty), Selected = role is "row" or "tab" && Get<bool>(e, SelectionItemPattern.IsSelectedProperty), Layer = layer,
        };
    }

    /// <summary>Editors such as Notepad and Word offer their text only this way.</summary>
    private static string? DocumentText(AutomationElement e)
    {
        try { return e.TryGetCurrentPattern(TextPattern.Pattern, out var p) ? ((TextPattern)p).DocumentRange.GetText(2000).ReplaceLineEndings("\n") : null; }
        catch (Exception x) when (IsGone(x)) { return null; }
    }

    /// <summary>An element of the latest reading as it is now, or null when it is gone.</summary>
    public Element? Live(int id)
    {
        lock (ids)
        {
            if (!elements.TryGetValue(id, out var e)) return null;
            try
            {
                var now = e.GetUpdatedCache(Cache);
                return Get<bool>(now, AutomationElement.IsOffscreenProperty) ? null : Describe(now, null) is { } d ? d with { Id = id, Dialog = dialogs.GetValueOrDefault(id) } : null;
            }
            catch (Exception x) when (IsGone(x)) { return null; }
        }
    }

    public bool Focus(int id)
    {
        lock (ids)
        {
            if (!elements.TryGetValue(id, out var e)) return false;
            try { e.SetFocus(); } catch (Exception x) when (IsGone(x)) { return false; }
        }
        for (int i = 0; i < 8; i++)
        {
            if (Live(id) is { Focused: true }) return true;
            Thread.Sleep(25);
        }
        return false;
    }

    public Element? Focused()
    {
        lock (ids)
        {
            try
            {
                var e = AutomationElement.FocusedElement?.GetUpdatedCache(Cache);
                var d = e is null ? null : Describe(e, null);
                return d?.Role is "button" or "menubutton" or "link" ? d with { Dialog = DialogText(GetForegroundWindow()) } : d;
            }
            catch (Exception x) when (IsGone(x)) { return null; }
        }
    }

    /// <summary>The button Enter presses in a classic dialog, whichever control has the focus.</summary>
    public Element? DefaultButton()
    {
        var w = GetForegroundWindow();
        if (ClassName(w) != "#32770") return null;
        const uint GetDefId = 0x400;
        if (SendMessageTimeoutW(w, GetDefId, 0, 0, 2, 200, out var result) == 0 || (result >> 16 & 0xFFFF) != 0x534B) return null;
        var button = GetDlgItem(w, (int)(result & 0xFFFF));
        if (button == 0) return null;
        lock (ids)
        {
            try { return Describe(AutomationElement.FromHandle(button).GetUpdatedCache(Cache), "dialog") is { } d ? d with { Dialog = DialogText(w) } : null; }
            catch (Exception x) when (IsGone(x)) { return null; }
        }
    }

    private static string? DialogText(nint w)
    {
        if (ClassName(w) != "#32770") return null;
        var texts = AutomationElement.FromHandle(w).FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));
        return string.Join(" ", texts.Cast<AutomationElement>().Take(20).Select(t => t.Current.Name).Prepend(Title(w)).Where(t => t.Length > 0));
    }
}
