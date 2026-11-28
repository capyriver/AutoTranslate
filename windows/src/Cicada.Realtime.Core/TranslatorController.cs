using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Cicada.Realtime;

public enum TranslatorState { Idle, Starting, Active, Stopping, Error }
public enum StepStatus { Pending, Running, Done, Warning, Failed }

public sealed class StartStep(string key)
{
    public string Key { get; } = key;
    public StepStatus Status { get; set; }
    public string Detail { get; set; } = "";
    public TimeSpan Elapsed { get; set; }
}

public sealed record SubtitleEvent(string Direction, string Kind, string Text, int Seg, bool Final, IReadOnlyList<string> Uncertain, bool Ok);

/// The one-button lifecycle. START runs the eleven steps in order and only reports Active after
/// both pipelines answered and the models are warm; STOP tears everything down in reverse and is
/// safe to call at any moment (including during START, twice, or after an error).
public sealed class TranslatorController
{
    public static readonly string[] StepKeys =
    [
        "step.hardware", "step.models", "step.runtime", "step.load", "step.cuda", "step.audio", "step.vmic",
        "step.warmup", "step.devices", "step.pipelines", "step.active",
    ];

    readonly Func<AppConfig> config;
    readonly IAudioPlatform platform;
    readonly EngineHost host;
    readonly Func<EngineLaunch> launch;
    readonly Func<(bool Ok, string? Problem)> checkInstall;
    readonly Action<string> log;
    readonly SemaphoreSlim gate = new(1, 1);
    CancellationTokenSource? startCts;

    StreamSession? outStream, inStream;
    IAudioInput? mic, remote;
    IAudioOutput? cableOut, phonesOut, monitorOut;
    ISessionVolume? remoteVolume;
    Timer? pump;
    bool outgoingSpeaking;

    public JitterBuffer OutgoingAudio { get; } = new(24000);   // my translated voice -> virtual mic
    public JitterBuffer IncomingAudio { get; } = new(24000);   // their translated voice -> headphones
    public JitterBuffer MonitorAudio { get; } = new(24000);    // optional: hear my own translation

    public TranslatorState State { get; private set; } = TranslatorState.Idle;
    public List<StartStep> Steps { get; } = StepKeys.Select(k => new StartStep(k)).ToList();
    public string? Error { get; private set; }
    public string? Warning { get; private set; }
    public JsonNode? EngineStatus { get; private set; }
    public JsonNode? LastMetrics { get; private set; }
    public double MicLevel { get; private set; }
    public double RemoteLevel { get; private set; }
    public bool MicEchoCancelled { get; private set; }
    public string? VirtualMicName { get; private set; }

    public event Action? Changed;
    public event Action<SubtitleEvent>? Subtitle;
    public event Action<string, JsonObject>? EngineEvent;
    public event Action<string, string, string>? SpeakText;   // dir, lang, text: Windows voice fallback

    public TranslatorController(Func<AppConfig> config, IAudioPlatform platform, EngineHost host, Func<EngineLaunch> launch,
        Func<(bool, string?)> checkInstall, Action<string>? log = null)
    {
        this.config = config; this.platform = platform; this.host = host; this.launch = launch; this.checkInstall = checkInstall;
        this.log = log ?? (_ => { });
    }

    void Set(TranslatorState s) { State = s; Changed?.Invoke(); }

    async Task Step(int i, Func<StartStep, Task> body, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var st = Steps[i];
        st.Status = StepStatus.Running;
        Changed?.Invoke();
        var sw = Stopwatch.StartNew();
        try
        {
            await body(st);
            if (st.Status == StepStatus.Running) st.Status = StepStatus.Done;
        }
        catch
        {
            st.Status = StepStatus.Failed;
            throw;
        }
        finally
        {
            st.Elapsed = sw.Elapsed;
            log($"start: {st.Key} {st.Status} {sw.ElapsedMilliseconds} ms {st.Detail}");
            Changed?.Invoke();
        }
    }

    Task<bool>? startTask;

    public async Task<bool> Start()
    {
        await gate.WaitAsync();
        try
        {
            if (State == TranslatorState.Active) return true;
            if (State == TranslatorState.Starting && startTask is not null) { var t = startTask; gate.Release(); try { return await t; } finally { await gate.WaitAsync(); } }
            foreach (var s in Steps) { s.Status = StepStatus.Pending; s.Detail = ""; s.Elapsed = TimeSpan.Zero; }
            Error = Warning = null;
            startCts = new CancellationTokenSource();
            Set(TranslatorState.Starting);
            startTask = RunStart(startCts.Token);
        }
        finally { gate.Release(); }
        return await startTask;
    }

    async Task<bool> RunStart(CancellationToken ct)
    {
        await Task.Yield();
        var cfg = config();
        try
        {
            await Step(0, async s =>
            {
                var ins = platform.Inputs();
                var outs = platform.Outputs();
                if (ins.Count == 0) throw new UserFacingException("err.device_gone", "no microphone");
                if (outs.Count == 0) throw new UserFacingException("err.device_gone", "no output device");
                s.Detail = $"{ins.Count} inputs, {outs.Count} outputs";
                await Task.CompletedTask;
            }, ct);

            await Step(1, async s =>
            {
                var (ok, problem) = checkInstall();
                if (!ok) throw new UserFacingException(problem?.StartsWith("runtime") == true ? "err.no_runtime" : "err.no_models", problem ?? "");
                s.Detail = "verified";
                await Task.CompletedTask;
            }, ct);

            EngineClient client = null!;
            await Step(2, async s =>
            {
                client = await host.Start(launch(), ct);
                s.Detail = $"pid {host.Pid}";
            }, ct);

            await Step(3, async s =>
            {
                // Up to two attempts: if the GPU faults while loading (CUDA errors poison the whole
                // engine process), restart the engine in safe GPU mode (Windows voice) and load again.
                for (int attempt = 0; ; attempt++)
                {
                    using var poll = new CancellationTokenSource();
                    var c = client;
                    var watcher = Task.Run(async () =>
                    {
                        while (!poll.IsCancellationRequested)
                        {
                            try
                            {
                                var st = await c.Status(poll.Token);
                                if (st["progress"] is JsonArray p && p.Count > 0)
                                {
                                    s.Detail = p[^1]?["detail"]?.ToString() ?? "";
                                    Changed?.Invoke();
                                }
                            }
                            catch { }
                            try { await Task.Delay(400, poll.Token); } catch { }
                        }
                    });
                    var status = await c.Load(cfg.Mode, true, ct);
                    poll.Cancel();
                    await watcher;
                    EngineStatus = status;
                    if (status["state"]?.ToString() == "ready")
                    {
                        var m = status["models"];
                        s.Detail = $"{m?["asr"]} · {m?["mt"]} · {m?["tts"]}";
                        if (status["safe_gpu"]?.GetValue<bool>() == true) { Warning = Strings.T("warn.safe_gpu"); s.Status = StepStatus.Warning; }
                        break;
                    }
                    var errors = string.Join("; ", (status["errors"] as JsonArray)?.Select(e => e?.ToString()?.Split('\n')[0]) ?? []);
                    if (status["error_kind"]?.ToString() == "cuda_fault" && attempt == 0)
                    {
                        log($"start: GPU fault while loading ({errors}); restarting the engine in safe GPU mode");
                        s.Detail = Strings.T("warn.safe_gpu_restart");
                        Changed?.Invoke();
                        await host.Stop();
                        var l = launch();
                        var env = new Dictionary<string, string>(l.ExtraEnv ?? new Dictionary<string, string>()) { ["CICADA_SAFE_GPU"] = "1" };
                        client = await host.Start(l with { ExtraEnv = env }, ct);
                        continue;
                    }
                    throw new UserFacingException("err.load", errors);
                }
            }, ct);

            await Step(4, async s =>
            {
                var hw = EngineStatus?["hardware"];
                bool cuda = hw?["cuda"]?.GetValue<bool>() == true;
                s.Detail = cuda ? $"{hw?["gpu"]} · {hw?["vram_total_mb"]} MB · CUDA {hw?["torch_cuda"]}" : "CUDA not available: CPU inference";
                if (!cuda) s.Status = StepStatus.Warning;
                await Task.CompletedTask;
            }, ct);

            await Step(5, async s =>
            {
                OutgoingAudio.Clear(); IncomingAudio.Clear(); MonitorAudio.Clear();
                IncomingAudio.Volume = cfg.TranslatedVolume;
                OutgoingAudio.Volume = cfg.OutgoingVolume;
                MonitorAudio.Volume = cfg.TranslatedVolume * 0.8;
                s.Detail = "24 kHz render, 16 kHz capture, 10 ms packets";
                await Task.CompletedTask;
            }, ct);

            AudioDevice? cable = null;
            await Step(6, async s =>
            {
                cable = cfg.VirtualMicId is { } id ? platform.Outputs().FirstOrDefault(d => d.Id == id) : platform.VirtualMic();
                cable ??= platform.VirtualMic();
                VirtualMicName = cable?.Name;
                if (cable is null)
                {
                    s.Status = StepStatus.Warning;
                    s.Detail = Strings.T("err.no_vmic");
                    Warning = Strings.T("err.no_vmic");
                }
                else s.Detail = cable.Name;
                await Task.CompletedTask;
            }, ct);

            await Step(7, async s =>
            {
                var warm = (EngineStatus?["progress"] as JsonArray)?.Where(p => p?["step"]?.ToString() == "warmup")
                    .Select(p => $"{p?["status"]} {p?["detail"]}") ?? [];
                s.Detail = string.Join(", ", warm);
                await Task.CompletedTask;
            }, ct);

            await Step(8, async s =>
            {
                mic = platform.OpenMicrophone(cfg.MicrophoneId);
                remote = platform.OpenRemoteCapture(cfg.RemoteApp);
                phonesOut = platform.OpenOutput(cfg.HeadphonesId, IncomingAudio);
                if (cable is not null) cableOut = platform.OpenOutput(cable.Id, OutgoingAudio);
                // Always open: "hear my own translation" can be switched on while translating (the
                // pushes are gated by the live setting; an empty buffer renders silence).
                monitorOut = platform.OpenOutput(cfg.HeadphonesId, MonitorAudio);
                remoteVolume = platform.RemoteVolume(cfg.RemoteApp);
                remoteVolume?.Set(cfg.MuteOriginalIncoming ? 0 : cfg.OriginalVolume);
                s.Detail = $"{mic.Name} → {cable?.Name ?? "—"} · {remote.Name} → {phonesOut.Name}";
                await Task.CompletedTask;
            }, ct);

            await Step(9, async s =>
            {
                var readyOut = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var readyIn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                outStream = client.OpenStream("out", cfg.MyLanguage, cfg.TheirLanguage, cfg.Mode, cfg.MyVoiceProfile, autoVoice: true, cfg.VoiceSpeed, cfg.VoicePitch);
                inStream = client.OpenStream("in", cfg.TheirLanguage, cfg.MyLanguage, cfg.Mode, null, autoVoice: cfg.CloneRemoteVoice);
                Wire(outStream, OutgoingAudio, readyOut, cfg);
                Wire(inStream, IncomingAudio, readyIn, cfg);
                await outStream.Connect(ct);
                await inStream.Connect(ct);
                using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
                t.CancelAfter(TimeSpan.FromSeconds(10));
                await Task.WhenAll(readyOut.Task, readyIn.Task).WaitAsync(t.Token);

                mic.Samples += OnMic;
                remote.Samples += OnRemote;
                mic.Ended += why => { if (why is not null) Fail("err.device_gone", why); };
                remote.Ended += why => { if (why is not null) Fail("err.device_gone", why); };
                phonesOut.Start();
                cableOut?.Start();
                monitorOut?.Start();
                mic.Start();
                remote.Start();
                MicEchoCancelled = mic.EchoCancelled;
                s.Detail = $"{cfg.MyLanguage}→{cfg.TheirLanguage} · {cfg.TheirLanguage}→{cfg.MyLanguage}" + (MicEchoCancelled ? " · AEC" : "");
            }, ct);

            await Step(10, async s =>
            {
                pump = new Timer(_ => Pump(), null, 250, 250);
                s.Detail = Modes.Wire(cfg.Mode);
                await Task.CompletedTask;
            }, ct);

            Set(TranslatorState.Active);
            return true;
        }
        catch (Exception e)
        {
            var key = e is UserFacingException u ? u.Key : e is EngineMissingException ? "err.no_runtime" : e is OperationCanceledException ? null : "err.engine";
            log($"start failed: {e}");
            await Teardown();
            if (key is null) { Set(TranslatorState.Idle); return false; }
            Error = Strings.T(key) + (e is UserFacingException { Detail.Length: > 0 } uf ? $" ({uf.Detail})" : e is EngineStartException es ? $" ({es.Message})" : "");
            Set(TranslatorState.Error);
            return false;
        }
    }

    void Wire(StreamSession s, JitterBuffer audio, TaskCompletionSource ready, AppConfig cfg)
    {
        var dir = s.Direction;
        s.Event += e =>
        {
            var type = e["type"]?.ToString();
            switch (type)
            {
                case "ready": ready.TrySetResult(); break;
                case "partial":
                    Subtitle?.Invoke(new(dir, "partial", e["text"]?.ToString() ?? "", -1, false, [], true)); break;
                case "source":
                    Subtitle?.Invoke(new(dir, "source", e["text"]?.ToString() ?? "", e["seg"]?.GetValue<int>() ?? 0, e["final"]?.GetValue<bool>() == true,
                        (e["uncertain"] as JsonArray)?.Select(x => x?.ToString() ?? "").ToList() ?? [], true)); break;
                case "translation":
                    Subtitle?.Invoke(new(dir, "translation", e["text"]?.ToString() ?? "", e["seg"]?.GetValue<int>() ?? 0, true, [], e["ok"]?.GetValue<bool>() == true)); break;
                case "vad":
                    if (dir == "out")
                    {
                        outgoingSpeaking = e["speaking"]?.GetValue<bool>() == true;
                        // Barge-in: while I talk, their translation plays quieter (never dropped).
                        IncomingAudio.Volume = cfg.BargeIn && outgoingSpeaking ? cfg.TranslatedVolume * 0.35 : cfg.TranslatedVolume;
                    }
                    break;
                case "audio_end":
                    audio.MarkEnd();
                    if (dir == "out") MonitorAudio.MarkEnd();
                    break;
                case "speak_text":
                    SpeakText?.Invoke(dir, e["lang"]?.ToString() ?? "", e["text"]?.ToString() ?? ""); break;
            }
            EngineEvent?.Invoke(dir, e);
        };
        s.Audio += (seg, seq, pcm) =>
        {
            var samples = Pcm.FromBytes(pcm);
            audio.Push(samples);
            if (dir == "out" && cfg.MonitorMyTranslation) MonitorAudio.Push(samples);
        };
        s.Closed += why => { if (State == TranslatorState.Active) Fail("err.engine", why ?? "stream closed"); };
    }

    readonly Agc agc = new();
    void OnMic(short[] pcm)
    {
        MicLevel = 0.7 * MicLevel + 0.3 * Pcm.Rms(pcm);
        var cfg = config();
        if (cfg.PushToTalk && !platform.PushToTalkDown())
        {
            outStream?.SendPcm(new short[pcm.Length]);   // keep the clock running, send silence
            return;
        }
        var f = Pcm.ToFloat(pcm);
        agc.Process(f);
        outStream?.SendPcm(Pcm.ToShort(f));
    }

    void OnRemote(short[] pcm)
    {
        RemoteLevel = 0.7 * RemoteLevel + 0.3 * Pcm.Rms(pcm);
        inStream?.SendPcm(pcm);
    }

    int pumpTick;
    void Pump()
    {
        try
        {
            outStream?.Control(new { type = "backlog", seconds = OutgoingAudio.Backlog });
            inStream?.Control(new { type = "backlog", seconds = IncomingAudio.Backlog });
            // On speakers without echo cancellation their translation would leak into my mic: pause
            // it while that plays. With headphones (the default) the mic always stays open, so I'm
            // translated even while they talk; the engine's text-echo guard still catches bleed.
            if (config().OnSpeakers && !MicEchoCancelled && IncomingAudio.IsPlaying) outStream?.Control(new { type = "gate", seconds = 0.35 });
            if (host is { Running: false } && State == TranslatorState.Active) { Fail("err.engine", "engine process exited"); return; }
            if (++pumpTick % 4 == 0 && host.Client is { } c)
            {
                _ = Task.Run(async () =>
                {
                    try { LastMetrics = await c.Metrics(); Changed?.Invoke(); } catch { }
                });
            }
            Changed?.Invoke();
        }
        catch (Exception e) { log($"pump: {e.Message}"); }
    }

    void Fail(string key, string detail)
    {
        if (State != TranslatorState.Active) return;
        log($"failure: {key} {detail}");
        _ = Task.Run(async () =>
        {
            await gate.WaitAsync();
            try
            {
                if (State != TranslatorState.Active) return;
                Set(TranslatorState.Stopping);
                await Teardown();
                Error = Strings.T(key) + $" ({detail})";
                Set(TranslatorState.Error);
            }
            finally { gate.Release(); }
        });
    }

    public async Task Stop()
    {
        startCts?.Cancel();
        // A START in progress cleans up after itself when cancelled; wait for it to finish first.
        if (startTask is { IsCompleted: false } running) { try { await running; } catch { } }
        await gate.WaitAsync();
        try
        {
            if (State == TranslatorState.Idle) return;
            Set(TranslatorState.Stopping);
            await Teardown();
            Error = null;
            foreach (var s in Steps) { s.Status = StepStatus.Pending; s.Detail = ""; }
            Set(TranslatorState.Idle);
        }
        finally { gate.Release(); }
    }

    /// Everything START may have created, in reverse; each piece independently (one failing
    /// doesn't leave the rest running).
    async Task Teardown()
    {
        pump?.Dispose(); pump = null;
        void Safe(Action a) { try { a(); } catch (Exception e) { log($"teardown: {e.Message}"); } }
        if (mic is not null) { mic.Samples -= OnMic; Safe(mic.Stop); Safe(mic.Dispose); mic = null; }
        if (remote is not null) { remote.Samples -= OnRemote; Safe(remote.Stop); Safe(remote.Dispose); remote = null; }
        foreach (var s in new[] { outStream, inStream })
            if (s is not null) { try { await s.DisposeAsync(); } catch { } }
        outStream = inStream = null;
        foreach (var o in new[] { cableOut, phonesOut, monitorOut })
            if (o is not null) { Safe(o.Stop); Safe(o.Dispose); }
        cableOut = phonesOut = monitorOut = null;
        Safe(() => remoteVolume?.Restore()); remoteVolume = null;
        OutgoingAudio.Clear(); IncomingAudio.Clear(); MonitorAudio.Clear();
        try { await host.Stop(); } catch (Exception e) { log($"teardown engine: {e.Message}"); }
        MicLevel = RemoteLevel = 0;
        LastMetrics = null;
    }
}

public sealed class UserFacingException(string key, string detail) : Exception(key)
{
    public string Key { get; } = key;
    public string Detail { get; } = detail;
}
