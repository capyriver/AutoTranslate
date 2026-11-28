using System.Diagnostics;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shell;
using Cicada.Realtime;
using S = Cicada.Realtime.Strings;

namespace Cicada.App;

/// First run: choose CPU or GPU (each card lists exactly what will be downloaded and how much it
/// weighs), then a download screen with real progress: downloaded / total, remaining, speed, time
/// left, current file, every component's state, pause and cancel. Opens Cicada when done.
sealed class InstallWindow : Window
{
    readonly Services svc;
    readonly bool preview;
    readonly Grid stage = new();
    readonly Manifest? manifest;
    readonly string? offline;
    string? gpuName;
    double gpuVramMb;
    CancellationTokenSource? cts;
    bool done;
    public event Action<bool>? Finished;

    static string L(string ru, string en) => S.Language == "en" ? en : ru;

    public InstallWindow(Services svc, bool preview = false, bool previewProgress = false)
    {
        this.svc = svc;
        this.preview = preview;
        Title = "CapyTranslate";
        var work = SystemParameters.WorkArea;
        Width = Math.Min(980, work.Width * 0.94); Height = Math.Min(700, work.Height * 0.94);
        MinWidth = Math.Min(760, work.Width); MinHeight = Math.Min(560, work.Height);
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = work.Left + (work.Width - Width) / 2; Top = work.Top + (work.Height - Height) / 2;
        FontFamily = Theme.Sans;
        UseLayoutRounding = true;
        this.SetResourceReference(BackgroundProperty, "Bg");
        Icon = System.Windows.Media.Imaging.BitmapFrame.Create(new Uri("pack://application:,,,/Assets/capytranslate.ico"));
        WindowChrome.SetWindowChrome(this, new WindowChrome { CaptionHeight = 40, GlassFrameThickness = new Thickness(0), ResizeBorderThickness = new Thickness(5) });
        SourceInitialized += (_, _) => Win32.DarkChrome(new System.Windows.Interop.WindowInteropHelper(this).Handle, Theme.IsDark);

        offline = Provisioner.FindOfflinePackage(svc.ExeDir);
        var offManifest = offline is not null ? Path.Combine(offline, "manifest.json") : null;
        manifest = offManifest is not null && File.Exists(offManifest) ? Manifest.Parse(File.ReadAllText(offManifest)) : Services.EmbeddedManifest();

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(40) });
        root.RowDefinitions.Add(new RowDefinition());
        root.Children.Add(TitleBar());
        Grid.SetRow(stage, 1);
        stage.Margin = new Thickness(36, 0, 36, 28);
        root.Children.Add(stage);
        Content = root;
        Closing += (_, e) =>
        {
            cts?.Cancel();
            if (!done) Finished?.Invoke(false);
        };
        ShowChoice();
        _ = Task.Run(DetectGpu);
        // Already chose CPU/GPU earlier (an update added components): fetch only what's missing, no new choice.
        if (!preview && svc.Config.InstallProfile is { } chosen && manifest is not null)
            Loaded += (_, _) => Start(chosen, InstallProfiles.Select(manifest, chosen));
        if (preview && previewProgress && manifest is not null) Loaded += (_, _) => Start("gpu", InstallProfiles.Select(manifest, "gpu"));
    }

    FrameworkElement TitleBar()
    {
        var bar = new DockPanel { LastChildFill = false };
        var mark = Ui.Logo(22);
        mark.Margin = new Thickness(14, 0, 8, 0);
        mark.VerticalAlignment = VerticalAlignment.Center;
        var brand = Ui.Row(0, mark, Ui.Text("CapyTranslate", 13, "Text2", FontWeights.SemiBold));
        brand.VerticalAlignment = VerticalAlignment.Center;
        bar.Children.Add(brand);
        var close = new Border { Width = 46, Height = 40, Background = Brushes.Transparent, Child = Ui.Icon("close", 11, "Text2") };
        WindowChrome.SetIsHitTestVisibleInChrome(close, true);
        close.MouseEnter += (_, _) => close.SetResourceReference(Border.BackgroundProperty, "Err");
        close.MouseLeave += (_, _) => close.Background = Brushes.Transparent;
        close.MouseLeftButtonUp += (_, _) => Close();
        var lang = new Border { Height = 26, CornerRadius = new CornerRadius(13), Padding = new Thickness(10, 0, 10, 0), Margin = new Thickness(0, 7, 8, 7), Cursor = Cursors.Hand, BorderThickness = new Thickness(1) };
        lang.SetResourceReference(Border.BorderBrushProperty, "Border");
        lang.Child = Ui.Text(S.Language == "en" ? "Русский" : "English", 11, "Text2");
        ((TextBlock)lang.Child).VerticalAlignment = VerticalAlignment.Center;
        WindowChrome.SetIsHitTestVisibleInChrome(lang, true);
        lang.MouseLeftButtonUp += (_, _) =>
        {
            svc.Config.UiLanguage = S.Language == "en" ? "ru" : "en";
            S.Language = svc.Config.UiLanguage;
            svc.Save();
            ((TextBlock)lang.Child).Text = S.Language == "en" ? "Русский" : "English";
            if (cts is null) ShowChoice();
        };
        DockPanel.SetDock(close, Dock.Right); DockPanel.SetDock(lang, Dock.Right);
        bar.Children.Add(close);
        bar.Children.Add(lang);
        return bar;
    }

    void DetectGpu()
    {
        var r = SetupWizard.NvidiaSmi("name,memory.total");
        if (r is not null)
        {
            var p = r.Split(',').Select(x => x.Trim()).ToArray();
            gpuName = p[0];
            double.TryParse(p.ElementAtOrDefault(1), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out gpuVramMb);
        }
        Dispatcher.BeginInvoke(() => { if (cts is null && selection.Count == 0) ShowChoice(); });
    }

    // ------------------------------------------------------------------ choice
    void ShowChoice()
    {
        stage.Children.Clear();
        var head = Ui.Col(6,
            Ui.Text(L("Как будет работать CapyTranslate?", "How should CapyTranslate run?"), 26, "Text", FontWeights.SemiBold),
            Ui.Text(L("Выберите, на чём переводить. Ниже видно, что будет скачано и сколько это весит. Всё ставится один раз и работает без интернета.",
                      "Choose what runs the translation. Each card shows exactly what will be downloaded and its size. Installed once, then works offline."),
                    13, "Text2", wrap: TextWrapping.Wrap));
        head.Margin = new Thickness(0, 8, 0, 20);
        if (manifest is null)
        {
            stage.Children.Add(Ui.Col(0, head, Ui.Card(Ui.Text(L("В этой сборке нет списка компонентов (manifest.json). Соберите CapyTranslate через scripts/build-app.sh после packaging/build_package.py.",
                "This build has no component manifest. Build with scripts/build-app.sh after packaging/build_package.py."), 13, "Warn", wrap: TextWrapping.Wrap))));
            return;
        }
        bool hasGpu = gpuName is not null && gpuName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase);
        bool gpuFits = hasGpu && gpuVramMb >= 5800;
        var cpu = Card("cpu", "cpu", L("Процессор (CPU)", "Processor (CPU)"),
            L("Работает на любом ПК", "Works on any PC"),
            [L("Распознавание: Whisper small", "Recognition: Whisper small"),
             L("Перевод: OPUS-MT (быстрый, дословный)", "Translation: OPUS-MT (fast, literal)"),
             L("Голос: быстрое клонирование вашего голоса", "Voice: fast cloning of your voice"),
             L("Задержка: несколько секунд", "Latency: a few seconds")],
            recommended: !gpuFits, enabled: true);
        var gpuHw = hasGpu ? $"{gpuName} · {gpuVramMb / 1024:F0} GB" : L("Видеокарта NVIDIA не найдена", "No NVIDIA GPU found");
        var gpu = Card("gpu", "gpu", L("Видеокарта (GPU)", "Graphics card (GPU)"), gpuHw,
            [L("Распознавание: Whisper large-v3-turbo", "Recognition: Whisper large-v3-turbo"),
             L("Перевод: Qwen3-4B + OPUS-MT", "Translation: Qwen3-4B + OPUS-MT"),
             L("Голос: ваш и собеседника, быстрое клонирование + Qwen3-TTS", "Voice: yours and theirs, fast cloning + Qwen3-TTS"),
             L("Задержка: меньше секунды после паузы (зависит от видеокарты)", "Latency: under a second after a pause (depends on the GPU)")],
            recommended: gpuFits, enabled: hasGpu || preview);
        var cards = new Grid();
        cards.ColumnDefinitions.Add(new ColumnDefinition());
        cards.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
        cards.ColumnDefinitions.Add(new ColumnDefinition());
        cards.Children.Add(cpu);
        Grid.SetColumn(gpu, 2);
        cards.Children.Add(gpu);
        var note = Ui.Row(8, Ui.Icon("lock", 13, "Text3"),
            Ui.Text(offline is not null ? L("Найден офлайн-пакет рядом с CapyTranslate: интернет не нужен.", "Offline package found next to CapyTranslate: no internet needed.")
                                        : L("Файлы скачиваются с официальных источников и проверяются по SHA-256.", "Files come from official sources and are verified by SHA-256."), 12, "Text3"));
        note.Margin = new Thickness(0, 16, 0, 0);
        var page = new DockPanel();
        DockPanel.SetDock(head, Dock.Top); page.Children.Add(head);
        DockPanel.SetDock(note, Dock.Bottom); page.Children.Add(note);
        page.Children.Add(cards);
        Enter(page);
    }

    FrameworkElement Card(string profile, string icon, string title, string hardware, string[] bullets, bool recommended, bool enabled)
    {
        var comps = InstallProfiles.Select(manifest!, profile);
        long total = comps.Sum(c => c.Size);
        var rows = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
        foreach (var (key, bytes) in InstallProfiles.Summary(comps).OrderByDescending(r => r.Bytes))
        {
            var row = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };
            var size = Ui.Text(Size(bytes), 12, "Text2", mono: true);
            DockPanel.SetDock(size, Dock.Right);
            row.Children.Add(size);
            row.Children.Add(Ui.Text(ItemName(key), 12, "Text2"));
            rows.Children.Add(row);
        }
        var iconBox = new Border { Width = 44, Height = 44, CornerRadius = new CornerRadius(12), Child = Ui.Icon(icon == "gpu" ? "gpu" : "models", 22, profile == "gpu" ? "Accent" : "Accent2") };
        iconBox.SetResourceReference(Border.BackgroundProperty, profile == "gpu" ? "AccentSoft" : "Accent2Soft");
        var titleRow = new DockPanel();
        if (recommended)
        {
            var chip = Ui.Chip(Ui.Text(L("Рекомендуется", "Recommended"), 11, "Ok", FontWeights.Medium), "OkSoft", "Ok");
            chip.VerticalAlignment = VerticalAlignment.Top;
            DockPanel.SetDock(chip, Dock.Right);
            titleRow.Children.Add(chip);
        }
        titleRow.Children.Add(iconBox);
        var bulletPanel = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
        foreach (var b in bullets)
        {
            var r = Ui.Row(8, Ui.Icon("check", 12, "Ok"), Ui.Text(b, 12.5, "Text", wrap: TextWrapping.Wrap));
            r.Margin = new Thickness(0, 3, 0, 3);
            bulletPanel.Children.Add(r);
        }
        var totalRow = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
        var tsize = Ui.Text(Size(total), 22, "Text", FontWeights.SemiBold, mono: true);
        DockPanel.SetDock(tsize, Dock.Right);
        totalRow.Children.Add(tsize);
        var tl = Ui.Text(L("Всего к загрузке", "Total download"), 13, "Text2");
        tl.VerticalAlignment = VerticalAlignment.Center;
        totalRow.Children.Add(tl);
        var choose = new Btn(L("Выбрать", "Choose"), profile == "gpu" ? "primary" : "secondary", "arrow", 44) { HorizontalAlignment = HorizontalAlignment.Stretch };
        choose.Enabled = enabled;
        choose.Click += () => { if (enabled) Start(profile, comps); };
        var top = Ui.Col(8, titleRow,
            Ui.Text(title, 18, "Text", FontWeights.SemiBold),
            Ui.Text(hardware, 12, enabled ? "Text3" : "Warn"),
            bulletPanel);
        var bottom = Ui.Col(6, Ui.Divider(), Ui.Text(L("БУДЕТ СКАЧАНО", "WILL BE DOWNLOADED"), 10, "Text3", FontWeights.SemiBold), rows, Ui.Divider(), totalRow, choose);
        var dock = new DockPanel();
        DockPanel.SetDock(top, Dock.Top); dock.Children.Add(top);
        DockPanel.SetDock(bottom, Dock.Bottom); dock.Children.Add(bottom);
        dock.Children.Add(new Border());
        var card = Ui.Card(dock, 22, 18);
        if (recommended) { card.SetResourceReference(Border.BorderBrushProperty, profile == "gpu" ? "Accent" : "Accent2"); card.BorderThickness = new Thickness(1.5); }
        if (!enabled) card.Opacity = 0.6;
        return card;
    }

    static string ItemName(string key) => key switch
    {
        "runtime" => L("ИИ-среда (PyTorch, CUDA, библиотеки)", "AI runtime (PyTorch, CUDA, libraries)"),
        "python" => L("Python (частный, изолированный)", "Python (private, isolated)"),
        "asr-turbo" => "Whisper large-v3-turbo",
        "asr-small" => "Whisper small",
        "opus-mt" => "OPUS-MT ru⇄en",
        "llm" => "Qwen3-4B-Instruct (Q4_K_M)",
        "tts" => L("Qwen3-TTS — клонирование голоса", "Qwen3-TTS — voice cloning"),
        "llama" => "llama.cpp (CUDA)",
        "fasttts" => L("Быстрый голос (Piper + OpenVoice)", "Fast voice (Piper + OpenVoice)"),
        _ => key,
    };

    static string Size(long b) => b >= 1L << 30 ? $"{b / (double)(1L << 30):F1} {L("ГБ", "GB")}" : $"{b / (double)(1 << 20):F0} {L("МБ", "MB")}";

    void Enter(FrameworkElement page)
    {
        stage.Children.Clear();
        page.Opacity = 0;
        var t = new TranslateTransform(0, Theme.ReducedMotion ? 0 : 14);
        page.RenderTransform = t;
        stage.Children.Add(page);
        Ui.Fade(page, 1, Theme.Normal);
        t.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, Theme.Normal) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }

    // ------------------------------------------------------------------ download
    readonly TextBlock percent = Ui.Text("0%", 44, "Text", FontWeights.SemiBold, mono: true);
    readonly TextBlock phase = Ui.Text("", 14, "Text2");
    readonly TextBlock downloaded = Ui.Text("", 14, "Text", FontWeights.Medium, mono: true);
    readonly TextBlock remaining = Ui.Text("", 13, "Text2", mono: true);
    readonly TextBlock speed = Ui.Text("", 13, "Text2", mono: true);
    readonly TextBlock eta = Ui.Text("", 13, "Text2", mono: true);
    readonly TextBlock current = Ui.Text("", 12, "Text3");
    readonly Border barFill = new() { HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(5), Width = 0 };
    readonly Border bar = new() { Height = 10, CornerRadius = new CornerRadius(5) };
    readonly StackPanel itemsPanel = new();
    readonly Dictionary<string, (System.Windows.Shapes.Path Icon, TextBlock State)> items = [];
    Btn? pauseBtn, cancelBtn;
    bool paused;
    string profile = "cpu";
    List<Component> selection = [];
    long totalBytes, doneBytes;
    readonly Queue<(DateTime T, long B)> samples = new();

    void Start(string profile, List<Component> comps)
    {
        this.profile = profile;
        selection = comps;
        totalBytes = comps.Sum(c => c.Size);
        if (!preview)
        {
            svc.Config.InstallProfile = profile;
            svc.Config.Mode = PerformanceMode.UltraFast;
            svc.Save();
        }
        BuildProgressPage();
        _ = Run();
    }

    void BuildProgressPage()
    {
        bar.SetResourceReference(Border.BackgroundProperty, "Bg2");
        barFill.Height = 10;
        barFill.Background = new LinearGradientBrush(Theme.C("Accent"), Theme.C("Accent2"), 0);
        bar.Child = barFill;
        bar.SizeChanged += (_, _) => UpdateBar();
        var title = Ui.Text(profile == "gpu" ? L("Устанавливаю версию для видеокарты", "Installing the GPU version") : L("Устанавливаю версию для процессора", "Installing the CPU version"), 22, "Text", FontWeights.SemiBold);
        var stats = new System.Windows.Controls.Primitives.UniformGrid { Columns = 4, Margin = new Thickness(0, 14, 0, 0) };
        stats.Children.Add(Stat(L("Скачано", "Downloaded"), downloaded));
        stats.Children.Add(Stat(L("Осталось", "Remaining"), remaining));
        stats.Children.Add(Stat(L("Скорость", "Speed"), speed));
        stats.Children.Add(Stat(L("Время", "Time left"), eta));
        pauseBtn = new Btn(L("Пауза", "Pause"), "secondary", "stop");
        pauseBtn.Click += TogglePause;
        cancelBtn = new Btn(L("Отмена", "Cancel"), "ghost", "close");
        cancelBtn.Click += () => { cts?.Cancel(); Close(); };
        var buttons = Ui.Row(8, pauseBtn, cancelBtn);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        var big = new DockPanel();
        DockPanel.SetDock(buttons, Dock.Right);
        big.Children.Add(buttons);
        big.Children.Add(Ui.Col(0, percent, phase));
        var progressCard = Ui.Card(Ui.Col(10, big, bar, current, stats), 24, 18);
        itemsPanel.Children.Clear();
        items.Clear();
        foreach (var (key, bytes) in InstallProfiles.Summary(selection).OrderByDescending(r => r.Bytes))
        {
            var ic = Ui.Icon("minimize", 12, "Text3");
            var state = Ui.Text(Size(bytes), 12, "Text3", mono: true);
            var row = new DockPanel { Margin = new Thickness(0, 5, 0, 5) };
            DockPanel.SetDock(state, Dock.Right);
            row.Children.Add(state);
            ic.Margin = new Thickness(0, 0, 10, 0);
            row.Children.Add(Ui.Row(0, ic, Ui.Text(ItemName(key), 13)));
            itemsPanel.Children.Add(row);
            items[key] = (ic, state);
        }
        var list = Ui.Card(Ui.Scroll(itemsPanel), 18, 16);
        list.Margin = new Thickness(0, 14, 0, 0);
        var page = new DockPanel();
        var head = Ui.Col(14, title, progressCard);
        head.Margin = new Thickness(0, 8, 0, 0);
        DockPanel.SetDock(head, Dock.Top);
        page.Children.Add(head);
        page.Children.Add(list);
        Enter(page);
        Refresh();
    }

    static FrameworkElement Stat(string label, TextBlock value) => Ui.Col(4, Ui.Text(label, 11, "Text3"), value);

    void UpdateBar() => barFill.Width = totalBytes <= 0 ? 0 : bar.ActualWidth * Math.Clamp(doneBytes / (double)totalBytes, 0, 1);

    void Refresh()
    {
        var frac = totalBytes <= 0 ? 0 : Math.Clamp(doneBytes / (double)totalBytes, 0, 1);
        percent.Text = $"{frac * 100:F0}%";
        downloaded.Text = $"{Size(doneBytes)} / {Size(totalBytes)}";
        remaining.Text = Size(Math.Max(0, totalBytes - doneBytes));
        var now = DateTime.UtcNow;
        samples.Enqueue((now, doneBytes));
        while (samples.Count > 2 && (now - samples.Peek().T).TotalSeconds > 5) samples.Dequeue();
        var first = samples.Peek();
        var dt = (now - first.T).TotalSeconds;
        double bps = dt > 0.5 ? (doneBytes - first.B) / dt : 0;
        speed.Text = paused ? L("пауза", "paused") : bps > 0 ? $"{bps / (1 << 20):F1} {L("МБ/с", "MB/s")}" : "—";
        var left = bps > 1 ? TimeSpan.FromSeconds((totalBytes - doneBytes) / bps) : (TimeSpan?)null;
        eta.Text = paused || left is null ? "—" : left.Value.TotalHours >= 1 ? $"{left.Value.Hours} {L("ч", "h")} {left.Value.Minutes} {L("мин", "min")}"
            : left.Value.TotalMinutes >= 1 ? $"~{Math.Ceiling(left.Value.TotalMinutes)} {L("мин", "min")}" : $"~{Math.Ceiling(left.Value.TotalSeconds)} {L("с", "s")}";
        UpdateBar();
    }

    void SetItem(string key, string state, string icon, string color)
    {
        if (!items.TryGetValue(key, out var it)) return;
        it.Icon.Data = Geometry.Parse(Theme.Icons[icon]);
        it.Icon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, color);
        it.State.Text = state;
        it.State.SetResourceReference(TextBlock.ForegroundProperty, color);
    }

    void TogglePause()
    {
        if (done) return;
        paused = !paused;
        pauseBtn!.Text = paused ? L("Продолжить", "Resume") : L("Пауза", "Pause");
        if (paused) cts?.Cancel(); else _ = Run();
        Refresh();
    }

    async Task Run()
    {
        if (preview) { phase.Text = L("Предпросмотр: загрузка не выполняется", "Preview: nothing is downloaded"); return; }
        cts = new CancellationTokenSource();
        var ct = cts.Token;
        var prov = svc.Provisioner;
        var summaryKeys = selection.GroupBy(c => InstallProfiles.Summary([c])[0].Key).ToDictionary(g => g.Key, g => g.ToList());
        using var http = new HttpClient { Timeout = TimeSpan.FromHours(3) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("CapyTranslate-Setup/2");
        var ui = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        ui.Tick += (_, _) => Refresh();
        ui.Start();
        try
        {
            phase.Text = offline is not null ? L("Установка из офлайн-пакета", "Installing from the offline package") : L("Загрузка с проверкой SHA-256", "Downloading with SHA-256 verification");
            doneBytes = 0;
            foreach (var c in selection) if (await prov.IsInstalled(c, ct)) doneBytes += c.Size;
            foreach (var (key, list) in summaryKeys)
            {
                long keyTotal = list.Sum(c => c.Size);
                bool all = true;
                foreach (var c in list) all &= await prov.IsInstalled(c, ct);
                if (all) { SetItem(key, "✓", "check", "Ok"); continue; }
                SetItem(key, L("загрузка…", "downloading…"), "arrow", "Accent2");
                foreach (var c in list)
                {
                    ct.ThrowIfCancellationRequested();
                    if (await prov.IsInstalled(c, ct)) continue;
                    current.Text = Path.GetFileName(c.Dest);
                    long before = doneBytes;
                    var progress = new Progress<(long Done, long Total)>(p => doneBytes = before + Math.Min(p.Done, Math.Max(c.Size, p.Done)));
                    await prov.Install(c, offline, http, progress, ct);
                    doneBytes = before + c.Size;
                }
                SetItem(key, "✓ " + Size(keyTotal), "check", "Ok");
            }
            current.Text = "";
            phase.Text = L("Установка библиотек (без интернета)…", "Installing libraries (offline)…");
            pauseBtn!.Enabled = false;
            var (code, output) = await prov.InstallWheels(Path.Combine(svc.Paths.Runtime, "wheels"), manifest!.PipRequirements, ct);
            if (code != 0) throw new InvalidOperationException("pip: " + output[^Math.Min(500, output.Length)..]);
            if (manifest.PostInstall.Count > 0)
            {
                phase.Text = L("Подготовка моделей перевода…", "Preparing translation models…");
                var (pc, po) = await prov.RunPostInstall(manifest, ct);
                if (pc != 0) throw new InvalidOperationException("post-install: " + po[^Math.Min(500, po.Length)..]);
            }
            svc.EnsureEngineFiles();
            var check = prov.Check(svc.Config.Mode);
            if (!check.Ready) throw new InvalidOperationException(check.Problem ?? "incomplete");
            doneBytes = totalBytes;
            Refresh();
            ShowDone();
        }
        catch (OperationCanceledException)
        {
            phase.Text = paused ? L("Пауза — загрузка продолжится с того же места", "Paused — resumes where it stopped") : L("Отменено", "Cancelled");
        }
        catch (Exception e)
        {
            Log.Write("install: " + e);
            phase.Text = "✗ " + e.Message;
            phase.SetResourceReference(TextBlock.ForegroundProperty, "Err");
            paused = true;
            pauseBtn!.Enabled = true;
            pauseBtn.Text = L("Повторить", "Retry");
        }
        finally { ui.Stop(); }
    }

    void ShowDone()
    {
        done = true;
        var ok = new Border { Width = 72, Height = 72, CornerRadius = new CornerRadius(36), Child = Ui.Icon("check", 34, "Ok", 2.5), HorizontalAlignment = HorizontalAlignment.Center };
        ok.SetResourceReference(Border.BackgroundProperty, "OkSoft");
        var open = new Btn(L("Открыть CapyTranslate", "Open CapyTranslate"), "primary", "arrow", 52) { HorizontalAlignment = HorizontalAlignment.Center, MinWidth = 260 };
        open.Click += () => { Finished?.Invoke(true); Close(); };
        var page = Ui.Col(14, ok,
            Ui.Text(L("Готово", "All set"), 26, "Text", FontWeights.SemiBold),
            Ui.Text(L($"Установлено {Size(totalBytes)}. Каждый файл проверен по SHA-256. Дальше CapyTranslate работает без интернета.",
                      $"Installed {Size(totalBytes)}. Every file verified by SHA-256. From now on CapyTranslate works offline."), 13, "Text2", wrap: TextWrapping.Wrap),
            open);
        foreach (var c in page.Children.OfType<TextBlock>()) { c.HorizontalAlignment = HorizontalAlignment.Center; c.TextAlignment = TextAlignment.Center; }
        page.VerticalAlignment = VerticalAlignment.Center;
        page.MaxWidth = 520;
        Enter(page);
    }
}
