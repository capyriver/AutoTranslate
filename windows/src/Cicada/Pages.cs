using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Cicada.Realtime;
using S = Cicada.Realtime.Strings;

namespace Cicada.App;

static class PageKit
{
    public static FrameworkElement Header(string title, string? subtitle = null)
    {
        var c = Ui.Col(2, Ui.Text(title, 22, "Text", FontWeights.SemiBold));
        if (subtitle is not null) c.Children.Add(Ui.Text(subtitle, 13, "Text3", wrap: TextWrapping.Wrap));
        c.Margin = new Thickness(0, 0, 0, 18);
        return c;
    }

    public static FrameworkElement Section(string title, params UIElement[] items)
    {
        var col = Ui.Col(6, items);
        col.Children.Insert(0, Ui.Text(title, 14, "Text", FontWeights.SemiBold));
        var card = Ui.Card(col);
        card.Margin = new Thickness(0, 0, 0, 14);
        return card;
    }

    public static FrameworkElement Field(string label, FrameworkElement control)
    {
        var c = Ui.Col(6, Ui.Text(label, 12, "Text2"), control);
        c.Margin = new Thickness(0, 4, 0, 4);
        return c;
    }

    public static Grid TwoColumns(FrameworkElement a, FrameworkElement b)
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition());
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
        g.ColumnDefinitions.Add(new ColumnDefinition());
        g.Children.Add(a);
        Grid.SetColumn(b, 2);
        g.Children.Add(b);
        return g;
    }
}

/// An engine for pages that need one while translation is off (voice profiles, benchmark):
/// the running translator's when active, else a separate engine in the same Job Object.
sealed class EngineLease : IAsyncDisposable
{
    readonly Services svc;
    EngineHost? own;
    public EngineClient? Client { get; private set; }
    public string Status { get; private set; } = "";

    public EngineLease(Services svc) { this.svc = svc; }

    public async Task<EngineClient> Get(Action<string> progress, CancellationToken ct = default)
    {
        if (svc.Controller.State == TranslatorState.Active && svc.Host.Client is { } c) return Client = c;
        if (Client is not null) return Client;
        own = new EngineHost(svc.Guard, svc.Registry, Log.Write);
        progress(S.T("step.runtime"));
        var client = await own.Start(svc.Launch(), ct);
        progress(S.T("step.load"));
        var st = await client.Load(svc.Config.Mode, true, ct);
        if (st["state"]?.ToString() != "ready") throw new InvalidOperationException(string.Join("; ", (st["errors"] as JsonArray)?.Select(e => e?.ToString()) ?? []));
        return Client = client;
    }

    public async ValueTask DisposeAsync()
    {
        if (own is not null) await own.Stop();
        own = null; Client = null;
    }
}

sealed class VoiceStudioPage : Grid, IDisposable
{
    readonly Services svc;
    readonly EngineLease lease;
    readonly Waveform wave = new(200, "Accent") { Height = 70, Margin = new Thickness(0, 10, 0, 10) };
    readonly TextBlock status = Ui.Text("", 12, "Text2", wrap: TextWrapping.Wrap);
    readonly TextBlock recInfo = Ui.Text("", 12, "Text3", mono: true);
    readonly StackPanel profiles = new();
    readonly TextBox nameBox = new() { Text = "me", Height = 34, Padding = new Thickness(8, 6, 8, 6), FontSize = 13 };
    readonly TextBox previewText = new() { Height = 34, Padding = new Thickness(8, 6, 8, 6), FontSize = 13 };
    readonly CheckBox consent = new() { Content = S.T("voice.consent"), Margin = new Thickness(0, 8, 0, 0) };
    readonly Btn recordBtn;
    readonly List<short> recorded = [];
    MicCapture? mic;
    short[]? clip;
    readonly System.Windows.Threading.DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    double recLevel;

    public VoiceStudioPage(Services svc)
    {
        this.svc = svc;
        lease = new EngineLease(svc);
        foreach (var tb in new[] { nameBox, previewText }) { tb.SetResourceReference(Control.BackgroundProperty, "Bg2"); tb.SetResourceReference(Control.ForegroundProperty, "Text"); tb.SetResourceReference(Control.BorderBrushProperty, "BorderStrong"); tb.FontFamily = Theme.Sans; }
        consent.SetResourceReference(Control.ForegroundProperty, "Text2");
        previewText.Text = svc.Config.MyLanguage == "ru" ? "Hello! This is how my voice sounds in English." : "Привет! Так звучит мой голос по-русски.";
        recordBtn = new Btn(S.T("voice.record"), "primary", "record");
        recordBtn.Click += ToggleRecord;
        var import = new Btn(S.T("voice.import"), "secondary", "upload");
        import.Click += Import;
        var listen = new Btn(S.Language == "en" ? "Listen" : "Прослушать запись", "secondary", "play");
        listen.Click += () =>
        {
            if (clip is { Length: > 0 }) Player.Play(clip, 16000, svc.Config.HeadphonesId, m => status.Text = m);
            else status.Text = S.Language == "en" ? "Record or import your voice first." : "Сначала запишите или импортируйте голос.";
        };
        var create = new Btn(S.T("voice.create"), "secondary", "check");
        create.Click += Create;
        var passage = svc.Config.MyLanguage == "ru"
            ? "Сегодня я расскажу, как прошла неделя. В понедельник было много встреч, во вторник — тихо. Честно говоря, к пятнице я устал, но доволен результатом. А как у вас дела?"
            : "Today I'll tell you how my week went. Monday was full of meetings, Tuesday was quiet. Honestly, by Friday I was tired, but happy with the results. How are things with you?";
        var left = Ui.Col(0,
            PageKit.Section(S.T("voice.record"),
                Ui.Text(S.T("voice.passage"), 12, "Text2"),
                Ui.Text(passage, 14, "Text", wrap: TextWrapping.Wrap),
                wave, recInfo,
                Ui.Row(8, recordBtn, listen, import),
                PageKit.Field(S.T("voice.profiles"), nameBox),
                consent,
                create,
                status));
        var speed = new RangeSlider(S.T("voice.speed"), 0.75, 1.35, svc.Config.VoiceSpeed, v => $"{v:F2}×");
        speed.Changed += v => { svc.Config.VoiceSpeed = v; svc.Save(); };
        var pitch = new RangeSlider(S.T("voice.pitch"), -4, 4, svc.Config.VoicePitch, v => $"{v:+0.0;-0.0;0} st", 0.5);
        pitch.Changed += v => { svc.Config.VoicePitch = v; svc.Save(); };
        var deleteAll = new Btn(S.T("voice.delete_all"), "danger", "trash");
        deleteAll.Click += DeleteAll;
        var right = Ui.Col(0,
            PageKit.Section(S.T("voice.profiles"), profiles),
            PageKit.Section(S.T("voice.preview"), previewText, speed, pitch),
            PageKit.Section(S.T("settings.privacy"), Ui.Text(S.T("settings.privacy_note"), 12, "Text3", wrap: TextWrapping.Wrap), deleteAll));
        var page = Ui.Col(0, PageKit.Header(S.T("voice.title"), S.T("voice.none")), PageKit.TwoColumns(left, right));
        Children.Add(Ui.Scroll(page));
        timer.Tick += (_, _) => { if (mic is not null) { wave.Push(recLevel); recInfo.Text = $"{recorded.Count / 16000.0:F1} s"; } };
        timer.Start();
        LoadProfiles();
    }

    string VoicesDir => Path.Combine(svc.Paths.Data, "voices");

    void LoadProfiles()
    {
        profiles.Children.Clear();
        var ids = Directory.Exists(VoicesDir) ? Directory.GetFiles(VoicesDir, "*.pt").Select(f => Path.GetFileNameWithoutExtension(f)).Where(n => !n.StartsWith("auto-")).ToList() : [];
        if (ids.Count == 0) profiles.Children.Add(Ui.Text(S.T("voice.none"), 12, "Text3", wrap: TextWrapping.Wrap));
        foreach (var id in ids)
        {
            bool selected = svc.Config.MyVoiceProfile == id;
            var row = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
            var del = new Btn(S.T("voice.delete"), "ghost", "trash", 30);
            del.Click += async () => await Delete(id);
            var play = new Btn(S.T("voice.preview"), "ghost", "play", 30);
            play.Click += async () => await Preview(id);
            var use = new Btn(selected ? "✓" : (S.Language == "ru" ? "Использовать" : "Use"), selected ? "primary" : "secondary", null, 30);
            use.Click += () => { svc.Config.MyVoiceProfile = id; svc.Save(); LoadProfiles(); };
            var btns = Ui.Row(4, use, play, del);
            DockPanel.SetDock(btns, Dock.Right);
            row.Children.Add(btns);
            row.Children.Add(Ui.Row(8, Ui.Dot(selected ? "Ok" : "Text3"), Ui.Text(id, 13, "Text", FontWeights.Medium)));
            profiles.Children.Add(row);
        }
    }

    void ToggleRecord()
    {
        if (mic is null)
        {
            recorded.Clear(); clip = null;
            mic = new MicCapture(svc.Config.MicrophoneId);
            mic.Samples += s => { lock (recorded) recorded.AddRange(s); recLevel = Pcm.Rms(s); };
            mic.Start();
            recordBtn.Text = S.T("voice.stop");
            status.Text = "";
        }
        else
        {
            mic.Stop(); mic = null;
            lock (recorded) clip = [.. recorded];
            recordBtn.Text = S.T("voice.record");
            status.Text = $"{clip.Length / 16000.0:F1} s";
        }
    }

    void Import()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "WAV|*.wav" };
        if (dlg.ShowDialog() != true) return;
        try
        {
            var (f, rate) = Pcm.ReadWav(File.ReadAllBytes(dlg.FileName));
            var r = rate == 16000 ? f : new Resampler(rate, 16000).Process(f);
            clip = Pcm.ToShort(r);
            foreach (var chunk in r.Chunk(800)) wave.Push(Pcm.Rms(chunk));
            status.Text = $"{Path.GetFileName(dlg.FileName)} · {clip.Length / 16000.0:F1} s";
        }
        catch (Exception e) { status.Text = e.Message; }
    }

    async void Create()
    {
        if (clip is null || clip.Length < 16000 * 3) { status.Text = S.Language == "ru" ? "Нужно не меньше 3 секунд записи." : "Record at least 3 seconds."; return; }
        if (consent.IsChecked != true) { status.Text = S.T("voice.consent"); return; }
        var id = new string(nameBox.Text.Trim().Where(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_').ToArray());
        if (id.Length == 0 || id.StartsWith("auto-")) id = "me";
        try
        {
            var client = await lease.Get(m => status.Text = m);
            status.Text = S.T("voice.create") + "…";
            var wav = Pcm.Wav(clip, 16000);
            var r = await client.CreateVoice(id, wav, null);
            Directory.CreateDirectory(VoicesDir);
            await File.WriteAllBytesAsync(Path.Combine(VoicesDir, id + ".wav"), wav);   // reference for similarity checks
            svc.Config.MyVoiceProfile = id;
            svc.Save();
            LoadProfiles();
            if (r["pending"]?.GetValue<bool>() == true)
            {
                status.Text = S.T("voice.pending") + r["reason"];
                return;
            }
            status.Text = $"✓ {id} · {r["seconds"]} s · {r["build_ms"]} ms";
            await Preview(id);
        }
        catch (Exception e) { status.Text = e.Message; }
    }

    async Task Preview(string id)
    {
        try
        {
            var client = await lease.Get(m => status.Text = m);
            var lang = svc.Config.TheirLanguage;
            var refPath = Path.Combine(VoicesDir, id + ".wav");
            var (wav, sim) = await client.Preview(id, previewText.Text, lang, svc.Config.VoiceSpeed, svc.Config.VoicePitch, File.Exists(refPath) ? refPath : null);
            var (f, rate) = Pcm.ReadWav(wav);
            Player.Play(Pcm.ToShort(f), rate, svc.Config.HeadphonesId);
            status.Text = sim is null ? "" : $"{S.T("voice.similarity")}: {sim:F2} (Qwen3-TTS speaker encoder, cosine)";
        }
        catch (Exception e) { status.Text = e.Message; }
    }

    async Task Delete(string id)
    {
        try
        {
            foreach (var ext in new[] { ".pt", ".wav" }) { var p = Path.Combine(VoicesDir, id + ext); if (File.Exists(p)) File.Delete(p); }
            if (lease.Client is { } c) await c.DeleteVoice(id);
            if (svc.Config.MyVoiceProfile == id) { svc.Config.MyVoiceProfile = null; svc.Save(); }
        }
        catch (Exception e) { status.Text = e.Message; }
        LoadProfiles();
    }

    void DeleteAll()
    {
        var n = svc.Provisioner.DeleteUserData();
        svc.Config.MyVoiceProfile = null; svc.Save();
        status.Text = S.Language == "ru" ? $"Удалено файлов: {n}" : $"Deleted {n} files";
        LoadProfiles();
    }

    public void Dispose()
    {
        timer.Stop();
        mic?.Stop();
        Player.Stop();
        _ = lease.DisposeAsync().AsTask();
    }
}

sealed class DevicesPage : Grid, IDisposable
{
    readonly Services svc;
    readonly Meter micMeter = new("Accent2"), appMeter = new("Accent");
    readonly System.Windows.Threading.DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(60) };
    MicCapture? monitorMic;
    double monitorLevel;
    readonly TextBlock cableStatus = Ui.Text("", 13, "Text", wrap: TextWrapping.Wrap);

    public DevicesPage(Services svc, MainWindow win)
    {
        this.svc = svc;
        var cfg = svc.Config;
        var def = (string?)null;
        var micSel = new Select(new[] { ("", S.T("common.default")) }.Concat(svc.Platform.Inputs().Select(d => (d.Id, d.Name))), cfg.MicrophoneId ?? "");
        micSel.Changed += v => { cfg.MicrophoneId = string.IsNullOrEmpty(v) ? def : v; svc.Save(); RestartMonitor(); };
        var outs = svc.Platform.Outputs();
        var phonesSel = new Select(new[] { ("", S.T("common.default")) }.Concat(outs.Where(d => !d.IsVirtualCable).Select(d => (d.Id, d.Name))), cfg.HeadphonesId ?? "");
        phonesSel.Changed += v => { cfg.HeadphonesId = string.IsNullOrEmpty(v) ? null : v; svc.Save(); };
        var cableSel = new Select(new[] { ("", "Auto (CABLE Input)") }.Concat(outs.Select(d => (d.Id, d.Name))), cfg.VirtualMicId ?? "");
        cableSel.Changed += v => { cfg.VirtualMicId = string.IsNullOrEmpty(v) ? null : v; svc.Save(); };
        var apps = WindowsPlatform.CallApps();
        if (cfg.RemoteApp is { } ra && !apps.Contains(ra)) apps.Insert(0, ra);
        var appSel = new Select(new[] { ("", S.T("dev.app.all")) }.Concat(apps.Select(a => (a, a))), cfg.RemoteApp ?? "");
        appSel.Changed += v => { cfg.RemoteApp = string.IsNullOrEmpty(v) ? null : v; svc.Save(); };

        var testPhones = new Btn(S.T("dev.test"), "secondary", "play");
        var phonesStatus = Ui.Text("", 12, "Text3", wrap: TextWrapping.Wrap);
        testPhones.Click += () => { phonesStatus.Text = "…"; Player.Play(Player.Tone(), 24000, cfg.HeadphonesId, m => phonesStatus.Text = m); };
        var testCable = new Btn(S.T("dev.test"), "secondary", "play");
        testCable.Click += () => { if (svc.Platform.VirtualMic() is { } c) Player.Play(Player.Tone(0.8, 440), 24000, cfg.VirtualMicId ?? c.Id, m => cableStatus.Text = m); };
        var install = new Btn(S.T("dev.install_cable"), "primary", "upload");
        install.Click += async () =>
        {
            install.Enabled = false;
            var r = await CableSetup.Install(m => cableStatus.Text = m);
            cableStatus.Text = r is CableSetup.Result.Installed or CableSetup.Result.AlreadyInstalled ? "✓ " + S.T("dev.cable_ok") : $"VB-Cable: {r}";
            install.Enabled = true;
            win.Rebuild();
        };
        cableStatus.Text = CableSetup.Installed ? "✓ " + S.T("dev.cable_ok") : S.T("err.no_vmic");

        var orig = new RangeSlider(S.T("dev.original_volume"), 0, 1, cfg.OriginalVolume, v => $"{v * 100:F0}%");
        orig.Changed += v => { cfg.OriginalVolume = v; svc.Save(); };
        var trans = new RangeSlider(S.T("dev.translated_volume"), 0, 1.5, cfg.TranslatedVolume, v => $"{v * 100:F0}%");
        trans.Changed += v => { cfg.TranslatedVolume = v; svc.Controller.IncomingAudio.Volume = v; svc.Save(); };
        var outVol = new RangeSlider(S.Language == "ru" ? "Громкость моего перевода для собеседника" : "My translated voice level (to the call)", 0, 1.5, cfg.OutgoingVolume, v => $"{v * 100:F0}%");
        outVol.Changed += v => { cfg.OutgoingVolume = v; svc.Controller.OutgoingAudio.Volume = v; svc.Save(); };

        var left = Ui.Col(0,
            PageKit.Section(S.T("dev.mic"), micSel, Ui.Text(S.Language == "ru" ? "Уровень входа" : "Input level", 12, "Text3"), micMeter),
            PageKit.Section(S.T("dev.headphones"), phonesSel, testPhones, phonesStatus, trans),
            PageKit.Section(S.T("dev.app"), appSel, Ui.Text(S.Language == "ru" ? "Уровень звука собеседника" : "Remote level", 12, "Text3"), appMeter, orig));
        var right = Ui.Col(0,
            PageKit.Section(S.T("dev.vmic"), cableSel, cableStatus, Ui.Row(8, install, testCable), outVol,
                Ui.Text(S.T("dev.howto"), 12, "Text3", wrap: TextWrapping.Wrap)),
            PageKit.Section(S.Language == "ru" ? "Маршрутизация" : "Routing",
                Ui.Text(S.Language == "ru"
                    ? "Микрофон → распознавание → перевод → ваш клонированный голос → CABLE Input → собеседник.\nЗвук приложения (без CapyTranslate) → распознавание → перевод → голос собеседника → ваши наушники.\nСобственный звук CapyTranslate исключён из захвата, поэтому перевод никогда не попадает обратно в распознавание."
                    : "Microphone → recognition → translation → your cloned voice → CABLE Input → the call.\nCall app audio (never CapyTranslate's own) → recognition → translation → their voice → your headphones.\nCicada's own output is excluded from capture, so translated speech can never loop back into recognition.", 12, "Text2", wrap: TextWrapping.Wrap)));
        Children.Add(Ui.Scroll(Ui.Col(0, PageKit.Header(S.T("nav.devices")), PageKit.TwoColumns(left, right))));
        timer.Tick += (_, _) =>
        {
            var active = svc.Controller.State == TranslatorState.Active;
            micMeter.Set(active ? svc.Controller.MicLevel : monitorLevel);
            appMeter.Set(svc.Controller.RemoteLevel);
        };
        timer.Start();
        RestartMonitor();
    }

    void RestartMonitor()
    {
        monitorMic?.Stop(); monitorMic = null;
        if (svc.Controller.State == TranslatorState.Active) return;
        monitorMic = new MicCapture(svc.Config.MicrophoneId);
        monitorMic.Samples += s => monitorLevel = 0.7 * monitorLevel + 0.3 * Pcm.Rms(s);
        monitorMic.Start();
    }

    public void Dispose() { timer.Stop(); monitorMic?.Stop(); Player.Stop(); }
}

sealed class ModelsPage : Grid, IDisposable
{
    readonly Services svc;
    readonly StackPanel modeCards = new();
    readonly StackPanel files = new();
    readonly TextBlock benchStatus = Ui.Text("", 12, "Text2", wrap: TextWrapping.Wrap);

    public ModelsPage(Services svc)
    {
        this.svc = svc;
        BuildModes();
        BuildFiles();
        var bench = new Btn(S.T("models.benchmark"), "secondary", "performance");
        bench.Click += () => RunBenchmark(bench);
        var verify = new Btn(S.T("models.verify"), "secondary", "check");
        verify.Click += () => new SetupWizard(svc, startAt: 2) { Owner = Window.GetWindow(this) }.ShowDialog();
        benchStatus.Text = svc.Config.BenchmarkSummary ?? "";
        var notes = Ui.Text(S.Language == "ru"
            ? "Выбор моделей сделан по реальным замерам (dist/reports): Whisper large-v3-turbo — лучшая точность распознавания русского; Qwen3-4B-Instruct — лучший перевод ru→en; opus-mt — лучший и самый быстрый en→ru; Qwen3-TTS-0.6B — клонирование голоса между языками. Qwen2.5-3B отклонён: смешивал языки и вставлял китайские символы."
            : "Models were chosen from real measurements (dist/reports): Whisper large-v3-turbo has the best Russian recognition; Qwen3-4B-Instruct translates ru→en best; opus-mt is best and fastest for en→ru; Qwen3-TTS-0.6B clones voices across languages. Qwen2.5-3B was rejected: it mixed scripts and emitted Chinese tokens.", 12, "Text3", wrap: TextWrapping.Wrap);
        var page = Ui.Col(0, PageKit.Header(S.T("models.title")),
            PageKit.Section(S.T("models.mode"), modeCards),
            PageKit.Section(S.Language == "ru" ? "Установленные компоненты" : "Installed components", files, Ui.Row(8, verify, bench), benchStatus, notes));
        Children.Add(Ui.Scroll(page));
    }

    void BuildModes()
    {
        modeCards.Children.Clear();
        var grid = new System.Windows.Controls.Primitives.UniformGrid { Rows = 1 };
        var rec = Modes.Parse(svc.Config.BenchmarkSummary is { } bs && bs.Contains("recommended=") ? bs.Split("recommended=")[1].Split(' ')[0] : "balanced");
        foreach (var m in new[] { PerformanceMode.UltraFast, PerformanceMode.Balanced, PerformanceMode.MaxQuality })
        {
            bool on = svc.Config.Mode == m;
            var col = Ui.Col(6, Ui.Text(S.T("mode." + Modes.Wire(m)), 14, on ? "Accent" : "Text", FontWeights.SemiBold), Ui.Text(S.T("mode." + Modes.Wire(m) + ".d"), 12, "Text2", wrap: TextWrapping.Wrap));
            if (m == rec) col.Children.Add(Ui.Chip(Ui.Text(S.T("models.recommended"), 11, "Ok"), "OkSoft", "Ok"));
            var card = new Border { Child = col, Padding = new Thickness(14), CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(on ? 2 : 1), Margin = new Thickness(0, 4, 10, 4), Cursor = System.Windows.Input.Cursors.Hand, Focusable = true };
            card.SetResourceReference(Border.BackgroundProperty, on ? "AccentSoft" : "Bg2");
            card.SetResourceReference(Border.BorderBrushProperty, on ? "Accent" : "Border");
            card.MouseLeftButtonUp += (_, _) => Choose(m);
            card.KeyDown += (_, e) => { if (e.Key is System.Windows.Input.Key.Enter or System.Windows.Input.Key.Space) Choose(m); };
            grid.Children.Add(card);
        }
        modeCards.Children.Add(grid);
    }

    void Choose(PerformanceMode m)
    {
        svc.Config.Mode = m; svc.Config.ModeChosenByUser = true; svc.Save(); BuildModes();
        if (svc.Controller.State == TranslatorState.Active)
            benchStatus.Text = S.Language == "ru" ? "Режим применится при следующем запуске перевода." : "The mode applies the next time translation starts.";
    }

    void BuildFiles()
    {
        files.Children.Clear();
        var m = svc.Paths.Models;
        var items = new (string Name, string Path, string Role)[]
        {
            ("Python runtime (private)", svc.Paths.Python, "runtime"),
            ("Whisper large-v3-turbo (CTranslate2 int8)", System.IO.Path.Combine(m, "asr", "whisper-large-v3-turbo", "model.bin"), "ASR"),
            ("Whisper small (CPU fallback)", System.IO.Path.Combine(m, "asr", "whisper-small", "model.bin"), "ASR"),
            ("Qwen3-4B-Instruct-2507 Q4_K_M (llama.cpp)", System.IO.Path.Combine(m, "llm", "Qwen3-4B-Instruct-2507-Q4_K_M.gguf"), "MT ru→en"),
            ("opus-mt ru-en (CTranslate2)", System.IO.Path.Combine(m, "mt", "opus-mt-ru-en", "model.bin"), "MT"),
            ("opus-mt en-ru (CTranslate2)", System.IO.Path.Combine(m, "mt", "opus-mt-en-ru", "model.bin"), "MT en→ru"),
            ("Qwen3-TTS-12Hz-0.6B-Base", System.IO.Path.Combine(m, "tts", "Qwen3-TTS-12Hz-0.6B-Base", "model.safetensors"), "TTS"),
            ("llama-server (CUDA)", System.IO.Path.Combine(m, "bin", "llama-server.exe"), "runtime"),
            ("Silero VAD v6 (ONNX)", svc.Paths.Python, "VAD"),
        };
        foreach (var (name, path, role) in items)
        {
            bool ok = File.Exists(path);
            var size = ok ? new FileInfo(path).Length : 0;
            var row = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };
            var right = Ui.Text(ok ? (size > 1 << 20 ? $"{size / (1 << 20):N0} MB" : "✓") : (S.Language == "ru" ? "нет" : "missing"), 12, ok ? "Text2" : "Warn", mono: true);
            DockPanel.SetDock(right, Dock.Right);
            row.Children.Add(right);
            row.Children.Add(Ui.Row(8, Ui.Dot(ok ? "Ok" : "Warn"), Ui.Text(name, 13), Ui.Text(role, 11, "Text3")));
            files.Children.Add(row);
        }
    }

    async void RunBenchmark(Btn b)
    {
        b.Enabled = false;
        benchStatus.Text = S.Language == "ru" ? "Тест производительности… (1–3 мин)" : "Benchmarking… (1–3 min)";
        try
        {
            var r = await Benchmark.Run(svc, m => Dispatcher.BeginInvoke(() => benchStatus.Text = m));
            benchStatus.Text = r;
            BuildModes();
        }
        catch (Exception e) { benchStatus.Text = e.Message; }
        b.Enabled = true;
    }

    public void Dispose() { }
}

/// Short on-device benchmark through the real engine (the bench module, ~1–3 min): measures this
/// PC's ASR/MT/TTS speed and recommends a mode. Results are stored in settings.
static class Benchmark
{
    public static async Task<string> Run(Services svc, Action<string> progress)
    {
        var launch = svc.Launch();
        var outFile = System.IO.Path.Combine(svc.Paths.Root, "benchmark.json");
        var psi = new ProcessStartInfo(launch.Python) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = launch.EngineDir };
        foreach (var a in new[] { "-m", "cicada_engine.bench", "--quick", "--models", launch.ModelsDir, "--out", outFile }) psi.ArgumentList.Add(a);
        psi.Environment["PYTHONPATH"] = launch.EngineDir;
        psi.Environment["PYTHONNOUSERSITE"] = "1";
        using var p = Process.Start(psi)!;
        svc.Guard.Adopt(p);
        while (await p.StandardOutput.ReadLineAsync() is { } line) progress(line);
        await p.WaitForExitAsync();
        if (p.ExitCode != 0 || !File.Exists(outFile)) throw new InvalidOperationException("benchmark failed: " + await p.StandardError.ReadToEndAsync());
        var j = JsonNode.Parse(await File.ReadAllTextAsync(outFile))!;
        var rec = j["recommended_mode"]?.ToString() ?? "balanced";
        var q = j["quick"];
        var summary = $"recommended={rec} asr_rtf={q?["asr_rtf"]} mt_ms={q?["mt_ms"]} tts_rtf={q?["tts_rtf"]} first_audio_ms={q?["first_audio_ms"]} device={j["device"]}";
        svc.Config.BenchmarkSummary = summary;
        if (!svc.Config.ModeChosenByUser) svc.Config.Mode = Modes.Parse(rec);
        svc.Save();
        return summary;
    }
}

sealed class PerformancePage : Grid, IDisposable
{
    readonly Services svc;
    readonly MainWindow win;
    readonly Dictionary<string, (TextBlock Median, TextBlock Tail, TextBlock N)> cells = [];
    readonly Waveform e2eHistory = new(120, "Accent2") { Height = 90, Mirror = false, Margin = new Thickness(0, 10, 0, 0) };
    readonly TextBlock telemetry = Ui.Text("—", 12, "Text2", mono: true, wrap: TextWrapping.Wrap);
    readonly TextBlock models = Ui.Text("—", 12, "Text2", wrap: TextWrapping.Wrap);
    int lastN = -1;

    public PerformancePage(Services svc, MainWindow win)
    {
        this.svc = svc; this.win = win;
        var grid = new System.Windows.Controls.Primitives.UniformGrid { Columns = 2 };
        foreach (var (key, label) in new[]
        {
            ("e2e_first_audio", S.T("perf.total")), ("asr", S.T("perf.asr")), ("mt", S.T("perf.mt")), ("tts_first", S.T("perf.tts")),
            ("out.e2e_first_audio", S.T("panel.outgoing")), ("in.e2e_first_audio", S.T("panel.incoming")),
        })
        {
            var med = Ui.Text("—", 26, "Text", FontWeights.SemiBold, mono: true);
            var tail = Ui.Text("", 12, "Text3", mono: true);
            var n = Ui.Text("", 11, "Text3");
            cells[key] = (med, tail, n);
            var card = Ui.Card(Ui.Col(4, Ui.Text(label, 12, "Text2", wrap: TextWrapping.Wrap), med, tail, n), 16);
            card.Margin = new Thickness(0, 0, 12, 12);
            grid.Children.Add(card);
        }
        var page = Ui.Col(0,
            PageKit.Header(S.T("perf.title"), S.Language == "ru" ? "Только реальные измерения этого сеанса: медиана, P95, P99. «—» — данных ещё нет." : "Only real measurements from this session: median, P95, P99. \"—\" means no data yet."),
            grid,
            PageKit.Section(S.Language == "ru" ? "Сквозная задержка, последние фразы" : "End-to-end latency, recent phrases", e2eHistory),
            PageKit.Section(S.Language == "ru" ? "Оборудование" : "Hardware", telemetry),
            PageKit.Section(S.Language == "ru" ? "Модели" : "Models", models));
        Children.Add(Ui.Scroll(page));
        svc.Controller.Changed += Update;
        Update();
    }

    void Update() => Dispatcher.BeginInvoke(() =>
    {
        var m = svc.Controller.LastMetrics;
        var lat = m?["latency"];
        foreach (var (k, (med, tail, n)) in cells)
        {
            var x = lat?[k];
            med.Text = x?["median_ms"] is { } v ? $"{v.GetValue<double>():F0} ms" : "—";
            tail.Text = x is null ? "" : $"P95 {x["p95_ms"]} · P99 {x["p99_ms"]} ms";
            n.Text = x is null ? "" : $"n = {x["n"]}";
        }
        if (lat?["e2e_first_audio"] is { } e && e["n"]!.GetValue<int>() != lastN)
        {
            lastN = e["n"]!.GetValue<int>();
            e2eHistory.Push(Math.Clamp(e["last_ms"]!.GetValue<double>() / 3000.0, 0, 1));
        }
        var t = m?["telemetry"];
        telemetry.Text = t is null ? "—" : t.ToJsonString(new JsonSerializerOptions { WriteIndented = false }).Replace(",\"", ",  \"");
        var st = svc.Controller.EngineStatus;
        models.Text = st is null ? "—" : $"{st["models"]?.ToJsonString()}\n{st["plan"]?.ToJsonString()}";
    });

    public void Dispose() => svc.Controller.Changed -= Update;
}

sealed class SettingsPage : Grid
{
    public SettingsPage(Services svc, MainWindow win)
    {
        var c = svc.Config;
        Switch Sw(string key, bool v, Action<bool> set) { var s = new Switch(S.T(key), v); s.Toggled += b => { set(b); svc.Save(); }; return s; }
        var lang = new Select([("ru", "Русский"), ("en", "English")], c.UiLanguage);
        lang.Changed += v => { c.UiLanguage = v ?? "ru"; S.Language = c.UiLanguage; svc.Save(); win.Rebuild(); };
        var theme = new Select([("dark", S.T("settings.dark")), ("light", S.T("settings.light"))], c.Theme);
        theme.Changed += v => { c.Theme = v ?? "dark"; svc.Save(); Theme.Apply(c.Theme != "light"); };
        var my = new Select([("ru", "Русский"), ("en", "English")], c.MyLanguage);
        var their = new Select([("en", "English"), ("ru", "Русский")], c.TheirLanguage);
        my.Changed += v => { c.MyLanguage = v ?? "ru"; c.TheirLanguage = c.MyLanguage == "ru" ? "en" : "ru"; their.SetOptions([("en", "English"), ("ru", "Русский")], c.TheirLanguage); svc.Save(); };
        their.Changed += v => { c.TheirLanguage = v ?? "en"; c.MyLanguage = c.TheirLanguage == "ru" ? "en" : "ru"; my.SetOptions([("ru", "Русский"), ("en", "English")], c.MyLanguage); svc.Save(); };
        var deleteAll = new Btn(S.T("voice.delete_all"), "danger", "trash");
        var deleted = Ui.Text("", 12, "Text3");
        deleteAll.Click += () => { var n = svc.Provisioner.DeleteUserData(); c.MyVoiceProfile = null; svc.Save(); deleted.Text = $"{n}"; };
        var left = Ui.Col(0,
            PageKit.Section(S.T("settings.languages"), PageKit.Field(S.T("settings.my_lang"), my), PageKit.Field(S.T("settings.their_lang"), their)),
            PageKit.Section(S.Language == "ru" ? "Разговор" : "Conversation",
                Sw("settings.translation_only", c.TranslationOnlyOutgoing, v => c.TranslationOnlyOutgoing = v),
                Sw("settings.mute_original", c.MuteOriginalIncoming, v => c.MuteOriginalIncoming = v),
                Sw("settings.monitor", c.MonitorMyTranslation, v => c.MonitorMyTranslation = v),
                Sw("settings.speakers", c.OnSpeakers, v => c.OnSpeakers = v),
                Sw("settings.clone_remote", c.CloneRemoteVoice, v => c.CloneRemoteVoice = v),
                Sw("settings.bargein", c.BargeIn, v => c.BargeIn = v),
                Sw("settings.ptt", c.PushToTalk, v => c.PushToTalk = v)));
        var right = Ui.Col(0,
            PageKit.Section(S.Language == "ru" ? "Интерфейс" : "Interface",
                PageKit.Field(S.T("settings.language"), lang), PageKit.Field(S.T("settings.theme"), theme),
                Sw("settings.motion", c.ReducedMotion, v => { c.ReducedMotion = v; Theme.ReducedMotion = v; })),
            PageKit.Section(S.T("settings.privacy"),
                Ui.Text(S.T("settings.privacy_note"), 12, "Text3", wrap: TextWrapping.Wrap),
                Sw("settings.save_transcripts", c.SaveTranscripts, v => c.SaveTranscripts = v),
                Ui.Row(8, deleteAll, deleted)));
        Children.Add(Ui.Scroll(Ui.Col(0, PageKit.Header(S.T("settings.title")), PageKit.TwoColumns(left, right))));
    }
}

sealed class DiagnosticsPage : Grid, IDisposable
{
    readonly Services svc;
    readonly TextBlock info = Ui.Text("", 12, "Text2", mono: true, wrap: TextWrapping.Wrap);
    readonly TextBlock procs = Ui.Text("", 12, "Text2", mono: true, wrap: TextWrapping.Wrap);
    readonly TextBlock log = Ui.Text("", 11, "Text3", mono: true, wrap: TextWrapping.Wrap);
    readonly System.Windows.Threading.DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };

    public DiagnosticsPage(Services svc)
    {
        this.svc = svc;
        var copy = new Btn(S.T("diag.copy"), "secondary", "copy");
        copy.Click += () => Clipboard.SetText(Report());
        var page = Ui.Col(0, PageKit.Header(S.T("diag.title")),
            PageKit.Section(S.Language == "ru" ? "Система" : "System", info, copy),
            PageKit.Section(S.T("diag.processes"), procs),
            PageKit.Section(S.Language == "ru" ? "Журнал" : "Log", log));
        Children.Add(Ui.Scroll(page));
        timer.Tick += (_, _) => Update();
        timer.Start();
        Update();
    }

    void Update()
    {
        var c = svc.Provisioner.Check(svc.Config.Mode);
        info.Text = string.Join("\n", new[]
        {
            $"CapyTranslate {svc.Version} · {Environment.OSVersion} · {(Environment.Is64BitProcess ? "x64" : "x86")}",
            $"Root: {svc.Paths.Root}",
            $"Models: {svc.Paths.Models}",
            $"Install: {(c.Ready ? "ready" : c.Problem)}{(c.Notes.Count > 0 ? " · " + string.Join("; ", c.Notes) : "")}",
            $"Guard: {svc.Guard.Kind}",
            $"State: {svc.Controller.State}{(svc.Controller.Error is { } e ? " · " + e : "")}",
            $"Mic AEC: {(svc.Controller.MicEchoCancelled ? "on" : "off / n.a.")} · Virtual mic: {svc.Controller.VirtualMicName ?? (CableSetup.Installed ? "installed" : "missing")}",
            $"Free disk: {Provisioner.FreeBytes(svc.Paths.Root) / (1L << 30)} GB",
            $"GPU: {gpuLine ??= SetupWizard.NvidiaSmi("name,memory.total,memory.free,driver_version") ?? "no NVIDIA GPU / nvidia-smi"}  (name, VRAM total MB, free MB, driver)",
            $"Install profile: {svc.Config.InstallProfile ?? "—"} · mode {Modes.Wire(svc.Config.Mode)}",
        });
        var lines = new List<string>();
        if (svc.Guard is JobObjectGuard job)
            foreach (var pid in job.Members())
            {
                try { using var p = Process.GetProcessById(pid); lines.Add($"{pid,7}  {p.ProcessName,-18} {p.WorkingSet64 / (1 << 20),6} MB"); }
                catch { lines.Add($"{pid,7}  (exited)"); }
            }
        procs.Text = lines.Count == 0 ? (S.Language == "ru" ? "Нет запущенных процессов CapyTranslate (кроме окна)." : "No CapyTranslate child processes running.") : string.Join("\n", lines);
        lock (Log.Tail) log.Text = string.Join("\n", Log.Tail.TakeLast(40));
    }

    string? gpuLine;

    string Report()
    {
        gpuLine = null;
        var sb = new StringBuilder();
        sb.AppendLine(info.Text).AppendLine().AppendLine(procs.Text).AppendLine();
        sb.AppendLine(svc.Controller.EngineStatus?.ToJsonString() ?? "");
        sb.AppendLine(svc.Controller.LastMetrics?["latency"]?.ToJsonString() ?? "");
        lock (Log.Tail) sb.AppendLine(string.Join("\n", Log.Tail.TakeLast(200)));
        try
        {
            var engineLog = Path.Combine(svc.Paths.Logs, "engine.log");
            if (File.Exists(engineLog))
            {
                using var fs = new FileStream(engineLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var rd = new StreamReader(fs);
                var lines = rd.ReadToEnd().Split('\n');
                sb.AppendLine().AppendLine("---- engine.log (last 150 lines) ----").AppendLine(string.Join("\n", lines.TakeLast(150)));
            }
        }
        catch (Exception e) { sb.AppendLine("engine.log: " + e.Message); }
        return sb.ToString();   // no transcripts, no audio: only timings, states and errors
    }

    public void Dispose() => timer.Stop();
}
