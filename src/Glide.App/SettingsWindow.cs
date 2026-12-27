using System.IO;
using System.Windows;
using System.Windows.Controls;
using Glide.Core;

namespace Glide.App;

internal sealed class SettingsWindow : Window
{
    private readonly StackPanel list = new() { Margin = new Thickness(22) };
    private readonly List<Action> apply = [];

    public SettingsWindow(GlideSettings s, bool voiceLearned, Action save, Action<GlideSettings> import, Action forgetVoice)
    {
        Title = "Glide settings"; Width = 540; Height = 680; WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Content = new ScrollViewer { Content = list };

        Heading("Claude");
        Choice("Model", ["haiku", "sonnet", "opus"], s.Model, v => s.Model = v);
        Choice("Effort", ["low", "medium", "high"], s.Effort, v => s.Effort = v);
        Field("Path of claude.exe (empty: find it)", s.ClaudePath, v => s.ClaudePath = v);
        Field("Custom instructions", s.CustomInstructions, v => s.CustomInstructions = v, 110);

        Heading("Working");
        Check("Approve everything without asking (risky)", s.AutoApprove, v => s.AutoApprove = v);
        Check("Pause when I click or type", s.PauseOnUserInput, v => s.PauseOnUserInput = v);
        Check("Run simple commands without Claude", s.InstantCommands, v => s.InstantCommands = v);
        Check("Keep drawings until the next task", s.KeepAnnotations, v => s.KeepAnnotations = v);
        Choice("Mouse speed", ["instant", "fast", "balanced", "deliberate"], s.MouseSpeed, v => s.MouseSpeed = v);
        Choice("Screenshots", ["auto", "always", "never"], s.ScreenshotPolicy, v => s.ScreenshotPolicy = v);
        Field("Most steps per task", s.MaxStepsPerTask.ToString(), v => { if (int.TryParse(v, out int n)) s.MaxStepsPerTask = Math.Clamp(n, 1, 500); });
        Check("Start with Windows", s.StartWithWindows, v => s.StartWithWindows = v);

        Heading("Jarvis (voice)");
        Note("The first time, this downloads about 650 MB of speech models. Listening, speech and voice checks then run on this PC.");
        Check("Listen for “Jarvis”", s.JarvisMode, v => s.JarvisMode = v);
        Check("Also act without the name when I clearly mean Glide (needs Ollama)", s.OpenListening, v => s.OpenListening = v);
        Field("Ollama model for that", s.AddresseeModel, v => s.AddresseeModel = v);
        Check("Only my voice, once it is learned (say “Jarvis, learn my voice”)", s.OnlyMyVoice, v => s.OnlyMyVoice = v);
        Check("Use the PC's own microphone, even with a headset", s.UseBuiltInMicrophone, v => s.UseBuiltInMicrophone = v);
        Check("Speak replies", s.SpeakReplies, v => s.SpeakReplies = v);

        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 20, 0, 0) };
        Button("Save", () => { apply.ForEach(a => a()); save(); Close(); });
        Button("Import…", () =>
        {
            var pick = new Microsoft.Win32.OpenFileDialog { Filter = "Glide settings (*.json)|*.json" };
            if (pick.ShowDialog(this) != true) return;
            try
            {
                var read = GlideSettings.FromJson(File.ReadAllText(pick.FileName));
                if (read.AutoApprove && MessageBox.Show(this, "These settings let Glide act without asking you first, even for deleting, sending or paying. Keep that on?", "Glide",
                        MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) read.AutoApprove = false;
                Close();
                import(read);
            }
            catch (Exception e) when (e is IOException or System.Text.Json.JsonException or UnauthorizedAccessException) { MessageBox.Show(this, "That file couldn't be read as Glide settings.", "Glide"); }
        });
        if (voiceLearned) Button("Forget my voice", () => { forgetVoice(); Close(); });
        list.Children.Add(row);

        void Button(string text, Action click)
        {
            var b = new Button { Content = text, Padding = new Thickness(16, 5, 16, 5), Margin = new Thickness(0, 0, 10, 0) };
            b.Click += (_, _) => click();
            row.Children.Add(b);
        }
    }

    private void Heading(string text) => list.Children.Add(new TextBlock { Text = text, FontSize = 17, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 14, 0, 8) });
    private void Note(string text) => list.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Opacity = 0.7, Margin = new Thickness(0, 0, 0, 6) });

    private void Check(string text, bool on, Action<bool> set)
    {
        var box = new CheckBox { Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }, IsChecked = on, Margin = new Thickness(0, 4, 0, 4) };
        list.Children.Add(box);
        apply.Add(() => set(box.IsChecked == true));
    }

    private void Field(string text, string value, Action<string> set, double height = double.NaN)
    {
        list.Children.Add(new TextBlock { Text = text, Margin = new Thickness(0, 6, 0, 3) });
        var box = new TextBox { Text = value, Height = height, Padding = new Thickness(4), AcceptsReturn = height > 0, TextWrapping = height > 0 ? TextWrapping.Wrap : TextWrapping.NoWrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        list.Children.Add(box);
        apply.Add(() => set(box.Text.Trim()));
    }

    private void Choice(string text, string[] options, string value, Action<string> set)
    {
        list.Children.Add(new TextBlock { Text = text, Margin = new Thickness(0, 6, 0, 3) });
        var box = new ComboBox { ItemsSource = options.Contains(value) ? options : [.. options, value], SelectedItem = value };
        list.Children.Add(box);
        apply.Add(() => set((string)box.SelectedItem));
    }
}
