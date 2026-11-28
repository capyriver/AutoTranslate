using System.Diagnostics;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shell;
using Cicada.Realtime;
using S = Cicada.Realtime.Strings;

namespace Cicada.App;

/// First-launch setup (and Repair from AI Models). Every step shows what it really found; nothing
/// is marked done unless it is.
sealed class SetupWizard : Window
{
    readonly Services svc;
    readonly Grid body = new();
    readonly StackPanel stepper = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 22) };
    readonly Btn back, next;
    readonly string[] titles = ["setup.title", "setup.hardware", "setup.components", "setup.audio", "setup.voice", "setup.done"];
    int step;
    CancellationTokenSource? installCts;
    bool componentsReady;

    public SetupWizard(Services svc, int startAt = 0)
    {
        this.svc = svc;
        Title = "CapyTranslate Setup";
        Width = 760; Height = 600; ResizeMode = ResizeMode.CanResize; MinWidth = 640; MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FontFamily = Theme.Sans;
        this.SetResourceReference(BackgroundProperty, "Bg");
        WindowChrome.SetWindowChrome(this, new WindowChrome { CaptionHeight = 36, GlassFrameThickness = new Thickness(0), ResizeBorderThickness = new Thickness(5) });
        back = new Btn(S.T("setup.back"), "ghost");
        next = new Btn(S.T("setup.next"), "primary", "arrow");
        back.Click += () => Go(step - 1);
        next.Click += () => { if (step == titles.Length - 1) Finish(); else Go(step + 1); };
        var close = new Btn("", "ghost", "close", 30) { HorizontalAlignment = HorizontalAlignment.Right };
        WindowChrome.SetIsHitTestVisibleInChrome(close, true);
        close.Click += Close;
        var footer = new DockPanel { Margin = new Thickness(0, 16, 0, 0) };
        DockPanel.SetDock(next, Dock.Right);
        footer.Children.Add(next);
        footer.Children.Add(back);
        back.HorizontalAlignment = HorizontalAlignment.Left;
        var root = new DockPanel { Margin = new Thickness(32, 8, 32, 24) };
        DockPanel.SetDock(close, Dock.Top);
        root.Children.Add(close);
        DockPanel.SetDock(stepper, Dock.Top);
        root.Children.Add(stepper);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        root.Children.Add(body);
        Content = root;
        Closing += (_, _) => installCts?.Cancel();
        Go(startAt);
    }

    void Go(int i)
    {
        step = Math.Clamp(i, 0, titles.Length - 1);
        stepper.Children.Clear();
        for (int k = 0; k < titles.Length; k++)
        {
            var dot = new Border { Width = k == step ? 26 : 8, Height = 8, CornerRadius = new CornerRadius(4), Margin = new Thickness(0, 0, 6, 0) };
            dot.SetResourceReference(Border.BackgroundProperty, k <= step ? "Accent" : "BorderStrong");
            stepper.Children.Add(dot);
        }
        back.Visibility = step == 0 ? Visibility.Hidden : Visibility.Visible;
        next.Text = step == titles.Length - 1 ? S.T("setup.finish") : S.T("setup.next");
        next.Enabled = true;
        body.Children.Clear();
        var page = step switch { 0 => Welcome(), 1 => Hardware(), 2 => Components(), 3 => Audio(), 4 => Voice(), _ => Done() };
        page.Opacity = 0;
        body.Children.Add(page);
        Ui.Fade(page, 1);
    }

    static FrameworkElement Page(string title, string subtitle, params UIElement[] items)
    {
        var c = Ui.Col(10, items);
        c.Children.Insert(0, Ui.Text(subtitle, 13, "Text2", wrap: TextWrapping.Wrap));
        c.Children.Insert(0, Ui.Text(title, 24, "Text", FontWeights.SemiBold));
        return Ui.Scroll(c);
    }

    FrameworkElement Welcome()
    {
        var lang = new Select([("ru", "Русский"), ("en", "English")], svc.Config.UiLanguage);
        lang.Changed += v => { svc.Config.UiLanguage = v ?? "ru"; S.Language = svc.Config.UiLanguage; svc.Save(); Go(0); };
        return Page(S.T("setup.title"), S.T("setup.subtitle"),
            PageKit.Field(S.T("settings.language"), lang),
            Ui.Card(Ui.Col(8,
                Ui.Row(10, Ui.Icon("lock", 16, "Ok"), Ui.Text(S.T("settings.privacy_note"), 13, "Text", wrap: TextWrapping.Wrap)),
                Ui.Text(S.Language == "ru"
                    ? "Что будет сделано: проверка видеокарты и драйвера, установка локальной ИИ-среды и моделей (из офлайн-пакета или с официальных сайтов с проверкой SHA-256), виртуальный микрофон VB-Cable, выбор микрофона и наушников, запись вашего голоса и короткий тест производительности."
                    : "What happens: GPU and driver check, installing the local AI runtime and models (from the offline package or official sources, verified by SHA-256), the VB-Cable virtual microphone, choosing the microphone and headphones, recording your voice and a short performance test.", 13, "Text2", wrap: TextWrapping.Wrap))));
    }

    FrameworkElement Hardware()
    {
        var gpu = Ui.Text("…", 13, "Text", wrap: TextWrapping.Wrap);
        var disk = Ui.Text("", 13, "Text", wrap: TextWrapping.Wrap);
        var os = Ui.Text($"{Environment.OSVersion.VersionString} · {(Environment.Is64BitOperatingSystem ? "x64" : "x86")} · {Environment.ProcessorCount} threads", 13);
        var free = Provisioner.FreeBytes(svc.Paths.Root);
        disk.Text = S.F("setup.disk", Path.GetPathRoot(svc.Paths.Root) ?? "", free < 0 ? "?" : $"{free / (1L << 30)} GB") + (free >= 0 && free < 14L << 30 ? (S.Language == "ru" ? " — нужно около 14 ГБ" : " — about 14 GB needed") : "");
        _ = Task.Run(() =>
        {
            var r = NvidiaSmi("name,memory.total,driver_version");
            Dispatcher.BeginInvoke(() =>
            {
                if (r is null) gpu.Text = S.Language == "ru" ? "NVIDIA GPU не найдена: перевод будет работать на CPU (медленнее), голос — системный Windows." : "No NVIDIA GPU found: translation runs on the CPU (slower) and Windows' voice speaks.";
                else
                {
                    var p = r.Split(',').Select(x => x.Trim()).ToArray();
                    double.TryParse(p.ElementAtOrDefault(2)?.Split('.')[0], out var drv);
                    gpu.Text = $"{p[0]} · {p.ElementAtOrDefault(1)} MB · driver {p.ElementAtOrDefault(2)}" +
                        (drv > 0 && drv < 528 ? (S.Language == "ru" ? "\n⚠ Драйвер старый для CUDA 12.4: обновите драйвер NVIDIA (≥ 528)." : "\n⚠ Driver too old for CUDA 12.4: update the NVIDIA driver (≥ 528).") : " ✓");
                }
            });
        });
        return Page(S.T("setup.hardware"), S.Language == "ru" ? "Найденное оборудование." : "What was found on this PC.",
            Ui.Card(Ui.Col(10, Row("hw.gpu", gpu), Row("hw.cpu", os), Row("hw.ram", disk))));
    }

    static FrameworkElement Row(string key, TextBlock v) { var d = new DockPanel(); var l = Ui.Text(S.T(key), 12, "Text3"); l.Width = 70; d.Children.Add(l); d.Children.Add(v); return d; }

    public static string? NvidiaSmi(string query)
    {
        try
        {
            var exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "nvidia-smi.exe");
            if (!File.Exists(exe)) exe = "nvidia-smi.exe";
            var p = Process.Start(new ProcessStartInfo(exe, $"--query-gpu={query} --format=csv,noheader,nounits") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true });
            if (p is null) return null;
            var o = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit(4000);
            return p.ExitCode == 0 && o.Length > 0 ? o.Split('\n')[0] : null;
        }
        catch { return null; }
    }

    FrameworkElement Components()
    {
        var status = Ui.Text("", 13, "Text2", wrap: TextWrapping.Wrap);
        var list = new StackPanel();
        var bar = new Border { Height = 6, CornerRadius = new CornerRadius(3), Margin = new Thickness(0, 8, 0, 0) };
        bar.SetResourceReference(Border.BackgroundProperty, "Bg2");
        var fill = new Border { Height = 6, CornerRadius = new CornerRadius(3), HorizontalAlignment = HorizontalAlignment.Left, Width = 0 };
        fill.SetResourceReference(Border.BackgroundProperty, "Accent");
        bar.Child = fill;
        var offline = Provisioner.FindOfflinePackage(svc.ExeDir);
        var manifest = offline is not null && File.Exists(Path.Combine(offline, "manifest.json"))
            ? Manifest.Parse(File.ReadAllText(Path.Combine(offline, "manifest.json"))) : Services.EmbeddedManifest();
        var check = svc.Provisioner.Check(svc.Config.Mode);
        componentsReady = check.Ready;
        var install = new Btn(check.Ready ? S.T("setup.repair") : S.T("setup.install"), "primary", "upload");
        var consent = new CheckBox { IsChecked = offline is not null, Margin = new Thickness(0, 6, 0, 0) };
        consent.SetResourceReference(ForegroundProperty, "Text2");
        long total = manifest?.Components.Where(c => !c.Optional).Sum(c => c.Size) ?? 0;
        consent.Content = offline is not null ? S.T("setup.offline_found") : S.F("setup.download_consent", $"{total / 1e9:F1} GB");
        status.Text = check.Ready ? "✓ " + (S.Language == "ru" ? "Все компоненты установлены." : "All components are installed.") : check.Problem ?? "";
        if (manifest is null) status.Text += S.Language == "ru" ? "\nМанифест компонентов не найден в этой сборке." : "\nThis build has no component manifest.";
        install.Click += async () =>
        {
            if (manifest is null) return;
            if (consent.IsChecked != true) { status.Text = consent.Content.ToString(); return; }
            install.Enabled = false; next.Enabled = false;
            installCts = new CancellationTokenSource();
            try
            {
                using var http = new HttpClient(new SocketsHttpHandler { AutomaticDecompression = System.Net.DecompressionMethods.None }) { Timeout = TimeSpan.FromHours(3) };
                http.DefaultRequestHeaders.UserAgent.ParseAdd("CapyTranslate-Setup/2");
                var comps = manifest.Components.ToList();
                long done = 0;
                foreach (var c in comps)
                {
                    var line = Ui.Row(8, Ui.Dot("Accent2", 6), Ui.Text(c.Id, 12, "Text2"));
                    list.Children.Insert(0, line);
                    if (list.Children.Count > 6) list.Children.RemoveAt(list.Children.Count - 1);
                    var baseDone = done;
                    var prog = new Progress<(long Done, long Total)>(p =>
                    {
                        fill.Width = bar.ActualWidth * Math.Clamp((baseDone + p.Done) / (double)Math.Max(1, total), 0, 1);
                        status.Text = $"{c.Id} · {p.Done / 1e6:F0}/{Math.Max(p.Total, c.Size) / 1e6:F0} MB";
                    });
                    try { await svc.Provisioner.Install(c, offline, http, prog, installCts.Token); }
                    catch (Exception e) when (c.Optional) { Log.Write($"optional {c.Id}: {e.Message}"); }
                    done += c.Size;
                    fill.Width = bar.ActualWidth * Math.Clamp(done / (double)Math.Max(1, total), 0, 1);
                }
                status.Text = S.Language == "ru" ? "Установка Python-пакетов (без интернета)…" : "Installing Python packages (offline)…";
                var (code, output) = await svc.Provisioner.InstallWheels(Path.Combine(svc.Paths.Runtime, "wheels"), manifest.PipRequirements, installCts.Token);
                if (code != 0) throw new InvalidOperationException("pip: " + output[^Math.Min(600, output.Length)..]);
                if (manifest.PostInstall.Count > 0)
                {
                    status.Text = S.Language == "ru" ? "Подготовка моделей перевода…" : "Preparing translation models…";
                    var (pc, po) = await svc.Provisioner.RunPostInstall(manifest, installCts.Token);
                    if (pc != 0) throw new InvalidOperationException("post-install: " + po[^Math.Min(600, po.Length)..]);
                }
                svc.EnsureEngineFiles();
                var after = svc.Provisioner.Check(svc.Config.Mode);
                componentsReady = after.Ready;
                status.Text = after.Ready ? "✓ " + (S.Language == "ru" ? "Готово. Все файлы проверены по SHA-256." : "Done. Every file verified by SHA-256.") : after.Problem ?? "";
            }
            catch (OperationCanceledException) { status.Text = S.T("common.cancel"); }
            catch (Exception e) { status.Text = "✗ " + e.Message; Log.Write("setup install: " + e); }
            install.Enabled = true; next.Enabled = true;
        };
        return Page(S.T("setup.components"), S.Language == "ru" ? "Локальная ИИ-среда: Python, CUDA-библиотеки, модели распознавания, перевода и синтеза." : "The local AI runtime: Python, CUDA libraries, recognition, translation and voice models.",
            Ui.Card(Ui.Col(8, status, bar, consent, install, list)));
    }

    FrameworkElement Audio()
    {
        var cable = Ui.Text(CableSetup.Installed ? "✓ " + S.T("dev.cable_ok") : S.T("err.no_vmic"), 13, CableSetup.Installed ? "Ok" : "Warn", wrap: TextWrapping.Wrap);
        var install = new Btn(S.T("dev.install_cable"), "primary", "upload");
        install.Click += async () =>
        {
            install.Enabled = false;
            var r = await CableSetup.Install(m => cable.Text = m);
            cable.Text = r is CableSetup.Result.Installed or CableSetup.Result.AlreadyInstalled ? "✓ " + S.T("dev.cable_ok") : $"VB-Cable: {r}";
            install.Enabled = true;
        };
        var mic = new Select(new[] { ("", S.T("common.default")) }.Concat(svc.Platform.Inputs().Select(d => (d.Id, d.Name))), svc.Config.MicrophoneId ?? "");
        mic.Changed += v => { svc.Config.MicrophoneId = string.IsNullOrEmpty(v) ? null : v; svc.Save(); };
        var phones = new Select(new[] { ("", S.T("common.default")) }.Concat(svc.Platform.Outputs().Where(d => !d.IsVirtualCable).Select(d => (d.Id, d.Name))), svc.Config.HeadphonesId ?? "");
        phones.Changed += v => { svc.Config.HeadphonesId = string.IsNullOrEmpty(v) ? null : v; svc.Save(); };
        var test = new Btn(S.T("dev.test"), "secondary", "play");
        var testStatus = Ui.Text("", 12, "Text3", wrap: TextWrapping.Wrap);
        test.Click += () => { testStatus.Text = "…"; Player.Play(Player.Tone(), 24000, svc.Config.HeadphonesId, m => testStatus.Text = m); };
        var meter = new Meter();
        var micCap = new MicCapture(svc.Config.MicrophoneId);
        double lvl = 0;
        micCap.Samples += s => lvl = 0.7 * lvl + 0.3 * Pcm.Rms(s);
        micCap.Start();
        var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        t.Tick += (_, _) => meter.Set(lvl);
        t.Start();
        Unloaded += (_, _) => { t.Stop(); micCap.Stop(); };
        body.Unloaded += (_, _) => { t.Stop(); micCap.Stop(); };
        return Page(S.T("setup.audio"), S.T("dev.howto"),
            Ui.Card(Ui.Col(8, Ui.Text(S.T("dev.vmic"), 13, "Text", FontWeights.SemiBold), cable, install)),
            Ui.Card(Ui.Col(8, PageKit.Field(S.T("dev.mic"), mic), meter, PageKit.Field(S.T("dev.headphones"), phones), test, testStatus)));
    }

    FrameworkElement Voice()
    {
        var open = new Btn(S.T("voice.title"), "secondary", "voice");
        open.Click += () => { Close(); (Owner as MainWindow)?.Navigate("voice"); };
        return Page(S.T("setup.voice"), S.T("voice.none"), open);
    }

    FrameworkElement Done()
    {
        var status = Ui.Text(svc.Config.BenchmarkSummary ?? "", 12, "Text2", wrap: TextWrapping.Wrap);
        var bench = new Btn(S.T("models.benchmark"), "secondary", "performance");
        bench.Click += async () =>
        {
            bench.Enabled = false;
            try { status.Text = await Benchmark.Run(svc, m => Dispatcher.BeginInvoke(() => status.Text = m)); }
            catch (Exception e) { status.Text = e.Message; }
            bench.Enabled = true;
        };
        return Page(S.T("setup.done"), S.Language == "ru" ? "Нажмите «Начать перевод» на главной. Совет: сначала проверьте свой голос в «Голосовой студии»." : "Press START TRANSLATION on the dashboard. Tip: try your voice in Voice Studio first.",
            Ui.Card(Ui.Col(8, Ui.Text(S.T("models.mode"), 13, "Text", FontWeights.SemiBold), Ui.Text(S.T("mode." + Modes.Wire(svc.Config.Mode)), 14, "Accent", FontWeights.SemiBold), bench, status)));
    }

    void Finish()
    {
        svc.Config.SetupCompleted = componentsReady || svc.Provisioner.Check(svc.Config.Mode).Ready;
        svc.Save();
        Close();
    }
}
