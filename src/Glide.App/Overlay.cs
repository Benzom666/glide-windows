using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Glide.Core;
using static Glide.App.Native;

namespace Glide.App;

/// <summary>A transparent window over the screen for the model's circles, arrows and notes. Clicks go through it.</summary>
internal sealed class Overlay(Func<GlideSettings> settings)
{
    private readonly Dispatcher ui = Dispatcher.CurrentDispatcher;
    private readonly System.Windows.Controls.Canvas canvas = new();
    private Window? window;
    private Box area;
    private readonly DispatcherTimer fade = new() { Interval = TimeSpan.FromSeconds(8) };

    /// <summary>Everything is in screen pixels.</summary>
    public void Add(DrawKind kind, Box? around, IReadOnlyList<Pt> points, string? label, string? color) => ui.Invoke(() =>
    {
        var center = around?.Center ?? (points.Count > 0 ? points[0] : Input.Position);
        double scale = Prepare(center);
        Point P(Pt p) => new((p.X - area.X) / scale, (p.Y - area.Y) / scale);
        var brush = new SolidColorBrush(ColorOf(color));
        Rect? box = around is { } b ? new Rect(P(new Pt(b.X, b.Y)), new Size(b.W / scale, b.H / scale)) : null;
        var at = P(center);
        switch (kind)
        {
            case DrawKind.Circle:
                var r = box ?? new Rect(at.X - 28, at.Y - 28, 56, 56);
                Put(new Ellipse { Width = r.Width + 20, Height = r.Height + 20, Stroke = brush, StrokeThickness = 4 }, r.X - 10, r.Y - 10);
                break;
            case DrawKind.Box when box is { } x: Put(new Rectangle { Width = x.Width + 8, Height = x.Height + 8, Stroke = brush, StrokeThickness = 3, RadiusX = 6, RadiusY = 6 }, x.X - 4, x.Y - 4); break;
            case DrawKind.Highlight when box is { } x: Put(new Rectangle { Width = x.Width, Height = x.Height, Fill = brush, Opacity = 0.3 }, x.X, x.Y); break;
            case DrawKind.Path: Put(new Polyline { Points = new PointCollection(points.Select(P)), Stroke = brush, StrokeThickness = 4 }, 0, 0); break;
            case DrawKind.Arrow:
                var tip = points.Count > 1 ? P(points[^1]) : at;
                var tail = points.Count > 1 ? P(points[0]) : new Point(tip.X + (tip.X > 160 ? -110 : 110), tip.Y + (tip.Y > 130 ? -80 : 80));
                var way = tail - tip; way.Normalize();
                var side = new Vector(-way.Y, way.X);
                Put(new Polyline { Points = [tail, tip, tip + way * 18 + side * 10, tip, tip + way * 18 - side * 10], Stroke = brush, StrokeThickness = 4 }, 0, 0);
                at = tail;
                break;
        }
        if (!string.IsNullOrEmpty(label))
        {
            var text = new Border
            {
                Background = brush, CornerRadius = new CornerRadius(6), Padding = new Thickness(8, 4, 8, 4),
                Child = new TextBlock { Text = label, Foreground = Brushes.Black, FontSize = 15, FontWeight = FontWeights.SemiBold, MaxWidth = 320, TextWrapping = TextWrapping.Wrap },
            };
            Put(text, Math.Max(4, at.X - 20), box is { } x ? x.Bottom + 14 : at.Y + 14);
        }
    });

    private void Put(UIElement e, double x, double y)
    {
        System.Windows.Controls.Canvas.SetLeft(e, x);
        System.Windows.Controls.Canvas.SetTop(e, y);
        canvas.Children.Add(e);
    }

    /// <summary>Covers the monitor the point is on and returns its scale.</summary>
    private double Prepare(Pt at)
    {
        if (window is null)
        {
            window = new Window
            {
                WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent, Topmost = true, ShowInTaskbar = false,
                ShowActivated = false, IsHitTestVisible = false, ResizeMode = ResizeMode.NoResize, Content = canvas, Title = "Glide drawings",
            };
            var h = new WindowInteropHelper(window).EnsureHandle();
            SetWindowLongPtr(h, -20, GetWindowLongPtr(h, -20) | 0x20 | 0x80 | 0x08000000); // Click-through, not in Alt+Tab, never active.
            SetWindowDisplayAffinity(h, 0x11);
            fade.Tick += (_, _) => { fade.Stop(); Clear(); };
        }
        var handle = new WindowInteropHelper(window).Handle;
        var monitor = MonitorAt(at);
        if (!monitor.Equals(area)) canvas.Children.Clear();
        area = monitor;
        window.Show();
        // Twice: crossing to a monitor with another scale resizes the window.
        for (int i = 0; i < 2; i++) SetWindowPos(handle, -1, (int)area.X, (int)area.Y, (int)area.W, (int)area.H, 0x10);
        fade.Stop();
        if (!settings().KeepAnnotations) fade.Start();
        return VisualTreeHelper.GetDpi(window).DpiScaleX;
    }

    public void Clear() => ui.Invoke(() => { canvas.Children.Clear(); window?.Hide(); });

    private static Color ColorOf(string? name) => name?.ToLowerInvariant() switch
    {
        "red" => Color.FromRgb(255, 90, 90), "green" => Color.FromRgb(80, 220, 120), "blue" => Color.FromRgb(90, 170, 255), "orange" => Color.FromRgb(255, 165, 60),
        "purple" => Color.FromRgb(190, 130, 255), "pink" => Color.FromRgb(255, 130, 190), "white" => Colors.White, _ => Color.FromRgb(255, 215, 60),
    };
}
