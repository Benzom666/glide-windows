using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Glide.Core;
using static Glide.App.Native;

namespace Glide.App;

/// <summary>The command bar at the bottom of the screen: a text box, what Glide is doing, and its questions.</summary>
internal sealed class Panel : Window
{
    private static readonly Brush Ink = Brushes.White, Dim = new SolidColorBrush(Color.FromRgb(165, 170, 180)), Accent = new SolidColorBrush(Color.FromRgb(90, 200, 250));

    private readonly TextBox input = new() { Background = Brushes.Transparent, Foreground = Ink, CaretBrush = Ink, BorderThickness = new Thickness(0), FontSize = 17 };
    private readonly TextBlock status = new() { Foreground = Dim, FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0), MaxHeight = 160 };
    private readonly System.Windows.Shapes.Ellipse dot = new() { Width = 10, Height = 10, Fill = Dim, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel buttons = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed };
    private TaskCompletionSource<bool>? question;
    private bool atTop;

    public event Action<string>? Submitted;
    public event Action? StopPressed;

    public Panel()
    {
        Title = "Glide";
        WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent; Topmost = true; ShowInTaskbar = false;
        ShowActivated = false; ResizeMode = ResizeMode.NoResize; SizeToContent = SizeToContent.Height; Width = 560;
        var row = new DockPanel();
        DockPanel.SetDock(dot, Dock.Left);
        row.Children.Add(dot);
        row.Children.Add(input);
        var yes = MakeButton("Yes", Accent, Brushes.Black);
        var no = MakeButton("No", new SolidColorBrush(Color.FromRgb(70, 74, 84)), Ink);
        yes.Click += (_, _) => Answer(true);
        no.Click += (_, _) => Answer(false);
        buttons.Children.Add(yes);
        buttons.Children.Add(no);
        Content = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(240, 28, 30, 36)), BorderBrush = new SolidColorBrush(Color.FromRgb(62, 66, 76)), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(16), Padding = new Thickness(18, 14, 18, 14), Child = new StackPanel { Children = { row, status, buttons } },
        };
        input.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || input.Text.Trim().Length == 0) return;
            var text = input.Text;
            input.Clear();
            Submitted?.Invoke(text);
        };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { StopPressed?.Invoke(); Hide(); } };
        SizeChanged += (_, _) => Place();
        SourceInitialized += (_, _) =>
        {
            var h = new WindowInteropHelper(this).Handle;
            SetWindowLongPtr(h, -20, GetWindowLongPtr(h, -20) | 0x80);
            SetWindowDisplayAffinity(h, 0x11); // Not in screenshots, so the model never sees this bar.
        };
    }

    private static Button MakeButton(string text, Brush back, Brush front) =>
        new() { Content = text, Background = back, Foreground = front, BorderThickness = new Thickness(0), Padding = new Thickness(20, 5, 20, 5), Margin = new Thickness(0, 0, 10, 0), FontSize = 14 };

    private void Place()
    {
        var work = SystemParameters.WorkArea;
        Left = work.Left + (work.Width - Width) / 2;
        Top = atTop ? work.Top + 24 : work.Bottom - ActualHeight - 24;
    }

    /// <summary>Moves to the other end of the screen when a click is about to land on it.</summary>
    public void StepAside(Pt p) => Dispatcher.Invoke(() =>
    {
        if (!IsVisible || !Frame(new WindowInteropHelper(this).Handle).Contains(p)) return;
        atTop = !atTop;
        Place();
        UpdateLayout();
    });

    public void Reveal(bool focus)
    {
        if (!IsVisible) { atTop = false; Show(); Place(); }
        if (!focus) return;
        Launcher.BringToFront(new WindowInteropHelper(this).Handle);
        Activate();
        input.Focus();
    }

    public void Status(string? text, bool important = false)
    {
        status.Text = text ?? "";
        status.Foreground = important ? Ink : Dim;
        status.FontSize = important ? 15 : 13;
    }

    public void Busy(AgentPhase phase) => dot.Fill = phase switch
    {
        AgentPhase.Idle => Dim, AgentPhase.Paused or AgentPhase.Confirming => Brushes.Orange, AgentPhase.Error => Brushes.Tomato, _ => Accent,
    };

    public bool IsAsking => question is not null;

    public Task<bool> Ask(string text, CancellationToken ct)
    {
        question?.TrySetResult(false);
        var mine = question = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Reveal(false);
        Status(text, true);
        buttons.Visibility = Visibility.Visible;
        ct.Register(() => Dispatcher.BeginInvoke(() => { if (question == mine) Answer(false); }));
        return mine.Task;
    }

    public void Answer(bool yes)
    {
        buttons.Visibility = Visibility.Collapsed;
        var q = question;
        question = null;
        Status(null);
        q?.TrySetResult(yes);
    }
}
