using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace Cicada.App;

/// Small code-built control kit: every control is keyboard-focusable, has a visible focus ring,
/// hover/press states and themed colors.
static class Ui
{
    public static T Res<T>(this T e, DependencyProperty p, string key) where T : FrameworkElement { e.SetResourceReference(p, key); return e; }

    public static TextBlock Text(string text, double size = 13, string color = "Text", FontWeight? weight = null, bool mono = false, TextWrapping wrap = TextWrapping.NoWrap)
    {
        var t = new TextBlock { Text = text, FontSize = size, FontWeight = weight ?? FontWeights.Normal, FontFamily = mono ? Theme.Mono : Theme.Sans, TextWrapping = wrap, TextTrimming = wrap == TextWrapping.NoWrap ? TextTrimming.CharacterEllipsis : TextTrimming.None };
        t.SetResourceReference(TextBlock.ForegroundProperty, color);
        return t;
    }

    public static TextBlock Label(string key, double size = 13, string color = "Text", FontWeight? weight = null) => Text(Cicada.Realtime.Strings.T(key), size, color, weight);

    /// The CapyTranslate mark (capybara with headphones and translation bubbles).
    public static Image Logo(double size) => new()
    {
        Width = size, Height = size,
        Source = new System.Windows.Media.Imaging.BitmapImage(new Uri("pack://application:,,,/Assets/capy-256.png")),
        SnapsToDevicePixels = true,
    };

    public static Border Card(UIElement child, double padding = 18, double radius = 14)
    {
        var b = new Border { Child = child, Padding = new Thickness(padding), CornerRadius = new CornerRadius(radius), BorderThickness = new Thickness(1), SnapsToDevicePixels = true };
        b.SetResourceReference(Border.BackgroundProperty, "Surface");
        b.SetResourceReference(Border.BorderBrushProperty, "Border");
        return b;
    }

    public static System.Windows.Shapes.Path Icon(string name, double size = 18, string color = "Text2", double stroke = 1.75)
    {
        var p = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(Theme.Icons[name]), Stretch = Stretch.Uniform, Width = size, Height = size,
            StrokeThickness = stroke, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
            SnapsToDevicePixels = true,
        };
        p.SetResourceReference(Shape.StrokeProperty, color);
        return p;
    }

    public static StackPanel Row(double gap, params UIElement[] items)
    {
        var s = new StackPanel { Orientation = Orientation.Horizontal };
        for (int i = 0; i < items.Length; i++)
        {
            if (items[i] is FrameworkElement fe && i > 0) fe.Margin = new Thickness(gap, fe.Margin.Top, fe.Margin.Right, fe.Margin.Bottom);
            s.Children.Add(items[i]);
        }
        return s;
    }

    public static StackPanel Col(double gap, params UIElement[] items)
    {
        var s = new StackPanel();
        for (int i = 0; i < items.Length; i++)
        {
            if (items[i] is FrameworkElement fe && i > 0) fe.Margin = new Thickness(fe.Margin.Left, gap, fe.Margin.Right, fe.Margin.Bottom);
            s.Children.Add(items[i]);
        }
        return s;
    }

    public static void Fade(UIElement e, double to, Duration? d = null)
    {
        e.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(to, d ?? Theme.Normal) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }

    public static Border Chip(UIElement content, string bg = "Bg2", string border = "Border")
    {
        var b = new Border { Child = content, Padding = new Thickness(10, 5, 10, 5), CornerRadius = new CornerRadius(999), BorderThickness = new Thickness(1) };
        b.SetResourceReference(Border.BackgroundProperty, bg);
        b.SetResourceReference(Border.BorderBrushProperty, border);
        return b;
    }

    public static Ellipse Dot(string color, double size = 8)
    {
        var d = new Ellipse { Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center };
        d.SetResourceReference(Shape.FillProperty, color);
        return d;
    }

    public static Border Divider()
    {
        var b = new Border { Height = 1, Margin = new Thickness(0, 4, 0, 4) };
        b.SetResourceReference(Border.BackgroundProperty, "Border");
        return b;
    }

    public static ScrollViewer Scroll(UIElement content) => new() { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false };
}

/// Button: variants primary (accent gradient), secondary (surface), ghost, danger.
sealed class Btn : Border
{
    public event Action? Click;
    readonly ContentPresenter content = new();
    readonly string variant;
    bool hover, down, enabled = true;

    public Btn(string text, string variant = "secondary", string? icon = null, double height = 36)
    {
        this.variant = variant;
        Height = height;
        CornerRadius = new CornerRadius(height >= 48 ? height / 2 : 10);
        BorderThickness = new Thickness(1);
        Padding = new Thickness(height >= 48 ? 28 : 14, 0, height >= 48 ? 28 : 14, 0);
        Focusable = true;
        FocusVisualStyle = null;
        Cursor = Cursors.Hand;
        SnapsToDevicePixels = true;
        var label = Ui.Text(text, height >= 48 ? 14 : 13, variant == "primary" ? "White" : variant == "danger" ? "Err" : "Text", height >= 48 ? FontWeights.SemiBold : FontWeights.Medium);
        if (variant == "primary") label.Foreground = Brushes.White;
        label.VerticalAlignment = VerticalAlignment.Center;
        Label = label;
        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        if (icon is not null)
        {
            var ic = Ui.Icon(icon, height >= 48 ? 16 : 14, variant == "primary" ? "Text" : variant == "danger" ? "Err" : "Text2");
            if (variant == "primary") ic.Stroke = Brushes.White;
            ic.Margin = new Thickness(0, 0, 8, 0);
            row.Children.Add(ic);
        }
        row.Children.Add(label);
        Child = row;
        Paint();
        Theme.Changed += Paint;
        MouseEnter += (_, _) => { hover = true; Paint(); };
        MouseLeave += (_, _) => { hover = down = false; Paint(); };
        MouseLeftButtonDown += (_, e) => { down = true; Paint(); CaptureMouse(); e.Handled = true; };
        MouseLeftButtonUp += (_, e) => { var was = down; down = false; ReleaseMouseCapture(); Paint(); if (was && hover && enabled) Click?.Invoke(); e.Handled = true; };
        KeyDown += (_, e) => { if ((e.Key is Key.Enter or Key.Space) && enabled) { Click?.Invoke(); e.Handled = true; } };
        GotKeyboardFocus += (_, _) => Paint();
        LostKeyboardFocus += (_, _) => Paint();
    }

    public TextBlock Label { get; }
    public string Text { get => Label.Text; set => Label.Text = value; }
    public bool Enabled { get => enabled; set { enabled = value; Opacity = value ? 1 : 0.45; Cursor = value ? Cursors.Hand : Cursors.Arrow; } }

    void Paint()
    {
        if (Application.Current is null) return;
        switch (variant)
        {
            case "primary":
                var a = Theme.C("Accent");
                var lift = down ? 0.85 : hover ? 1.12 : 1.0;
                Background = new LinearGradientBrush(Scale(a, lift), Scale(Color.FromRgb(0x6D, 0x28, 0xD9), lift), 0);
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 255, 255, 255));
                break;
            case "danger":
                Background = Theme.B(down ? "SurfacePress" : hover ? "ErrSoft" : "Surface");
                BorderBrush = Theme.B("Err");
                break;
            case "ghost":
                Background = down ? Theme.B("SurfacePress") : hover ? Theme.B("SurfaceHover") : Brushes.Transparent;
                BorderBrush = Brushes.Transparent;
                break;
            default:
                Background = Theme.B(down ? "SurfacePress" : hover ? "SurfaceHover" : "Surface");
                BorderBrush = Theme.B(IsKeyboardFocused ? "Accent" : "BorderStrong");
                break;
        }
        if (IsKeyboardFocused && variant != "secondary") BorderBrush = Theme.B("Accent2");
    }

    static Color Scale(Color c, double f) => Color.FromRgb((byte)Math.Min(255, c.R * f), (byte)Math.Min(255, c.G * f), (byte)Math.Min(255, c.B * f));
}

/// Toggle switch with label.
sealed class Switch : DockPanel
{
    readonly Border track = new() { Width = 38, Height = 22, CornerRadius = new CornerRadius(11), Cursor = Cursors.Hand, Focusable = true, FocusVisualStyle = null };
    readonly Ellipse knob = new() { Width = 16, Height = 16, Fill = Brushes.White, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(3, 0, 0, 0) };
    readonly TranslateTransform move = new();
    bool on;
    public event Action<bool>? Toggled;

    public Switch(string label, bool initial, string? hint = null)
    {
        LastChildFill = true;
        Margin = new Thickness(0, 6, 0, 6);
        track.Child = knob;
        knob.RenderTransform = move;
        DockPanel.SetDock(track, Dock.Right);
        Children.Add(track);
        var col = Ui.Col(2, Ui.Text(label, 13, "Text", wrap: TextWrapping.Wrap));
        if (hint is not null) col.Children.Add(Ui.Text(hint, 12, "Text3", wrap: TextWrapping.Wrap));
        col.Margin = new Thickness(0, 0, 16, 0);
        col.VerticalAlignment = VerticalAlignment.Center;
        Children.Add(col);
        on = initial;
        Paint(false);
        Theme.Changed += () => Paint(false);
        track.MouseLeftButtonUp += (_, _) => Set(!on, true);
        track.KeyDown += (_, e) => { if (e.Key is Key.Space or Key.Enter) { Set(!on, true); e.Handled = true; } };
        track.GotKeyboardFocus += (_, _) => track.BorderThickness = new Thickness(2);
        track.LostKeyboardFocus += (_, _) => track.BorderThickness = new Thickness(0);
        track.SetResourceReference(Border.BorderBrushProperty, "Accent2");
        AutomationProperties.SetName(track, label);
    }

    public bool On => on;

    public void Set(bool value, bool notify)
    {
        if (on == value && !notify) return;
        on = value;
        Paint(true);
        if (notify) Toggled?.Invoke(on);
    }

    void Paint(bool animate)
    {
        track.Background = Theme.B(on ? "Accent" : "BorderStrong");
        var to = on ? 16 : 0;
        if (animate && !Theme.ReducedMotion) move.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(to, Theme.Fast) { EasingFunction = new CubicEase() });
        else { move.BeginAnimation(TranslateTransform.XProperty, null); move.X = to; }
    }
}

static class AutomationProperties
{
    public static void SetName(DependencyObject o, string name) => System.Windows.Automation.AutomationProperties.SetName(o, name);
}

/// Horizontal slider with label and value text. Arrow keys adjust it.
sealed class RangeSlider : Grid
{
    readonly Border track = new() { Height = 4, CornerRadius = new CornerRadius(2), VerticalAlignment = VerticalAlignment.Center };
    readonly Border fill = new() { Height = 4, CornerRadius = new CornerRadius(2), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
    readonly Ellipse thumb = new() { Width = 14, Height = 14, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
    readonly Grid area = new() { Height = 22, Background = Brushes.Transparent, Cursor = Cursors.Hand, Focusable = true, FocusVisualStyle = null };
    readonly TextBlock valueText;
    readonly double min, max, step;
    readonly Func<double, string> format;
    double value;
    public event Action<double>? Changed;

    public RangeSlider(string label, double min, double max, double value, Func<double, string> format, double step = 0.01)
    {
        this.min = min; this.max = max; this.step = step; this.format = format;
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Margin = new Thickness(0, 6, 0, 6);
        var head = new DockPanel();
        valueText = Ui.Text("", 12, "Text2", mono: true);
        DockPanel.SetDock(valueText, Dock.Right);
        head.Children.Add(valueText);
        head.Children.Add(Ui.Text(label, 13));
        Children.Add(head);
        track.SetResourceReference(Border.BackgroundProperty, "BorderStrong");
        fill.SetResourceReference(Border.BackgroundProperty, "Accent");
        thumb.Fill = Brushes.White;
        thumb.SetResourceReference(Shape.StrokeProperty, "Accent");
        thumb.StrokeThickness = 2;
        area.Children.Add(track); area.Children.Add(fill); area.Children.Add(thumb);
        area.Margin = new Thickness(0, 8, 0, 0);
        SetRow(area, 1);
        Children.Add(area);
        AutomationProperties.SetName(area, label);
        area.MouseLeftButtonDown += (_, e) => { area.CaptureMouse(); area.Focus(); FromMouse(e.GetPosition(area).X); };
        area.MouseMove += (_, e) => { if (area.IsMouseCaptured) FromMouse(e.GetPosition(area).X); };
        area.MouseLeftButtonUp += (_, _) => area.ReleaseMouseCapture();
        area.KeyDown += (_, e) =>
        {
            if (e.Key is Key.Left or Key.Down) { Value = this.value - Math.Max(step, (max - min) / 50); e.Handled = true; }
            if (e.Key is Key.Right or Key.Up) { Value = this.value + Math.Max(step, (max - min) / 50); e.Handled = true; }
        };
        area.SizeChanged += (_, _) => Layout();
        area.GotKeyboardFocus += (_, _) => thumb.StrokeThickness = 4;
        area.LostKeyboardFocus += (_, _) => thumb.StrokeThickness = 2;
        Value = value;
    }

    void FromMouse(double x) => Value = min + Math.Clamp((x - 7) / Math.Max(1, area.ActualWidth - 14), 0, 1) * (max - min);

    public double Value
    {
        get => value;
        set
        {
            var v = Math.Clamp(Math.Round(value / step) * step, min, max);
            bool changed = Math.Abs(v - this.value) > 1e-9;
            this.value = v;
            valueText.Text = format(v);
            Layout();
            if (changed) Changed?.Invoke(v);
        }
    }

    void Layout()
    {
        var w = Math.Max(0, area.ActualWidth - 14);
        var f = (value - min) / (max - min);
        fill.Width = Math.Max(0, w * f + 7);
        thumb.Margin = new Thickness(w * f, 0, 0, 0);
    }
}

/// Drop-down select built from a button and a popup list.
sealed class Select : Border
{
    readonly TextBlock current = Ui.Text("", 13);
    readonly Popup popup = new() { StaysOpen = false, AllowsTransparency = true, Placement = PlacementMode.Bottom, PopupAnimation = PopupAnimation.Fade };
    readonly StackPanel list = new();
    List<(string Value, string Label)> items = [];
    string? selected;
    public event Action<string?>? Changed;

    public Select(IEnumerable<(string Value, string Label)> options, string? value)
    {
        Height = 36;
        CornerRadius = new CornerRadius(10);
        BorderThickness = new Thickness(1);
        Padding = new Thickness(12, 0, 10, 0);
        Cursor = Cursors.Hand;
        Focusable = true;
        FocusVisualStyle = null;
        this.Res(BackgroundProperty, "Bg2").Res(BorderBrushProperty, "BorderStrong");
        var chevron = new System.Windows.Shapes.Path { Data = Geometry.Parse("M0 0 L5 5 L10 0"), StrokeThickness = 1.6, Width = 10, Height = 6, Stretch = Stretch.Uniform };
        chevron.SetResourceReference(Shape.StrokeProperty, "Text2");
        var dp = new DockPanel();
        DockPanel.SetDock(chevron, Dock.Right);
        dp.Children.Add(chevron);
        current.VerticalAlignment = VerticalAlignment.Center;
        dp.Children.Add(current);
        Child = dp;
        var host = Ui.Card(new ScrollViewer { Content = list, MaxHeight = 320, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }, 6, 12);
        host.Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 24, ShadowDepth = 6, Opacity = 0.35, Color = Colors.Black };
        host.Margin = new Thickness(0, 6, 12, 12);
        popup.Child = host;
        popup.PlacementTarget = this;
        MouseLeftButtonUp += (_, _) => Open();
        KeyDown += (_, e) =>
        {
            if (e.Key is Key.Enter or Key.Space or Key.F4) { Open(); e.Handled = true; }
            if (e.Key is Key.Down or Key.Up && items.Count > 0)
            {
                int i = Math.Max(0, items.FindIndex(x => x.Value == selected));
                i = Math.Clamp(i + (e.Key == Key.Down ? 1 : -1), 0, items.Count - 1);
                Choose(items[i].Value);
                e.Handled = true;
            }
        };
        GotKeyboardFocus += (_, _) => SetResourceReference(BorderBrushProperty, "Accent");
        LostKeyboardFocus += (_, _) => SetResourceReference(BorderBrushProperty, "BorderStrong");
        SetOptions(options, value);
    }

    public string? Value => selected;

    public void SetOptions(IEnumerable<(string Value, string Label)> options, string? value)
    {
        items = options.ToList();
        selected = value;
        current.Text = items.FirstOrDefault(i => i.Value == value).Label ?? items.FirstOrDefault().Label ?? "";
    }

    void Open()
    {
        list.Children.Clear();
        list.MinWidth = ActualWidth;
        foreach (var (v, l) in items)
        {
            var row = new Border { Padding = new Thickness(10, 8, 10, 8), CornerRadius = new CornerRadius(8), Cursor = Cursors.Hand, Background = Brushes.Transparent };
            var t = Ui.Text(l, 13, v == selected ? "Text" : "Text2", v == selected ? FontWeights.Medium : FontWeights.Normal);
            row.Child = t;
            row.MouseEnter += (_, _) => row.SetResourceReference(BackgroundProperty, "SurfaceHover");
            row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
            row.MouseLeftButtonUp += (_, _) => { Choose(v); popup.IsOpen = false; };
            list.Children.Add(row);
        }
        popup.IsOpen = true;
    }

    void Choose(string v)
    {
        selected = v;
        current.Text = items.First(i => i.Value == v).Label;
        Changed?.Invoke(v);
    }
}

/// Horizontal level meter (dBFS scale), redrawn from a timer.
sealed class Meter : Border
{
    readonly Border bar = new() { HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(3) };
    public Meter(string color = "Accent2")
    {
        Height = 6; CornerRadius = new CornerRadius(3);
        this.Res(BackgroundProperty, "Bg2");
        bar.SetResourceReference(Border.BackgroundProperty, color);
        Child = bar;
    }

    public void Set(double rms)
    {
        var db = rms > 1e-6 ? 20 * Math.Log10(rms) : -90;
        var f = Math.Clamp((db + 60) / 60, 0, 1);
        bar.Width = Math.Max(0, ActualWidth * f);
    }
}

/// Rolling waveform / level history (used for live audio and sparklines).
sealed class Waveform : FrameworkElement
{
    readonly Queue<double> values = new();
    readonly int capacity;
    readonly string color;
    public bool Mirror { get; set; } = true;
    public Waveform(int capacity = 120, string color = "Accent2") { this.capacity = capacity; this.color = color; Theme.Changed += InvalidateVisual; }

    public void Push(double v)
    {
        values.Enqueue(v);
        while (values.Count > capacity) values.Dequeue();
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth; var h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        var brush = new SolidColorBrush(Theme.C(color)); brush.Freeze();
        var dim = new SolidColorBrush(Color.FromArgb(70, Theme.C(color).R, Theme.C(color).G, Theme.C(color).B)); dim.Freeze();
        double step = w / capacity;
        int i = capacity - values.Count;
        foreach (var v in values)
        {
            double db = v > 1e-6 ? 20 * Math.Log10(v) : -90;
            double f = Mirror ? Math.Clamp((db + 55) / 50, 0.02, 1) : Math.Clamp(v, 0, 1);
            double bh = Math.Max(2, f * (Mirror ? h : h));
            var x = i * step;
            var rect = Mirror ? new Rect(x, (h - bh) / 2, Math.Max(1, step * 0.55), bh) : new Rect(x, h - bh, Math.Max(1, step * 0.7), bh);
            dc.DrawRoundedRectangle(f > 0.05 ? brush : dim, null, rect, 1, 1);
            i++;
        }
    }
}
