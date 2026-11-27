using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shell;
using System.Windows.Threading;
using Cicada.Realtime;
using S = Cicada.Realtime.Strings;

namespace Cicada.App;

sealed class MainWindow : Window
{
    readonly Services svc;
    readonly Grid content = new();
    readonly Dictionary<string, Func<FrameworkElement>> pages;
    readonly Dictionary<string, NavItem> nav = [];
    readonly Border statusPill = new();
    readonly TextBlock statusText = Ui.Text("", 12, "Text2");
    readonly System.Windows.Shapes.Ellipse statusDot = Ui.Dot("Text3", 7);
    string currentPage = "";
    public readonly DispatcherTimer Ticker = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(50) };

    public MainWindow(Services svc)
    {
        this.svc = svc;
        Title = "Cicada";
        // Fit the screen it opens on: 1280x820 preferred, never larger than 94 % of the work area.
        var work = SystemParameters.WorkArea;
        Width = Math.Min(1280, work.Width * 0.94); Height = Math.Min(820, work.Height * 0.94);
        MinWidth = Math.Min(860, work.Width); MinHeight = Math.Min(600, work.Height);
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = work.Left + (work.Width - Width) / 2; Top = work.Top + (work.Height - Height) / 2;
        FontFamily = Theme.Sans;
        UseLayoutRounding = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        this.SetResourceReference(BackgroundProperty, "Bg");
        Icon = System.Windows.Media.Imaging.BitmapFrame.Create(new Uri("pack://application:,,,/Assets/cicada.ico"));
        WindowChrome.SetWindowChrome(this, new WindowChrome { CaptionHeight = 44, ResizeBorderThickness = new Thickness(6), GlassFrameThickness = new Thickness(0), CornerRadius = new CornerRadius(0), UseAeroCaptionButtons = false });
        SourceInitialized += (_, _) => Win32.DarkChrome(new WindowInteropHelper(this).Handle, Theme.IsDark);
        Theme.Changed += () => { if (IsLoaded) Win32.DarkChrome(new WindowInteropHelper(this).Handle, Theme.IsDark); };

        pages = new()
        {
            ["dashboard"] = () => new DashboardPage(svc, this),
            ["voice"] = () => new VoiceStudioPage(svc),
            ["devices"] = () => new DevicesPage(svc, this),
            ["models"] = () => new ModelsPage(svc),
            ["performance"] = () => new PerformancePage(svc, this),
            ["settings"] = () => new SettingsPage(svc, this),
            ["diagnostics"] = () => new DiagnosticsPage(svc),
        };

        var root = new Grid();
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(236) });
        root.ColumnDefinitions.Add(new ColumnDefinition());
        root.Children.Add(Sidebar());
        var right = new Grid();
        right.RowDefinitions.Add(new RowDefinition { Height = new GridLength(44) });
        right.RowDefinitions.Add(new RowDefinition());
        right.Children.Add(TitleBar());
        Grid.SetRow(content, 1);
        content.Margin = new Thickness(28, 4, 28, 24);
        right.Children.Add(content);
        Grid.SetColumn(right, 1);
        root.Children.Add(right);
        Content = root;

        svc.Controller.Changed += () => Dispatcher.BeginInvoke(UpdateStatus);
        Ticker.Start();
        KeyDown += OnKey;
        Loaded += (_, _) =>
        {
            Navigate("dashboard");
            UpdateStatus();
            if (!svc.Config.SetupCompleted) Dispatcher.BeginInvoke(() => new SetupWizard(svc, startAt: svc.Provisioner.Check(svc.Config.Mode).Ready ? 3 : 0) { Owner = this }.ShowDialog(), DispatcherPriority.Background);
        };
        Closing += (_, e) =>
        {
            if (svc.Controller.State is TranslatorState.Active or TranslatorState.Starting) Log.Write("closing while active: stopping");
        };
    }

    void OnKey(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            var keys = new[] { "dashboard", "voice", "devices", "models", "performance", "settings", "diagnostics" };
            int i = e.Key - Key.D1;
            if (i >= 0 && i < keys.Length) { Navigate(keys[i]); e.Handled = true; }
        }
    }

    FrameworkElement Sidebar()
    {
        var side = new Border { BorderThickness = new Thickness(0, 0, 1, 0) };
        side.SetResourceReference(Border.BackgroundProperty, "Bg2");
        side.SetResourceReference(Border.BorderBrushProperty, "Border");
        var dock = new DockPanel { Margin = new Thickness(14, 16, 14, 16) };
        // Brand: a small orb mark + wordmark.
        var mark = new Border { Width = 28, Height = 28, CornerRadius = new CornerRadius(14), Margin = new Thickness(0, 0, 10, 0) };
        mark.Background = new RadialGradientBrush(Color.FromRgb(0xC4, 0xB5, 0xFD), Color.FromRgb(0x6D, 0x28, 0xD9)) { GradientOrigin = new Point(0.35, 0.3) };
        var brand = Ui.Row(0, mark, Ui.Col(0, Ui.Text("Cicada", 15, "Text", FontWeights.SemiBold), Ui.Text("Realtime Translator", 11, "Text3")));
        brand.Margin = new Thickness(6, 4, 0, 22);
        DockPanel.SetDock(brand, Dock.Top);
        dock.Children.Add(brand);

        statusPill.Child = Ui.Row(8, statusDot, statusText);
        statusPill.Padding = new Thickness(12, 9, 12, 9);
        statusPill.CornerRadius = new CornerRadius(10);
        statusPill.BorderThickness = new Thickness(1);
        statusPill.SetResourceReference(Border.BackgroundProperty, "Surface");
        statusPill.SetResourceReference(Border.BorderBrushProperty, "Border");
        var privacy = Ui.Row(6, Ui.Icon("lock", 12, "Text3"), Ui.Text(svc.Config.UiLanguage == "ru" ? "Локально · без облака" : "Local · no cloud", 11, "Text3"));
        privacy.Margin = new Thickness(6, 10, 0, 0);
        var bottom = Ui.Col(0, statusPill, privacy);
        DockPanel.SetDock(bottom, Dock.Bottom);
        dock.Children.Add(bottom);

        var list = new StackPanel();
        foreach (var (key, icon) in new[] { ("dashboard", "dashboard"), ("voice", "voice"), ("devices", "devices"), ("models", "models"), ("performance", "performance"), ("settings", "settings"), ("diagnostics", "diagnostics") })
        {
            var item = new NavItem(S.T("nav." + key), icon);
            item.Click += () => Navigate(key);
            nav[key] = item;
            list.Children.Add(item);
        }
        dock.Children.Add(list);
        side.Child = dock;
        return side;
    }

    FrameworkElement TitleBar()
    {
        var bar = new DockPanel { LastChildFill = false };
        var buttons = Ui.Row(2,
            Caption("minimize", () => WindowState = WindowState.Minimized),
            Caption("maximize", () => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized),
            Caption("close", Close, danger: true));
        DockPanel.SetDock(buttons, Dock.Right);
        bar.Children.Add(buttons);
        return bar;
    }

    static Border Caption(string icon, Action click, bool danger = false)
    {
        var b = new Border { Width = 46, Height = 44, Background = Brushes.Transparent, Child = Ui.Icon(icon, 12, "Text2") };
        WindowChrome.SetIsHitTestVisibleInChrome(b, true);
        b.MouseEnter += (_, _) => b.SetResourceReference(Border.BackgroundProperty, danger ? "Err" : "SurfaceHover");
        b.MouseLeave += (_, _) => b.Background = Brushes.Transparent;
        b.MouseLeftButtonUp += (_, _) => click();
        return b;
    }

    public void Navigate(string key)
    {
        if (key == currentPage) return;
        currentPage = key;
        foreach (var (k, n) in nav) n.Active = k == key;
        var page = pages[key]();
        var old = content.Children.Cast<UIElement>().ToList();
        foreach (var o in old) { if (o is IDisposable d) d.Dispose(); content.Children.Remove(o); }
        page.Opacity = 0;
        var tt = new TranslateTransform(0, Theme.ReducedMotion ? 0 : 8);
        page.RenderTransform = tt;
        content.Children.Add(page);
        Ui.Fade(page, 1, Theme.Normal);
        tt.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, Theme.Normal) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }

    public void Rebuild()
    {
        var k = currentPage; currentPage = "";
        foreach (var (key, n) in nav) n.SetLabel(S.T("nav." + key));
        Navigate(k);
        UpdateStatus();
    }

    void UpdateStatus()
    {
        var st = svc.Controller.State;
        statusText.Text = S.T(st switch
        {
            TranslatorState.Active => "state.active", TranslatorState.Starting => "state.starting", TranslatorState.Stopping => "state.stopping",
            TranslatorState.Error => "state.error", _ => "state.idle",
        }) + " · " + S.T("mode." + Modes.Wire(svc.Config.Mode));
        statusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, st switch
        {
            TranslatorState.Active => "Ok", TranslatorState.Starting or TranslatorState.Stopping => "Warn", TranslatorState.Error => "Err", _ => "Text3",
        });
    }
}

sealed class NavItem : Border
{
    readonly TextBlock label;
    readonly System.Windows.Shapes.Path icon;
    readonly Border indicator = new() { Width = 3, CornerRadius = new CornerRadius(2), Margin = new Thickness(0, 8, 10, 8), Opacity = 0 };
    bool active, hover;
    public event Action? Click;

    public NavItem(string text, string iconName)
    {
        Height = 38; CornerRadius = new CornerRadius(9); Margin = new Thickness(0, 1, 0, 1); Cursor = Cursors.Hand; Focusable = true; FocusVisualStyle = null;
        indicator.SetResourceReference(BackgroundProperty, "Accent");
        icon = Ui.Icon(iconName, 16, "Text2");
        label = Ui.Text(text, 13, "Text2", FontWeights.Medium);
        label.VerticalAlignment = VerticalAlignment.Center;
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(indicator);
        icon.Margin = new Thickness(0, 0, 12, 0);
        row.Children.Add(icon);
        row.Children.Add(label);
        Child = row;
        System.Windows.Automation.AutomationProperties.SetName(this, text);
        MouseEnter += (_, _) => { hover = true; Paint(); };
        MouseLeave += (_, _) => { hover = false; Paint(); };
        MouseLeftButtonUp += (_, _) => Click?.Invoke();
        KeyDown += (_, e) => { if (e.Key is Key.Enter or Key.Space) { Click?.Invoke(); e.Handled = true; } };
        GotKeyboardFocus += (_, _) => Paint();
        LostKeyboardFocus += (_, _) => Paint();
        Paint();
    }

    public void SetLabel(string t) => label.Text = t;
    public bool Active { get => active; set { active = value; Paint(); } }

    void Paint()
    {
        if (active) SetResourceReference(BackgroundProperty, "Surface");
        else if (hover || IsKeyboardFocused) SetResourceReference(BackgroundProperty, "SurfaceHover");
        else Background = Brushes.Transparent;
        label.SetResourceReference(TextBlock.ForegroundProperty, active ? "Text" : "Text2");
        icon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, active ? "Accent" : "Text2");
        Ui.Fade(indicator, active ? 1 : 0, Theme.Fast);
    }
}

/// Dashboard: the orb, the one button, both pipelines and the vital numbers.
sealed class DashboardPage : Grid, IDisposable
{
    readonly Services svc;
    readonly MainWindow win;
    readonly Orb orb = new() { Width = 300, Height = 300 };
    readonly TextBlock orbLabel = Ui.Text("", 13, "Text2", FontWeights.Medium);
    readonly Btn button;
    readonly StackPanel steps = new();
    readonly Border stepsCard;
    readonly Border banner = new() { Visibility = Visibility.Collapsed, CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 10, 14, 10), BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 0, 14) };
    readonly TextBlock bannerText = Ui.Text("", 13, "Text", wrap: TextWrapping.Wrap);
    readonly PipelinePanel outgoing, incoming;
    readonly TextBlock latencyChip = Ui.Text("—", 12, "Text", mono: true);
    readonly TextBlock langChip = Ui.Text("", 12, "Text");
    readonly HardwareStrip hw;
    DateTime lastTranslation, lastAudioOut, lastAudioIn;

    public DashboardPage(Services svc, MainWindow win)
    {
        this.svc = svc; this.win = win;
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition());
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Header
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var chips = Ui.Row(8,
            Ui.Chip(Ui.Row(6, Ui.Icon("swap", 12, "Text2"), langChip)),
            Ui.Chip(Ui.Row(6, Ui.Text(S.T("latency"), 12, "Text3"), latencyChip)));
        chips.VerticalAlignment = VerticalAlignment.Top;
        foreach (var c in chips.Children.OfType<FrameworkElement>()) c.VerticalAlignment = VerticalAlignment.Top;
        DockPanel.SetDock(chips, Dock.Right);
        head.Children.Add(chips);
        head.Children.Add(Ui.Col(2, Ui.Text(S.T("nav.dashboard"), 22, "Text", FontWeights.SemiBold), Ui.Text(S.T("app.tagline"), 13, "Text3")));
        Children.Add(head);

        banner.Child = Ui.Row(10, Ui.Icon("alert", 16, "Warn"), bannerText);
        SetRow(banner, 1);
        Children.Add(banner);

        // Center: orb + button + steps | pipelines
        // Responsive: wide windows put the orb between the two pipelines; narrow ones put it on top
        // with both pipelines side by side underneath.
        var mid = new Grid();
        outgoing = new PipelinePanel("out", S.T("panel.outgoing"));
        incoming = new PipelinePanel("in", S.T("panel.incoming"));
        button = new Btn(S.T("btn.start"), "primary", "play", 56) { MinWidth = 280, HorizontalAlignment = HorizontalAlignment.Center };
        button.Click += Toggle;
        System.Windows.Automation.AutomationProperties.SetName(button, "Start or stop translation");
        stepsCard = Ui.Card(Ui.Scroll(steps), 14, 12);
        stepsCard.MaxHeight = 220;
        stepsCard.Margin = new Thickness(20, 18, 20, 0);
        stepsCard.Visibility = Visibility.Collapsed;
        orbLabel.HorizontalAlignment = HorizontalAlignment.Center;
        var center = Ui.Col(0, orb, orbLabel, button, stepsCard);
        orbLabel.Margin = new Thickness(0, -6, 0, 18);
        center.HorizontalAlignment = HorizontalAlignment.Center;
        center.VerticalAlignment = VerticalAlignment.Center;
        mid.Children.Add(outgoing);
        mid.Children.Add(incoming);
        mid.Children.Add(center);
        bool? wide = null;
        void Layout(double width)
        {
            bool w = width >= 1080;
            if (wide == w) return;
            wide = w;
            mid.ColumnDefinitions.Clear(); mid.RowDefinitions.Clear();
            if (w)
            {
                mid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                mid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(380) });
                mid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                Place(outgoing, 0, 0); Place(center, 0, 1); Place(incoming, 0, 2);
                SetColumnSpan(center, 1);
                orb.Width = orb.Height = 300;
                outgoing.Margin = new Thickness(0, 10, 0, 10); incoming.Margin = new Thickness(0, 10, 0, 10);
            }
            else
            {
                mid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                mid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                mid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                mid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                Place(center, 0, 0); SetColumnSpan(center, 2);
                Place(outgoing, 1, 0); Place(incoming, 1, 1);
                orb.Width = orb.Height = 210;
                outgoing.Margin = new Thickness(0, 10, 7, 0); incoming.Margin = new Thickness(7, 10, 0, 0);
            }
        }
        static void Place(UIElement e, int row, int col) { SetRow(e, row); SetColumn(e, col); }
        SizeChanged += (_, e) => Layout(e.NewSize.Width);
        SetRow(mid, 2);
        Children.Add(mid);

        hw = new HardwareStrip(svc);
        hw.Margin = new Thickness(0, 14, 0, 0);
        SetRow(hw, 3);
        Children.Add(hw);

        svc.Controller.Changed += OnChanged;
        svc.Controller.Subtitle += OnSubtitle;
        svc.Controller.EngineEvent += OnEngineEvent;
        win.Ticker.Tick += OnTick;
        Refresh();
    }

    async void Toggle()
    {
        var c = svc.Controller;
        if (c.State is TranslatorState.Active or TranslatorState.Starting) await c.Stop();
        else if (c.State != TranslatorState.Stopping)
        {
            outgoing.Clear(); incoming.Clear();
            await c.Start();
        }
    }

    void OnChanged() => Dispatcher.BeginInvoke(Refresh);

    void OnSubtitle(SubtitleEvent s) => Dispatcher.BeginInvoke(() =>
    {
        (s.Direction == "out" ? outgoing : incoming).Apply(s);
        if (s.Kind == "translation") lastTranslation = DateTime.UtcNow;
    });

    void OnEngineEvent(string dir, JsonObject e)
    {
        var t = e["type"]?.ToString();
        if (t == "audio_start") Dispatcher.BeginInvoke(() =>
        {
            if (dir == "out") lastAudioOut = DateTime.UtcNow; else lastAudioIn = DateTime.UtcNow;
            (dir == "out" ? outgoing : incoming).Latency(e["latency_ms"]?.GetValue<int>());
        });
        if (t == "voice") Dispatcher.BeginInvoke(() => (dir == "out" ? outgoing : incoming).Voice(S.T("settings.clone_remote")));
    }

    void Refresh()
    {
        var c = svc.Controller;
        var cfg = svc.Config;
        langChip.Text = $"{cfg.MyLanguage.ToUpperInvariant()} → {cfg.TheirLanguage.ToUpperInvariant()}  ·  {cfg.TheirLanguage.ToUpperInvariant()} → {cfg.MyLanguage.ToUpperInvariant()}";
        button.Text = S.T(c.State switch
        {
            TranslatorState.Active => "btn.stop", TranslatorState.Starting => "btn.starting", TranslatorState.Stopping => "btn.stopping", _ => "btn.start",
        });
        button.Enabled = c.State != TranslatorState.Stopping;
        stepsCard.Visibility = c.State is TranslatorState.Starting or TranslatorState.Error ? Visibility.Visible : Visibility.Collapsed;
        steps.Children.Clear();
        foreach (var s in c.Steps)
        {
            var (icon, color) = s.Status switch
            {
                StepStatus.Done => ("check", "Ok"), StepStatus.Warning => ("alert", "Warn"), StepStatus.Failed => ("close", "Err"),
                StepStatus.Running => ("arrow", "Accent2"), _ => ("minimize", "Text3"),
            };
            var row = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };
            var ic = Ui.Icon(icon, 12, color);
            ic.Margin = new Thickness(0, 0, 10, 0);
            DockPanel.SetDock(ic, Dock.Left);
            row.Children.Add(ic);
            if (s.Elapsed > TimeSpan.Zero)
            {
                var ms = Ui.Text($"{s.Elapsed.TotalSeconds:F1}s", 11, "Text3", mono: true);
                DockPanel.SetDock(ms, Dock.Right);
                row.Children.Add(ms);
            }
            row.Children.Add(Ui.Col(0, Ui.Text(S.T(s.Key), 12, s.Status == StepStatus.Pending ? "Text3" : "Text"),
                s.Detail.Length > 0 && s.Status is StepStatus.Running or StepStatus.Failed or StepStatus.Warning ? Ui.Text(s.Detail, 11, "Text3", wrap: TextWrapping.Wrap) : new Border()));
            steps.Children.Add(row);
        }
        var msg = c.Error ?? c.Warning ?? svc.Config.LoadProblem;
        banner.Visibility = msg is null ? Visibility.Collapsed : Visibility.Visible;
        bannerText.Text = msg ?? "";
        banner.SetResourceReference(Border.BackgroundProperty, c.Error is not null ? "ErrSoft" : "WarnSoft");
        banner.SetResourceReference(Border.BorderBrushProperty, c.Error is not null ? "Err" : "Warn");
        outgoing.SetActive(c.State == TranslatorState.Active, cfg.MyVoiceProfile ?? (cfg.UiLanguage == "ru" ? "авто-клон" : "auto clone"));
        incoming.SetActive(c.State == TranslatorState.Active, cfg.CloneRemoteVoice ? (cfg.UiLanguage == "ru" ? "голос собеседника" : "their voice") : "Windows");
        var e2e = c.LastMetrics?["latency"]?["e2e_first_audio"]?["median_ms"];
        latencyChip.Text = e2e is null ? S.T("latency.none") : $"{e2e.GetValue<double>():F0} ms";
    }

    void OnTick(object? s, EventArgs e)
    {
        var c = svc.Controller;
        var now = DateTime.UtcNow;
        orb.InputLevel = Math.Max(c.MicLevel, c.RemoteLevel);
        orb.OutputLevel = Math.Max(c.OutgoingAudio.IsPlaying ? 0.08 : 0, c.IncomingAudio.IsPlaying ? 0.08 : 0);
        orb.State = c.State switch
        {
            TranslatorState.Starting => OrbState.Loading,
            TranslatorState.Error => OrbState.Error,
            TranslatorState.Active when c.OutgoingAudio.IsPlaying || c.IncomingAudio.IsPlaying => OrbState.Speaking,
            TranslatorState.Active when (now - lastTranslation).TotalSeconds < 0.8 => OrbState.Translating,
            TranslatorState.Active when Math.Max(c.MicLevel, c.RemoteLevel) > 0.01 => OrbState.Listening,
            TranslatorState.Active => OrbState.Active,
            _ => OrbState.Idle,
        };
        orb.Progress = c.Steps.Count(x => x.Status is StepStatus.Done or StepStatus.Warning) / (double)c.Steps.Count;
        orbLabel.Text = orb.State switch
        {
            OrbState.Listening => S.T("orb.listening"), OrbState.Translating => S.T("orb.translating"), OrbState.Speaking => S.T("orb.speaking"),
            OrbState.Loading => $"{S.T("state.starting")} · {orb.Progress * 100:F0}%", OrbState.Active => S.T("state.active"),
            OrbState.Error => S.T("state.error"), _ => S.T("state.idle"),
        };
        outgoing.Level(c.MicLevel, c.OutgoingAudio.IsPlaying);
        incoming.Level(c.RemoteLevel, c.IncomingAudio.IsPlaying);
    }

    public void Dispose()
    {
        svc.Controller.Changed -= OnChanged;
        svc.Controller.Subtitle -= OnSubtitle;
        svc.Controller.EngineEvent -= OnEngineEvent;
        win.Ticker.Tick -= OnTick;
        hw.Dispose();
    }
}

/// One direction: header, live waveform, original subtitle (partial in grey), translation.
sealed class PipelinePanel : Border
{
    readonly string dir;
    readonly Waveform wave;
    readonly TextBlock original = Ui.Text("", 15, "Text2", wrap: TextWrapping.Wrap);
    readonly TextBlock partial = Ui.Text("", 15, "Text3", wrap: TextWrapping.Wrap);
    readonly TextBlock translated = Ui.Text("", 18, "Text", FontWeights.Medium, wrap: TextWrapping.Wrap);
    readonly TextBlock uncertain = Ui.Text("", 11, "Warn");
    readonly TextBlock latency = Ui.Text("—", 11, "Text3", mono: true);
    readonly TextBlock voice = Ui.Text("", 11, "Text3");
    readonly System.Windows.Shapes.Ellipse dot = Ui.Dot("Text3", 7);
    readonly List<string> origLines = [], trLines = [];

    public PipelinePanel(string dir, string title)
    {
        this.dir = dir;
        wave = new Waveform(90, dir == "out" ? "Accent" : "Accent2") { Height = 44, Margin = new Thickness(0, 12, 0, 12) };
        var head = new DockPanel();
        DockPanel.SetDock(latency, Dock.Right);
        head.Children.Add(latency);
        head.Children.Add(Ui.Row(8, dot, Ui.Text(title, 13, "Text", FontWeights.SemiBold)));
        var originalBlock = new StackPanel();
        originalBlock.Children.Add(original);
        originalBlock.Children.Add(partial);
        var body = Ui.Col(0,
            head, voice, wave,
            Ui.Text(S.T("panel.original").ToUpperInvariant(), 10, "Text3", FontWeights.SemiBold), originalBlock, uncertain,
            Ui.Divider(),
            Ui.Text(S.T("panel.translated").ToUpperInvariant(), 10, "Text3", FontWeights.SemiBold), translated);
        voice.Margin = new Thickness(15, 2, 0, 0);
        originalBlock.Margin = new Thickness(0, 6, 0, 4);
        translated.Margin = new Thickness(0, 6, 0, 0);
        var card = Ui.Card(Ui.Scroll(body), 18, 16);
        Child = card;
        Margin = new Thickness(0, 10, 0, 10);
        Clear();
    }

    public void Clear()
    {
        origLines.Clear(); trLines.Clear();
        original.Text = ""; partial.Text = S.T("panel.waiting"); translated.Text = ""; uncertain.Text = "";
    }

    public void SetActive(bool on, string voiceName)
    {
        dot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, on ? "Ok" : "Text3");
        voice.Text = voiceName;
    }

    public void Voice(string text) => voice.Text = text;

    public void Latency(int? ms) => latency.Text = ms is null ? "—" : $"{ms} ms";

    public void Level(double rms, bool speaking) => wave.Push(speaking ? Math.Max(rms, 0.05) : rms);

    public void Apply(SubtitleEvent s)
    {
        switch (s.Kind)
        {
            case "partial": partial.Text = s.Text.Length > 0 ? s.Text : ""; break;
            case "source":
                origLines.Add(s.Text);
                while (origLines.Count > 4) origLines.RemoveAt(0);
                original.Text = string.Join(" ", origLines);
                partial.Text = "";
                uncertain.Text = s.Uncertain.Count > 0 ? "⚠ " + S.T("panel.uncertain") + ": " + string.Join(", ", s.Uncertain) : "";
                break;
            case "translation":
                trLines.Add(s.Ok ? s.Text : $"[{s.Text}]");
                while (trLines.Count > 4) trLines.RemoveAt(0);
                translated.Text = string.Join(" ", trLines);
                break;
        }
    }
}

/// Compact live hardware readings from the engine (nvidia-smi/NVML, psutil): real values or "—".
sealed class HardwareStrip : Border, IDisposable
{
    readonly Services svc;
    readonly TextBlock gpu = V(), vram = V(), temp = V(), cpu = V(), ram = V(), queues = V();
    static TextBlock V() => Ui.Text("—", 12, "Text", mono: true);

    public HardwareStrip(Services svc)
    {
        this.svc = svc;
        var row = new UniformGrid6(Item("hw.gpu", gpu), Item("hw.vram", vram), Item("hw.temp", temp), Item("hw.cpu", cpu), Item("hw.ram", ram), Item("perf.queue", queues));
        Child = Ui.Card(row, 12, 12);
        svc.Controller.Changed += Update;
    }

    static FrameworkElement Item(string key, TextBlock value) => Ui.Col(2, Ui.Text(S.T(key), 11, "Text3"), value);

    void Update() => Dispatcher.BeginInvoke(() =>
    {
        var t = svc.Controller.LastMetrics?["telemetry"];
        var g = t?["gpu"];
        gpu.Text = g?["gpu_util"] is { } u ? $"{u.GetValue<double>():F0}%" : "—";
        vram.Text = g?["vram_used_mb"] is { } vu ? $"{vu.GetValue<double>() / 1024:F1}/{g!["vram_total_mb"]!.GetValue<double>() / 1024:F1} GB" : "—";
        temp.Text = g?["gpu_temp_c"] is { } tc ? $"{tc.GetValue<double>():F0}°C" : "—";
        cpu.Text = t?["cpu_percent"] is { } c ? $"{c.GetValue<double>():F0}%" : "—";
        ram.Text = t?["ram_used_mb"] is { } r ? $"{r.GetValue<double>() / 1024:F1}/{t!["ram_total_mb"]!.GetValue<double>() / 1024:F0} GB" : "—";
        var q = t?["queues"] as JsonObject;
        queues.Text = q is null || q.Count == 0 ? "—" : string.Join(" ", q.Select(kv => $"{kv.Key[0]}{kv.Value}"));
    });

    public void Dispose() => svc.Controller.Changed -= Update;
}

sealed class UniformGrid6 : System.Windows.Controls.Primitives.UniformGrid
{
    public UniformGrid6(params UIElement[] items) { Rows = 1; foreach (var i in items) Children.Add(i); }
}
