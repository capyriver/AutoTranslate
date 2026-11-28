using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cicada.Realtime;

// Console test runner. Unit tests always run; the engine integration tests run when
// CICADA_TEST_PYTHON, CICADA_TEST_ENGINE and CICADA_TEST_MODELS point at a real engine
// (and CICADA_TEST_FLEURS at FLEURS for speech clips). Writes a JSON report if CICADA_TEST_REPORT is set.

var results = new List<(string Name, bool Ok, string Detail, double Ms)>();

async Task Test(string name, Func<Task> body)
{
    var sw = Stopwatch.StartNew();
    try { await body(); results.Add((name, true, "", sw.Elapsed.TotalMilliseconds)); Console.WriteLine($"  ok   {name} ({sw.ElapsedMilliseconds} ms)"); }
    catch (SkipException s) { results.Add((name, true, "skipped: " + s.Message, 0)); Console.WriteLine($"  skip {name}: {s.Message}"); }
    catch (Exception e) { results.Add((name, false, e.ToString(), sw.Elapsed.TotalMilliseconds)); Console.WriteLine($"  FAIL {name}: {e.Message}"); }
}

void Assert(bool c, string what) { if (!c) throw new Exception("assertion failed: " + what); }

string Tmp() { var d = Path.Combine(Path.GetTempPath(), "cicada-test-" + Guid.NewGuid().ToString("N")[..8]); Directory.CreateDirectory(d); return d; }

Console.WriteLine("Cicada.Realtime tests");

// ---------------------------------------------------------------- config
await Test("config: defaults and round trip", async () =>
{
    var dir = Tmp(); var p = Path.Combine(dir, "settings.json");
    var c = AppConfig.Load(p);
    Assert(c.MyLanguage == "ru" && c.TheirLanguage == "en" && c.Mode == PerformanceMode.UltraFast && !c.Telemetry, "defaults");
    c.Mode = PerformanceMode.MaxQuality; c.OriginalVolume = 0.2; c.Save(p);
    var d = AppConfig.Load(p);
    Assert(d.Mode == PerformanceMode.MaxQuality && Math.Abs(d.OriginalVolume - 0.2) < 1e-9, "round trip");
    await Task.CompletedTask;
});

await Test("config: invalid values repaired, corrupt file survives", async () =>
{
    var dir = Tmp(); var p = Path.Combine(dir, "settings.json");
    File.WriteAllText(p, """{"UiLanguage":"de","MyLanguage":"en","TheirLanguage":"en","OriginalVolume":7,"VoiceSpeed":-1,"Telemetry":true}""");
    var c = AppConfig.Load(p);
    Assert(c.UiLanguage == "ru" && c.TheirLanguage == "ru" && c.OriginalVolume == 1 && c.VoiceSpeed == 0.75 && !c.Telemetry, "repaired");
    Assert(c.LoadProblem?.Contains("repaired") == true, "reported");
    File.WriteAllText(p, "{ not json");
    var d = AppConfig.Load(p);
    Assert(d.Mode == PerformanceMode.UltraFast && File.Exists(Path.Combine(dir, "settings.bad.json")), "corrupt kept aside");
    await Task.CompletedTask;
});

// ---------------------------------------------------------------- strings
await Test("strings: every key exists in Russian and English", async () =>
{
    var missingRu = Strings.En.Keys.Except(Strings.Ru.Keys).ToList();
    var missingEn = Strings.Ru.Keys.Except(Strings.En.Keys).ToList();
    Assert(missingRu.Count == 0, "ru missing " + string.Join(",", missingRu));
    Assert(missingEn.Count == 0, "en missing " + string.Join(",", missingEn));
    foreach (var k in TranslatorController.StepKeys) Assert(Strings.En.ContainsKey(k), k);
    await Task.CompletedTask;
});

// ---------------------------------------------------------------- dsp
await Test("resampler: 48k sine -> 16k keeps frequency and level, chunked == whole", async () =>
{
    int n = 48000;
    var x = Enumerable.Range(0, n).Select(i => (float)(0.5 * Math.Sin(2 * Math.PI * 440 * i / 48000.0))).ToArray();
    var r = new Resampler(48000, 16000);
    var outp = new List<float>();
    for (int i = 0; i < n; i += 480) outp.AddRange(r.Process(x.AsSpan(i, 480)));
    Assert(Math.Abs(outp.Count - 16000) < 20, $"length {outp.Count}");
    var rms = Pcm.Rms(outp.Skip(100).Take(15000).ToArray());
    Assert(Math.Abs(rms - 0.5 / Math.Sqrt(2)) < 0.02, $"rms {rms}");
    int zc = 0; for (int i = 101; i < 15100; i++) if (outp[i - 1] < 0 && outp[i] >= 0) zc++;
    Assert(Math.Abs(zc - 440 * 15000 / 16000.0) < 5, $"zero crossings {zc}");
    await Task.CompletedTask;
});

await Test("device formatter: 24k mono tone -> 48k stereo float / 44.1k int16 / 24-bit, level and pitch kept", async () =>
{
    foreach (var (rate, ch, fl, bps) in new[] { (48000, 2, true, 4), (44100, 2, false, 2), (48000, 6, false, 3), (24000, 1, false, 4) })
    {
        var buf = new JitterBuffer(24000);
        buf.Push(Player_Tone(1.0, 440, 24000)); buf.MarkEnd();
        var f = new DeviceFormatter(24000, rate, ch, fl, bps);
        var bytes = new byte[rate / 100 * f.BytesPerFrame];
        var left = new List<float>();
        for (int p = 0; p < 90; p++)
        {
            int frames = rate / 100 - (p % 3);       // devices ask for uneven amounts
            f.Fill(b => buf.Read(b), frames, bytes);
            for (int i = 0; i < frames; i++)
            {
                int o = i * f.BytesPerFrame;
                float l = fl ? BitConverter.ToSingle(bytes, o) : bps == 2 ? BitConverter.ToInt16(bytes, o) / 32767f
                    : bps == 4 ? BitConverter.ToInt32(bytes, o) / 2147483647f : ((bytes[o] | bytes[o + 1] << 8 | (sbyte)bytes[o + 2] << 16) / 8388607f);
                int o2 = o + (ch - 1) * bps;
                float r = fl ? BitConverter.ToSingle(bytes, o2) : bps == 2 ? BitConverter.ToInt16(bytes, o2) / 32767f
                    : bps == 4 ? BitConverter.ToInt32(bytes, o2) / 2147483647f : ((bytes[o2] | bytes[o2 + 1] << 8 | (sbyte)bytes[o2 + 2] << 16) / 8388607f);
                Assert(Math.Abs(l - r) < 1e-4, "channels differ");
                left.Add(l);
            }
        }
        var mid = left.Skip(rate / 5).Take(rate / 2).ToArray();
        var rms = Pcm.Rms(mid);
        Assert(Math.Abs(rms - 0.25 / Math.Sqrt(2)) < 0.02, $"{rate}/{ch}/{bps}: rms {rms}");
        int zc = 0; for (int i = 1; i < mid.Length; i++) if (mid[i - 1] < 0 && mid[i] >= 0) zc++;
        Assert(Math.Abs(zc - 440 * 0.5) < 4, $"{rate}/{ch}/{bps}: zero crossings {zc}");
    }
    await Task.CompletedTask;
});

static short[] Player_Tone(double seconds, double hz, int rate) =>
    Enumerable.Range(0, (int)(seconds * rate)).Select(i => (short)(0.25 * Math.Sin(2 * Math.PI * hz * i / rate) * 32767)).ToArray();

await Test("agc + limiter: quiet speech raised, loud never clips", async () =>
{
    var agc = new Agc();
    float peak = 0; double lastRms = 0;
    for (int k = 0; k < 100; k++)
    {
        var f = Enumerable.Range(0, 160).Select(i => (float)(0.02 * Math.Sin(2 * Math.PI * 200 * (k * 160 + i) / 16000.0))).ToArray();
        agc.Process(f); lastRms = Pcm.Rms(f);
    }
    Assert(lastRms > 0.05, $"raised {lastRms}");
    for (int k = 0; k < 50; k++)
    {
        var f = Enumerable.Range(0, 160).Select(i => (float)(1.5 * Math.Sin(2 * Math.PI * 200 * i / 16000.0))).ToArray();
        agc.Process(f); peak = Math.Max(peak, f.Max(Math.Abs));
    }
    Assert(peak <= 0.99f, $"peak {peak}");
    await Task.CompletedTask;
});

await Test("wav: write/read round trip", async () =>
{
    var s = Enumerable.Range(0, 1600).Select(i => (short)(i * 10 - 8000)).ToArray();
    var (f, rate) = Pcm.ReadWav(Pcm.Wav(s, 16000));
    Assert(rate == 16000 && f.Length == 1600 && Math.Abs(f[5] * 32768 - s[5]) < 1, "same");
    await Task.CompletedTask;
});

// ---------------------------------------------------------------- jitter buffer
await Test("jitter: prebuffer, no clicks, backlog, underrun adapts", async () =>
{
    var j = new JitterBuffer(24000);
    var buf = new float[240];
    Assert(!j.Read(buf) && buf.All(v => v == 0), "silent when empty");
    j.Push(Enumerable.Repeat((short)16000, 240).ToArray());   // 10 ms < 40 ms prebuffer, but it's all there is
    Assert(j.Backlog > 0.009 && j.Backlog < 0.011, "backlog");
    j.Push(Enumerable.Repeat((short)16000, 2400).ToArray());
    Assert(j.Read(buf), "plays after prebuffer");
    Assert(Math.Abs(buf[0]) < 0.1f, "fades in (no click)");
    var all = new List<float>();
    while (j.Read(buf)) all.AddRange(buf);
    Assert(j.Underruns == 1 && j.PrebufferMs > 40, "underrun grows prebuffer");
    Assert(all.Max(Math.Abs) <= 0.99f, "limited");
    await Task.CompletedTask;
});

await Test("jitter: concurrent push/read never loses samples", async () =>
{
    var j = new JitterBuffer(24000);
    long pushed = 0;
    var t = Task.Run(() => { for (int i = 0; i < 500; i++) { j.Push(new short[480]); Interlocked.Add(ref pushed, 480); } });
    long read = 0; var buf = new float[240];
    var sw = Stopwatch.StartNew();
    while ((!t.IsCompleted || j.Backlog > 0) && sw.ElapsedMilliseconds < 5000) { j.Read(buf); read = j.SamplesPlayed; }
    Assert(j.SamplesPlayed == pushed, $"{j.SamplesPlayed} vs {pushed}");
    await Task.CompletedTask;
});

// ---------------------------------------------------------------- pid registry
await Test("pid registry: cleans its own leftovers, never other processes", async () =>
{
    var dir = Tmp();
    var reg = new PidRegistry(Path.Combine(dir, "p.json"));
    var sleeper = Process.Start(new ProcessStartInfo(OperatingSystem.IsWindows() ? "cmd.exe" : "sleep", OperatingSystem.IsWindows() ? "/c ping -n 30 127.0.0.1" : "30") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
    var other = Process.Start(new ProcessStartInfo(OperatingSystem.IsWindows() ? "cmd.exe" : "sleep", OperatingSystem.IsWindows() ? "/c ping -n 30 127.0.0.1" : "30") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
    reg.Add(sleeper, "test");
    // A forged entry: the other process's pid with a different start time must not be killed.
    var forged = reg.Read(); forged.Add(new PidRegistry.Entry(other.Id, forged[0].Image, DateTime.UtcNow.AddHours(-3), "forged"));
    File.WriteAllText(Path.Combine(dir, "p.json"), JsonSerializer.Serialize(forged));
    var n = reg.CleanupStale();
    Assert(n == 1 && sleeper.WaitForExit(3000), "own leftover ended");
    Assert(!other.HasExited, "unrelated process untouched");
    other.Kill(); other.WaitForExit();
    Assert(reg.Read().Count == 0, "registry cleared");
    await Task.CompletedTask;
});

// ---------------------------------------------------------------- provisioning
await Test("provisioning: verified install, bad checksum rejected, check reports missing", async () =>
{
    var root = Tmp();
    var paths = new AppPaths(root);
    var prov = new Provisioner(paths);
    var offline = Path.Combine(root, "offline");
    Directory.CreateDirectory(Path.Combine(offline, "files"));
    var payload = System.Text.Encoding.UTF8.GetBytes("hello model");
    File.WriteAllBytes(Path.Combine(offline, "files", "m1"), payload);
    var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(payload)).ToLowerInvariant();
    var c = new Component { Id = "m1", Sha256 = sha, Dest = "models/x/m1.bin" };
    using var http = new HttpClient();
    await prov.Install(c, offline, http, null, default);
    Assert(File.ReadAllText(Path.Combine(root, "models/x/m1.bin")) == "hello model", "installed");
    Assert(await prov.IsInstalled(c, default), "marked");
    var bad = new Component { Id = "m1", Sha256 = new string('0', 64), Dest = "models/x/bad.bin" };
    try { await prov.Install(bad, offline, http, null, default); Assert(false, "should throw"); } catch (InvalidDataException) { }
    Assert(!File.Exists(Path.Combine(root, "models/x/bad.bin")), "not installed");
    var chk = prov.Check(PerformanceMode.Balanced);
    Assert(!chk.Ready && chk.Problem!.StartsWith("runtime"), chk.Problem!);
});

await Test("provisioning: split offline archive is verified and unpacked in place", async () =>
{
    var dir = Tmp();
    var pkg = Path.Combine(dir, "src", "CapyTranslate-Offline-Package");
    Directory.CreateDirectory(Path.Combine(pkg, "files"));
    File.WriteAllText(Path.Combine(pkg, "manifest.json"), new Manifest().ToJson());
    var big = new byte[300_000]; new Random(1).NextBytes(big);
    File.WriteAllBytes(Path.Combine(pkg, "files", "blob"), big);
    var zipPath = Path.Combine(dir, "CapyTranslate-Offline-Package.zip");
    System.IO.Compression.ZipFile.CreateFromDirectory(Path.Combine(dir, "src"), zipPath, System.IO.Compression.CompressionLevel.NoCompression, false);
    var all = File.ReadAllBytes(zipPath); File.Delete(zipPath);
    var lines = new List<string>();
    for (int i = 0, k = 1; i < all.Length; i += 100_000, k++)
    {
        var part = Path.Combine(dir, $"CapyTranslate-Offline-Package.zip.{k:000}");
        File.WriteAllBytes(part, all[i..Math.Min(all.Length, i + 100_000)]);
        lines.Add($"{await Provisioner.Sha256Of(part)}  {Path.GetFileName(part)}");
    }
    File.WriteAllLines(Path.Combine(dir, "CapyTranslate-Offline-Package.sha256"), lines);
    var found = Provisioner.FindOfflinePackage(dir);
    Assert(found is not null && File.ReadAllBytes(Path.Combine(found, "files", "blob")).SequenceEqual(big), "unpacked identical");
    File.WriteAllBytes(Path.Combine(dir, "CapyTranslate-Offline-Package.zip.002"), new byte[10]);
    Directory.Delete(found!, true);
    try { Provisioner.UnpackSplit(dir); Assert(false, "corrupt part accepted"); } catch (InvalidDataException) { }
});

await Test("install profiles: GPU is a superset of CPU, sizes add up", async () =>
{
    var m = new Manifest { Components = [
        new Component { Id = "py", Kind = "zip", Group = "core", Size = 10 }, new Component { Id = "w", Kind = "wheel", Group = "core", Size = 100 },
        new Component { Id = "s", Group = "asr-cpu", Size = 5 }, new Component { Id = "t", Group = "asr", Size = 50 },
        new Component { Id = "q", Group = "llm", Size = 70 }, new Component { Id = "v", Group = "tts", Size = 30 }, new Component { Id = "o", Group = "mt-src", Size = 3 } ] };
    var cpu = InstallProfiles.Select(m, "cpu"); var gpu = InstallProfiles.Select(m, "gpu");
    Assert(cpu.Sum(c => c.Size) == 118 && gpu.Sum(c => c.Size) == 268, "sizes");
    Assert(cpu.All(c => gpu.Contains(c)), "superset");
    var rows = InstallProfiles.Summary(gpu).ToDictionary(r => r.Key, r => r.Bytes);
    Assert(rows["runtime"] == 100 && rows["python"] == 10 && rows["asr-turbo"] == 50 && rows["opus-mt"] == 3, "summary rows");
    await Task.CompletedTask;
});

await Test("provisioning: manifest round trip", async () =>
{
    var m = new Manifest { Components = [new Component { Id = "a", Url = "https://x", Sha256 = "ab", Size = 3, Dest = "d" }] };
    var back = Manifest.Parse(m.ToJson());
    Assert(back.Components.Single().Size == 3, "same");
    await Task.CompletedTask;
});

// ---------------------------------------------------------------- controller without engine
await Test("controller: missing runtime -> clear error, nothing left running; STOP is idempotent", async () =>
{
    var root = Tmp();
    var host = new EngineHost(new NoGuard(), new PidRegistry(Path.Combine(root, "p.json")));
    var ctl = new TranslatorController(() => new AppConfig(), new FilePlatform(new float[16000], new float[16000]), host,
        () => new EngineLaunch(Path.Combine(root, "nope", "python"), root, root, root), () => (false, "runtime: private Python not installed"));
    var ok = await ctl.Start();
    Assert(!ok && ctl.State == TranslatorState.Error && ctl.Error!.Length > 10, "error state");
    Assert(ctl.Steps[1].Status == StepStatus.Failed && ctl.Steps[2].Status == StepStatus.Pending, "stopped at the right step");
    await ctl.Stop(); await ctl.Stop();
    Assert(ctl.State == TranslatorState.Idle && !host.Running, "idle");
});

// ---------------------------------------------------------------- real engine
string? py = Environment.GetEnvironmentVariable("CICADA_TEST_PYTHON");
string? engineDir = Environment.GetEnvironmentVariable("CICADA_TEST_ENGINE");
string? models = Environment.GetEnvironmentVariable("CICADA_TEST_MODELS");
string? fleurs = Environment.GetEnvironmentVariable("CICADA_TEST_FLEURS");
bool haveEngine = py is not null && engineDir is not null && models is not null && File.Exists(py);

float[] Clip(string lang, int index)
{
    var lines = File.ReadAllLines(Path.Combine(fleurs!, lang, "test.tsv"));
    var c = lines.Select(l => l.Split('\t')).Where(c => int.Parse(c[5]) / 16000.0 is > 3 and < 7).ElementAt(index);
    var (f, rate) = Pcm.ReadWav(File.ReadAllBytes(Path.Combine(fleurs!, lang, "audio", "test", c[1])));
    return rate == 16000 ? f : new Resampler(rate, 16000).Process(f);
}

await Test("engine: start, health, shutdown releases the process", async () =>
{
    if (!haveEngine) throw new SkipException("no engine configured");
    var root = Tmp();
    await using var host = new EngineHost(new NoGuard(), new PidRegistry(Path.Combine(root, "p.json")));
    var client = await host.Start(new EngineLaunch(py!, engineDir!, models!, root, ForceCpu: true), default);
    var h = await client.Health();
    Assert(h["ok"]!.GetValue<bool>(), "health");
    try { using var raw = new HttpClient(new SocketsHttpHandler { UseProxy = false }); var r = await raw.GetAsync(new Uri(client.Base, "/v1/status")); Assert((int)r.StatusCode == 401, "token required"); }
    catch (HttpRequestException) { Assert(false, "status unreachable"); }
    var pid = host.Pid!.Value;
    await host.Stop();
    Assert(!host.Running, "stopped");
    try { Process.GetProcessById(pid).WaitForExit(3000); Assert(Process.GetProcessById(pid).HasExited, "process gone"); } catch (ArgumentException) { }
});

await Test("controller: full START -> both directions translated and spoken -> STOP, repeated 3x", async () =>
{
    if (!haveEngine || fleurs is null) throw new SkipException("no engine/FLEURS configured");
    var root = Tmp();
    var mine = Clip("ru_ru", 0);
    var theirs = Clip("en_us", 1);
    var report = new JsonArray();
    for (int round = 0; round < 3; round++)
    {
        var platform = new FilePlatform(mine, theirs, theirDelay: 0.5);
        var host = new EngineHost(new NoGuard(), new PidRegistry(Path.Combine(root, "p.json")));
        var cfg = new AppConfig { Mode = PerformanceMode.UltraFast };
        var ctl = new TranslatorController(() => cfg, platform, host, () => new EngineLaunch(py!, engineDir!, models!, Path.Combine(root, "data"), ForceCpu: true),
            () => (true, null));
        var subs = new List<SubtitleEvent>();
        ctl.Subtitle += s => { lock (subs) subs.Add(s); };
        ctl.EngineEvent += (d, e) => { var t = e["type"]?.ToString(); if (t is "error" or "speak_text" or "audio_start" or "voice") Console.WriteLine($"       [{d}] {e.ToJsonString()}"); };
        var sw = Stopwatch.StartNew();
        var ok = await ctl.Start();
        Assert(ok && ctl.State == TranslatorState.Active, "active: " + ctl.Error);
        Assert(ctl.Steps.All(s => s.Status is StepStatus.Done or StepStatus.Warning), "all steps done");
        var startMs = sw.ElapsedMilliseconds;
        // Wait until both directions produced translated speech (CPU TTS is slow: generous timeout).
        var deadline = DateTime.UtcNow.AddMinutes(6);
        while (DateTime.UtcNow < deadline)
        {
            var outs = platform.Outputs_.ToList();
            bool outSpoken = outs.Any(o => o.Name == "mem:cable" && o.SpeechSeconds > 1);
            bool inSpoken = outs.Any(o => o.Name != "mem:cable" && o.SpeechSeconds > 1);
            if (outSpoken && inSpoken && ctl.IncomingAudio.Backlog == 0 && ctl.OutgoingAudio.Backlog == 0) break;
            await Task.Delay(250);
        }
        var o = platform.Outputs_.First(x => x.Name == "mem:cable");
        var i = platform.Outputs_.First(x => x.Name != "mem:cable");
        string tr(string d) { lock (subs) return string.Join(" ", subs.Where(s => s.Direction == d && s.Kind == "translation" && s.Ok).Select(s => s.Text)); }
        Assert(o.SpeechSeconds > 1, $"outgoing speech {o.SpeechSeconds:F1}s ({tr("out")})");
        Assert(i.SpeechSeconds > 1, $"incoming speech {i.SpeechSeconds:F1}s ({tr("in")})");
        Assert(tr("out").Any(char.IsAsciiLetter), "outgoing translation is English: " + tr("out"));
        Assert(tr("in").Any(ch => ch is >= 'а' and <= 'я'), "incoming translation is Russian: " + tr("in"));
        var metrics = await host.Client!.Metrics();
        var pid = host.Pid;
        await ctl.Stop();
        Assert(ctl.State == TranslatorState.Idle && !host.Running, "stopped");
        Assert(pid is null || Process.GetProcesses().All(p => p.Id != pid), "engine process gone");
        report.Add(new JsonObject
        {
            ["round"] = round, ["start_ms"] = startMs, ["out_translation"] = tr("out"), ["in_translation"] = tr("in"),
            ["out_speech_s"] = Math.Round(o.SpeechSeconds, 2), ["in_speech_s"] = Math.Round(i.SpeechSeconds, 2),
            ["e2e"] = metrics["latency"]?["e2e_first_audio"]?.DeepClone(),
        });
        Console.WriteLine($"       round {round}: start {startMs} ms, out \"{tr("out")}\", in \"{tr("in")}\"");
    }
    var rp = Environment.GetEnvironmentVariable("CICADA_TEST_REPORT");
    if (rp is not null) File.WriteAllText(Path.ChangeExtension(rp, ".controller.json"), report.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
});

await Test("controller: STOP during START cancels cleanly", async () =>
{
    if (!haveEngine) throw new SkipException("no engine configured");
    var root = Tmp();
    var host = new EngineHost(new NoGuard(), new PidRegistry(Path.Combine(root, "p.json")));
    var ctl = new TranslatorController(() => new AppConfig { Mode = PerformanceMode.UltraFast }, new FilePlatform(new float[16000], new float[16000]), host,
        () => new EngineLaunch(py!, engineDir!, models!, root, ForceCpu: true), () => (true, null));
    var start = ctl.Start();
    await Task.Delay(1500);   // engine launched, models loading
    await ctl.Stop();
    var r = await start;
    Assert(!r && ctl.State == TranslatorState.Idle && !host.Running, $"state {ctl.State}, running {host.Running}");
});

// ---------------------------------------------------------------- summary
int failed = results.Count(r => !r.Ok);
Console.WriteLine($"{results.Count - failed} passed, {failed} failed");
var reportPath = Environment.GetEnvironmentVariable("CICADA_TEST_REPORT");
if (reportPath is not null)
    File.WriteAllText(reportPath, JsonSerializer.Serialize(new
    {
        suite = "Cicada.Realtime.Tests", os = Environment.OSVersion.ToString(), generated = DateTime.UtcNow,
        passed = results.Count - failed, failed,
        tests = results.Select(r => new { name = r.Name, ok = r.Ok, detail = r.Detail, ms = Math.Round(r.Ms) }),
    }, new JsonSerializerOptions { WriteIndented = true }));
return failed == 0 ? 0 : 1;

sealed class SkipException(string m) : Exception(m);
