using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Threading;
using Cicada.Realtime;

namespace Cicada.App;

/// Everything the windows share: one config, one controller, one engine host, one job.
sealed class Services
{
    public static Services Current { get; private set; } = null!;
    public AppPaths Paths { get; }
    public AppConfig Config { get; private set; }
    public IProcessGuard Guard { get; }
    public PidRegistry Registry { get; }
    public EngineHost Host { get; }
    public TranslatorController Controller { get; }
    public Provisioner Provisioner { get; }
    public WindowsPlatform Platform { get; }
    public string Version { get; } = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0";
    public string ExeDir { get; } = AppContext.BaseDirectory;

    public Services(AppPaths paths, IProcessGuard guard, IAudioPlatform? platform = null)
    {
        Current = this;
        Paths = paths;
        paths.Ensure();
        Config = AppConfig.Load(paths.Settings);
        if (Config.LoadProblem is not null) Log.Write("settings: " + Config.LoadProblem);
        Guard = guard;
        Registry = new PidRegistry(paths.Processes);
        int stale = Registry.CleanupStale();
        if (stale > 0) Log.Write($"cleanup: ended {stale} process(es) left by a previous run");
        Host = new EngineHost(guard, Registry, Log.Write);
        Provisioner = new Provisioner(paths, Log.Write);
        Platform = new WindowsPlatform(() => Config);
        Controller = new TranslatorController(() => Config, platform ?? Platform, Host, Launch, CheckInstall, Log.Write);
        Controller.SpeakText += OnSpeakText;
    }

    public void Save() { try { Config.Save(Paths.Settings); } catch (Exception e) { Log.Write("settings save: " + e.Message); } }

    public EngineLaunch Launch()
    {
        EnsureEngineFiles();
        var py = Environment.GetEnvironmentVariable("CICADA_PYTHON") ?? Paths.Python;
        var dir = Environment.GetEnvironmentVariable("CICADA_ENGINE_DIR") ?? Paths.Engine;
        return new EngineLaunch(py, dir, Paths.Models, Paths.Data, ForceCpu: Environment.GetEnvironmentVariable("CICADA_FORCE_CPU") == "1" || Config.InstallProfile == "cpu",
            LogFile: Path.Combine(Paths.Logs, "engine.log"));
    }

    (bool, string?) CheckInstall()
    {
        EnsureEngineFiles();
        if (Environment.GetEnvironmentVariable("CICADA_PYTHON") is { } py && File.Exists(py)) return (true, null);
        var c = Provisioner.Check(Config.Mode);
        foreach (var n in c.Notes) Log.Write("install: " + n);
        return (c.Ready, c.Problem);
    }

    /// The engine's Python source is inside CapyTranslate.exe; extracted on first run of each version.
    public void EnsureEngineFiles() => ExtractEngine(Paths);

    /// Extracts the engine source embedded in CapyTranslate.exe (GUI, --provision and --selftest all use it).
    public static bool ExtractEngine(AppPaths paths)
    {
        try
        {
            var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0";
            using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("engine.zip");
            if (s is null) { Log.Write("engine: no embedded engine.zip in this build"); return false; }
            if (Provisioner.ExtractEngine(s, version + "-" + EngineStamp(), paths.Engine)) Log.Write("engine: extracted " + paths.Engine);
            return true;
        }
        catch (Exception e) { Log.Write("engine extract: " + e.Message); return false; }
    }

    static string EngineStamp()
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("engine.zip");
        return s is null ? "none" : s.Length.ToString();
    }

    public static Manifest? EmbeddedManifest()
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("manifest.json");
        return s is null ? null : Manifest.Parse(new StreamReader(s).ReadToEnd());
    }

    async void OnSpeakText(string dir, string lang, string text)
    {
        var pcm = await WindowsVoice.Speak(text, lang);
        if (pcm is null) return;
        var buf = dir == "out" ? Controller.OutgoingAudio : Controller.IncomingAudio;
        buf.Push(pcm);
        buf.MarkEnd();
        if (dir == "out" && Config.MonitorMyTranslation) { Controller.MonitorAudio.Push(pcm); Controller.MonitorAudio.MarkEnd(); }
    }
}

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        var paths = new AppPaths();
        Log.Init(paths.Logs);
        Log.Write($"CapyTranslate {Assembly.GetExecutingAssembly().GetName().Version} {Environment.OSVersion} args=[{string.Join(" ", args)}]");

        if (args.Contains("--selftest") || args.Contains("--provision")) AttachConsole(-1);   // CLI modes print to the calling console
        if (args.Contains("--selftest")) return SelfTest.Run(args, paths).GetAwaiter().GetResult();
        if (args.Contains("--provision")) return Provision.Run(args, paths).GetAwaiter().GetResult();
        if (args.Contains("--version")) { Console.WriteLine(Assembly.GetExecutingAssembly().GetName().Version); return 0; }

        using var single = new Mutex(true, @"Local\Cicada.RealtimeTranslator.Instance", out bool first);
        if (!first)
        {
            var w = Win32.FindWindow(null, "CapyTranslate");
            if (w != IntPtr.Zero) { Win32.ShowWindow(w, 9); Win32.SetForegroundWindow(w); }
            return 0;
        }

        using var guard = CreateGuard();
        var services = new Services(paths, guard);
        var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
        app.DispatcherUnhandledException += (_, e) => { Log.Write("ui exception: " + e.Exception); e.Handled = true; };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Write("fatal: " + e.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, e) => { Log.Write("task: " + e.Exception.Message); e.SetObserved(); };

        Theme.Apply(services.Config.Theme != "light");
        Theme.InstallScrollBarStyle();
        Theme.ReducedMotion = services.Config.ReducedMotion || !SystemParameters.ClientAreaAnimation;
        Cicada.Realtime.Strings.Language = services.Config.UiLanguage;

        app.Exit += (_, _) => Shutdown(services);
        // First run (or an incomplete install): the CPU/GPU choice and the download come before the app.
        services.EnsureEngineFiles();
        bool needInstall = !services.Provisioner.Check(services.Config.Mode).Ready || args.Contains("--install-preview");
        if (Environment.GetEnvironmentVariable("CICADA_PYTHON") is { } devPy && File.Exists(devPy)) needInstall = args.Contains("--install-preview");
        if (needInstall)
        {
            app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var install = new InstallWindow(services, preview: args.Contains("--install-preview"),
                previewProgress: Array.IndexOf(args, "--install-preview") is var ip and >= 0 && ip + 1 < args.Length && args[ip + 1] == "progress");
            install.Finished += ok =>
            {
                if (!ok) { app.Shutdown(); return; }
                var main = new MainWindow(services);
                app.MainWindow = main;
                app.ShutdownMode = ShutdownMode.OnMainWindowClose;
                main.Show();
            };
            return app.Run(install);
        }
        return app.Run(new MainWindow(services));
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);

    static IProcessGuard CreateGuard()
    {
        try { return new JobObjectGuard(); }
        catch (Exception e) { Log.Write("job object unavailable: " + e.Message); return new NoGuard(); }
    }

    /// Closing the window: STOP (graceful) with a bounded wait, then the job handle closes and the
    /// kernel ends anything that is still running.
    public static void Shutdown(Services s)
    {
        try
        {
            var t = s.Controller.Stop();
            if (!t.Wait(TimeSpan.FromSeconds(8))) Log.Write("shutdown: stop timed out; the job object ends the rest");
            s.Host.Stop(TimeSpan.FromSeconds(1)).Wait(TimeSpan.FromSeconds(3));
        }
        catch (Exception e) { Log.Write("shutdown: " + e.Message); }
        Log.Write("exit");
    }
}

/// Headless end-to-end check used by CI and the Diagnostics page: the real engine and the real
/// controller, with WAV files as the microphone and the call, both directions, repeated START/STOP,
/// and a check that STOP leaves no engine process behind.
/// CapyTranslate.exe --selftest --mine ru.wav --theirs en.wav [--rounds 3] [--report out.json] [--hold]
static class SelfTest
{
    public static async Task<int> Run(string[] args, AppPaths paths)
    {
        string? Arg(string n) { int i = Array.IndexOf(args, n); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
        var report = new JsonObject { ["version"] = Assembly.GetExecutingAssembly().GetName().Version?.ToString(), ["os"] = Environment.OSVersion.ToString(), ["started"] = DateTime.UtcNow };
        var rounds = new JsonArray();
        report["rounds"] = rounds;
        int code = 0;
        using var guard = new JobObjectGuard();
        report["guard"] = guard.Kind;
        try
        {
            var mine = Load(Arg("--mine") ?? throw new ArgumentException("--mine wav required"));
            var theirs = Load(Arg("--theirs") ?? throw new ArgumentException("--theirs wav required"));
            int n = int.TryParse(Arg("--rounds"), out var r) ? r : 2;
            var timeout = TimeSpan.FromMinutes(double.TryParse(Arg("--timeout-min"), out var tm) ? tm : 15);
            for (int round = 0; round < n; round++)
            {
                var platform = new FilePlatform(mine, theirs, 0.5);
                var services = new Services(paths, guard, platform);
                services.Config.Mode = Modes.Parse(Arg("--mode") ?? "ultra_fast");
                var ctl = services.Controller;
                var subs = new List<SubtitleEvent>();
                var errors = new List<string>();
                ctl.Subtitle += s => { lock (subs) subs.Add(s); };
                var okTr = new Dictionary<string, int> { ["out"] = 0, ["in"] = 0 };
                var spokenEnd = new Dictionary<string, int> { ["out"] = 0, ["in"] = 0 };
                var lastEvent = DateTime.UtcNow;
                ctl.EngineEvent += (d, e) =>
                {
                    var t = e["type"]?.ToString();
                    lock (errors)
                    {
                        lastEvent = DateTime.UtcNow;
                        if (t == "error") errors.Add($"{d}: {e["message"]}");
                        if (t == "translation" && e["ok"]?.GetValue<bool>() == true) okTr[d]++;
                        if (t is "audio_end" or "speak_text") spokenEnd[d]++;
                    }
                };
                var sw = Stopwatch.StartNew();
                var ok = await ctl.Start();
                var startMs = sw.ElapsedMilliseconds;
                var row = new JsonObject
                {
                    ["round"] = round, ["started"] = ok, ["start_ms"] = startMs, ["error"] = ctl.Error,
                    ["steps"] = new JsonArray(ctl.Steps.Select(s => (JsonNode)new JsonObject { ["step"] = s.Key, ["status"] = s.Status.ToString(), ["ms"] = (long)s.Elapsed.TotalMilliseconds, ["detail"] = s.Detail }).ToArray()),
                    ["engine_status"] = ctl.EngineStatus?.DeepClone(),
                };
                rounds.Add(row);
                if (!ok) { code = 2; break; }
                int? enginePid = services.Host.Pid;
                row["job_members"] = new JsonArray(guard.Members().Select(p => (JsonNode)p).ToArray());
                if (args.Contains("--hold"))
                {
                    Console.WriteLine($"HOLDING engine pid {enginePid}");
                    File.WriteAllText(Path.Combine(paths.Root, "selftest-hold.json"), JsonSerializer.Serialize(new { pid = Environment.ProcessId, engine = enginePid, members = guard.Members() }));
                    await Task.Delay(Timeout.Infinite);
                }
                var deadline = DateTime.UtcNow + timeout;
                while (DateTime.UtcNow < deadline)
                {
                    var outs = platform.Outputs_.ToList();
                    bool complete;
                    // Done only when every accepted translation in both directions has been spoken to the
                    // end (audio_end), playback has drained, and the engine has been quiet for 3 s.
                    lock (errors) complete = okTr["out"] > 0 && okTr["in"] > 0 && spokenEnd["out"] >= okTr["out"] && spokenEnd["in"] >= okTr["in"]
                        && (DateTime.UtcNow - lastEvent).TotalSeconds > 3;
                    if (complete && outs.Any(o => o.Name == "mem:cable" && o.SpeechSeconds > 1) && outs.Any(o => o.Name != "mem:cable" && o.SpeechSeconds > 1)
                        && ctl.IncomingAudio.Backlog == 0 && ctl.OutgoingAudio.Backlog == 0 && !ctl.IncomingAudio.IsPlaying && !ctl.OutgoingAudio.IsPlaying) break;
                    await Task.Delay(500);
                }
                string Tr(string d) { lock (subs) return string.Join(" ", subs.Where(s => s.Direction == d && s.Kind == "translation" && s.Ok).Select(s => s.Text)); }
                string Src(string d) { lock (subs) return string.Join(" ", subs.Where(s => s.Direction == d && s.Kind == "source").Select(s => s.Text)); }
                var cable = platform.Outputs_.FirstOrDefault(o => o.Name == "mem:cable");
                var phones = platform.Outputs_.FirstOrDefault(o => o.Name != "mem:cable");
                JsonNode? metrics = null;
                try { metrics = await services.Host.Client!.Metrics(); } catch { }
                row["outgoing"] = new JsonObject { ["source"] = Src("out"), ["translation"] = Tr("out"), ["speech_s"] = Math.Round(cable?.SpeechSeconds ?? 0, 2) };
                row["incoming"] = new JsonObject { ["source"] = Src("in"), ["translation"] = Tr("in"), ["speech_s"] = Math.Round(phones?.SpeechSeconds ?? 0, 2) };
                row["metrics"] = metrics?["latency"]?.DeepClone();
                row["engine_errors"] = new JsonArray(errors.Select(e => (JsonNode)e).ToArray());
                if (Args(args, "--save-audio") is { } dir)
                {
                    Directory.CreateDirectory(dir);
                    if (cable is not null) File.WriteAllBytes(Path.Combine(dir, $"round{round}-outgoing-en.wav"), Pcm.Wav(Pcm.ToShort(cable.Played), 24000));
                    if (phones is not null) File.WriteAllBytes(Path.Combine(dir, $"round{round}-incoming-ru.wav"), Pcm.Wav(Pcm.ToShort(phones.Played), 24000));
                }
                bool spoken = (cable?.SpeechSeconds ?? 0) > 1 && (phones?.SpeechSeconds ?? 0) > 1;
                sw.Restart();
                await ctl.Stop();
                row["stop_ms"] = sw.ElapsedMilliseconds;
                // Windows needs a moment to tear an exited process down; give it up to 10 s and record how long.
                var waitGone = Stopwatch.StartNew();
                bool Alive() => (enginePid is not null && Process.GetProcesses().Any(p => p.Id == enginePid)) || guard.Members().Length > 0;
                while (Alive() && waitGone.ElapsedMilliseconds < 10_000) await Task.Delay(100);
                bool gone = !Alive();
                row["engine_process_gone"] = gone;
                row["engine_gone_after_ms"] = waitGone.ElapsedMilliseconds;
                row["job_members_after_stop"] = new JsonArray(guard.Members().Select(p => (JsonNode)p).ToArray());
                row["ok"] = spoken && gone && ctl.State == TranslatorState.Idle;
                Console.WriteLine($"round {round}: start {startMs} ms, out \"{Tr("out")}\", in \"{Tr("in")}\", spoken={spoken}, engine gone={gone}");
                if (!(bool)row["ok"]!) code = 3;
            }
        }
        catch (Exception e) { report["exception"] = e.ToString(); code = 1; }
        report["exit_code"] = code;
        var outPath = Arg("--report") ?? Path.Combine(paths.Root, "selftest-report.json");
        File.WriteAllText(outPath, report.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"selftest exit {code}, report {outPath}");
        return code;
    }

    static string? Args(string[] a, string n) { int i = Array.IndexOf(a, n); return i >= 0 && i + 1 < a.Length ? a[i + 1] : null; }

    static float[] Load(string path)
    {
        var (f, rate) = Pcm.ReadWav(File.ReadAllBytes(path));
        return rate == 16000 ? f : new Resampler(rate, 16000).Process(f);
    }
}

/// Silent install of the AI runtime and models (CI, IT deployment), same code as the setup wizard:
/// CapyTranslate.exe --provision [--manifest m.json] [--offline DIR] [--groups core,asr-cpu,...] [--report r.json]
static class Provision
{
    public static async Task<int> Run(string[] args, AppPaths paths)
    {
        string? Arg(string n) { int i = Array.IndexOf(args, n); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
        paths.Ensure();
        var prov = new Provisioner(paths, Log.Write);
        var offline = Arg("--offline") ?? Provisioner.FindOfflinePackage(AppContext.BaseDirectory, m => Console.WriteLine(m));
        var mpath = Arg("--manifest") ?? (offline is not null ? Path.Combine(offline, "manifest.json") : null);
        var manifest = mpath is not null ? Manifest.Parse(File.ReadAllText(mpath)) : Services.EmbeddedManifest();
        var report = new JsonObject { ["offline"] = offline, ["manifest"] = mpath ?? "embedded" };
        if (manifest is null) { Console.WriteLine("no manifest"); return 2; }
        var groups = Arg("--groups")?.Split(',').ToHashSet() ?? (Arg("--profile") is { } prof ? InstallProfiles.Groups(prof).ToHashSet() : null);
        var comps = manifest.Components.Where(c => groups is null || groups.Contains(c.Group)).ToList();
        var sw = Stopwatch.StartNew();
        using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromHours(3) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("CapyTranslate-Setup/2");
        int done = 0;
        try
        {
            foreach (var c in comps)
            {
                try { await prov.Install(c, offline, http, null, default); }
                catch (Exception e) { report["failed_component"] = c.Id; report["failed_url"] = c.Url; throw new InvalidOperationException($"{c.Id}: {e.Message}", e); }
                Console.WriteLine($"[{++done}/{comps.Count}] {c.Id} ok");
            }
            var (code, output) = await prov.InstallWheels(Path.Combine(paths.Runtime, "wheels"), manifest.PipRequirements, default);
            Console.WriteLine(output.Length > 2000 ? output[^2000..] : output);
            if (code != 0) throw new InvalidOperationException($"pip exited {code}");
            var post = new Manifest { PostInstall = manifest.PostInstall.Where(a => groups is null || groups.Contains("mt-src") || !string.Join(" ", a).Contains("mt-src")).ToList() };
            var (pc, po) = await prov.RunPostInstall(post, default);
            report["engine_extracted"] = Services.ExtractEngine(paths);
            if (pc != 0) throw new InvalidOperationException("post-install: " + po);
            var chk = prov.Check(PerformanceMode.UltraFast);
            report["ready_ultra_fast"] = chk.Ready;
            report["problem"] = chk.Problem;
            report["notes"] = new JsonArray(chk.Notes.Select(n => (JsonNode)n).ToArray());
            report["components"] = done;
            report["seconds"] = Math.Round(sw.Elapsed.TotalSeconds);
            Console.WriteLine($"provisioned {done} components in {sw.Elapsed.TotalSeconds:F0}s; ready={chk.Ready} {chk.Problem}");
            File.WriteAllText(Arg("--report") ?? Path.Combine(paths.Root, "provision-report.json"), report.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            return chk.Ready ? 0 : 3;
        }
        catch (Exception e)
        {
            report["exception"] = e.ToString();
            File.WriteAllText(Arg("--report") ?? Path.Combine(paths.Root, "provision-report.json"), report.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine("provision failed: " + e.Message);
            return 1;
        }
    }
}
