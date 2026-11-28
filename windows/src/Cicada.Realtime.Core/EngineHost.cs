using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace Cicada.Realtime;

/// Ties child processes to the app's lifetime. On Windows this is a Job Object with
/// JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE: when CapyTranslate.exe exits for any reason (even a crash or
/// Task Manager), the kernel kills every process in the job.
public interface IProcessGuard : IDisposable
{
    void Adopt(Process p);
    string Kind { get; }
}

public sealed class NoGuard : IProcessGuard
{
    public string Kind => "none";
    public void Adopt(Process p) { }
    public void Dispose() { }
}

/// Records the processes this app started (pid, image path, start time) so that after a crash a
/// new instance can end the leftovers. A process is only ever killed when all three still match:
/// a reused pid belonging to some other program is never touched.
public sealed class PidRegistry(string file)
{
    public sealed record Entry(int Pid, string Image, DateTime StartUtc, string Role);
    readonly object gate = new();

    public List<Entry> Read()
    {
        try { return File.Exists(file) ? JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(file)) ?? [] : []; }
        catch { return []; }
    }

    void Write(List<Entry> e)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, JsonSerializer.Serialize(e));
    }

    public void Add(Process p, string role)
    {
        lock (gate)
        {
            var list = Read();
            list.Add(new Entry(p.Id, SafeImage(p) ?? "", SafeStart(p), role));
            Write(list);
        }
    }

    public void Remove(int pid)
    {
        lock (gate) { var l = Read(); l.RemoveAll(e => e.Pid == pid); Write(l); }
    }

    /// Ends processes left over from a previous run that crashed. Returns how many were ended.
    public int CleanupStale(Func<Entry, bool>? ownedImage = null)
    {
        int killed = 0;
        lock (gate)
        {
            foreach (var e in Read())
            {
                try
                {
                    using var p = Process.GetProcessById(e.Pid);
                    var sameImage = string.Equals(SafeImage(p), e.Image, StringComparison.OrdinalIgnoreCase);
                    var sameStart = Math.Abs((SafeStart(p) - e.StartUtc).TotalSeconds) < 2;
                    if (sameImage && sameStart && (ownedImage?.Invoke(e) ?? true))
                    {
                        p.Kill(entireProcessTree: true);
                        p.WaitForExit(5000);
                        killed++;
                    }
                }
                catch (ArgumentException) { }          // already gone
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
            }
            Write([]);
        }
        return killed;
    }

    static string? SafeImage(Process p) { try { return p.MainModule?.FileName; } catch { return null; } }
    static DateTime SafeStart(Process p) { try { return p.StartTime.ToUniversalTime(); } catch { return DateTime.MinValue; } }
}

public sealed record EngineLaunch(string Python, string EngineDir, string ModelsDir, string DataDir, bool ForceCpu = false,
    IReadOnlyDictionary<string, string>? ExtraEnv = null, TimeSpan? ReadyTimeout = null, string? LogFile = null);

/// Starts and stops the private engine process. Loopback-only port, per-launch random token
/// passed through the environment (never the command line), no console window.
public sealed class EngineHost : IAsyncDisposable
{
    readonly IProcessGuard guard;
    readonly PidRegistry registry;
    readonly Action<string> log;
    Process? proc;
    public EngineClient? Client { get; private set; }
    public int? Pid => proc is { HasExited: false } ? proc.Id : null;
    public string? LastStderr { get; private set; }
    readonly List<string> stderrTail = [];

    public EngineHost(IProcessGuard guard, PidRegistry registry, Action<string>? log = null)
    {
        this.guard = guard; this.registry = registry; this.log = log ?? (_ => { });
    }

    public bool Running => proc is { HasExited: false };

    public async Task<EngineClient> Start(EngineLaunch l, CancellationToken ct)
    {
        if (Running && Client is not null) return Client;
        if (!File.Exists(l.Python)) throw new EngineMissingException($"private Python runtime not found at {l.Python}");
        if (!Directory.Exists(Path.Combine(l.EngineDir, "cicada_engine"))) throw new EngineMissingException($"engine not found in {l.EngineDir}");
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var psi = new ProcessStartInfo(l.Python)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,     // its stdin closes when we die: one more signal
            WorkingDirectory = l.EngineDir,
        };
        foreach (var a in new[] { "-X", "utf8", "-u", "-m", "cicada_engine", "--port", "0", "--models", l.ModelsDir, "--data", l.DataDir,
                                  "--parent-pid", Environment.ProcessId.ToString() })
            psi.ArgumentList.Add(a);
        if (l.ForceCpu) psi.ArgumentList.Add("--cpu");
        psi.Environment["CICADA_ENGINE_TOKEN"] = token;
        psi.Environment["PYTHONPATH"] = l.EngineDir;
        psi.Environment["PYTHONNOUSERSITE"] = "1";               // never pick up a user's own packages
        psi.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
        psi.Environment["NO_PROXY"] = "127.0.0.1,localhost";
        psi.Environment["HF_HUB_OFFLINE"] = "1";
        foreach (var kv in l.ExtraEnv ?? new Dictionary<string, string>()) psi.Environment[kv.Key] = kv.Value;

        var p = Process.Start(psi) ?? throw new InvalidOperationException("engine failed to start");
        guard.Adopt(p);
        registry.Add(p, "engine");
        proc = p;
        StreamWriter? engineLog = null;
        if (l.LogFile is not null)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(l.LogFile)!);
                if (File.Exists(l.LogFile) && new FileInfo(l.LogFile).Length > 8_000_000) File.Move(l.LogFile, l.LogFile + ".old", true);
                engineLog = new StreamWriter(new FileStream(l.LogFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
                engineLog.WriteLine($"==== {DateTime.Now:yyyy-MM-dd HH:mm:ss} engine pid {p.Id}");
            }
            catch { engineLog = null; }
        }
        p.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) { engineLog?.Dispose(); return; }
            lock (stderrTail) { stderrTail.Add(e.Data); if (stderrTail.Count > 60) stderrTail.RemoveAt(0); }
            try { lock (stderrTail) engineLog?.WriteLine(e.Data); } catch { }
        };
        p.BeginErrorReadLine();
        log($"engine: pid {p.Id} ({guard.Kind})");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(l.ReadyTimeout ?? TimeSpan.FromSeconds(60));
        int port;
        try
        {
            while (true)
            {
                var line = await p.StandardOutput.ReadLineAsync(cts.Token) ?? throw new EngineStartException("engine exited during startup", Tail());
                if (line.StartsWith("CICADA_ENGINE_READY ")) { port = int.Parse(line["CICADA_ENGINE_READY ".Length..]); break; }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            await Kill();
            throw new EngineStartException("engine did not start in time", Tail());
        }
        catch
        {
            await Kill();
            throw;
        }
        _ = Task.Run(async () => { try { while (await p.StandardOutput.ReadLineAsync() is not null) { } } catch { } });
        Client = new EngineClient(new Uri($"http://127.0.0.1:{port}"), token);
        return Client;
    }

    string Tail() { lock (stderrTail) return LastStderr = string.Join("\n", stderrTail.TakeLast(20)); }

    /// Graceful: /shutdown (models unloaded, VRAM freed, llama-server ended), then wait; then kill.
    public async Task Stop(TimeSpan? grace = null)
    {
        var p = proc;
        if (p is null) return;
        try
        {
            if (!p.HasExited && Client is not null)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try { await Client.Shutdown(cts.Token); } catch { }
                using var wait = new CancellationTokenSource(grace ?? TimeSpan.FromSeconds(4));
                try { await p.WaitForExitAsync(wait.Token); } catch (OperationCanceledException) { }
            }
        }
        finally { await Kill(); }
    }

    async Task Kill()
    {
        var p = proc;
        proc = null;
        Client?.Dispose();
        Client = null;
        if (p is null) return;
        try
        {
            if (!p.HasExited)
            {
                p.Kill(entireProcessTree: true);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { await p.WaitForExitAsync(cts.Token); } catch (OperationCanceledException) { }
            }
            log($"engine: exited ({(p.HasExited ? p.ExitCode.ToString() : "still running?")})");
        }
        catch (InvalidOperationException) { }
        finally
        {
            registry.Remove(p.Id);
            p.Dispose();
        }
    }

    public async ValueTask DisposeAsync() => await Stop(TimeSpan.FromSeconds(2));
}

public sealed class EngineMissingException(string message) : Exception(message);
public sealed class EngineStartException(string message, string? detail) : Exception(message)
{
    public string? Detail { get; } = detail;
}
