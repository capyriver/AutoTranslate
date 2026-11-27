namespace Cicada.Realtime;

/// Audio capture: 16 kHz mono PCM16 delivered in ~10 ms packets from a capture thread.
public interface IAudioInput : IDisposable
{
    event Action<short[]>? Samples;
    event Action<string?>? Ended;        // device lost / file finished (null = normal end)
    void Start();
    void Stop();
    string Name { get; }
    /// The mic runs through Windows' communications DSP with acoustic echo cancellation in effect.
    bool EchoCancelled { get; }
}

/// Audio render: pulls from a JitterBuffer on its own thread at the device period.
public interface IAudioOutput : IDisposable
{
    void Start();
    void Stop();
    string Name { get; }
    event Action<string?>? Failed;
}

/// Volume of the call application's own audio session (the original voice).
public interface ISessionVolume
{
    void Set(double volume);   // 0..1
    void Restore();
}

public sealed record AudioDevice(string Id, string Name, bool IsVirtualCable);

public interface IAudioPlatform
{
    IReadOnlyList<AudioDevice> Inputs();
    IReadOnlyList<AudioDevice> Outputs();
    AudioDevice? VirtualMic();                      // VB-Cable "CABLE Input" render endpoint
    IAudioInput OpenMicrophone(string? id);
    IAudioInput OpenRemoteCapture(string? processName);
    IAudioOutput OpenOutput(string? deviceId, JitterBuffer source, Func<int, float[]?>? mixIn = null);
    ISessionVolume? RemoteVolume(string? processName);
    bool PushToTalkDown();
}

/// Plays a WAV as a capture device in real time (10 ms packets): the self-test, CI and Linux tests
/// use it to drive the real pipeline without sound hardware.
public sealed class WavInput(string name, float[] samples16k, double startDelay = 0, bool loopSilence = true) : IAudioInput
{
    CancellationTokenSource? cts;
    public event Action<short[]>? Samples;
    public event Action<string?>? Ended;
    public string Name => name;
    public bool EchoCancelled => true;

    public void Start()
    {
        cts = new CancellationTokenSource();
        var t = cts.Token;
        Task.Run(async () =>
        {
            const int n = 160;
            var start = DateTime.UtcNow;
            long i = 0;
            long total = (long)(startDelay * 16000) + samples16k.Length;
            while (!t.IsCancellationRequested)
            {
                var chunk = new short[n];
                for (int k = 0; k < n; k++)
                {
                    long idx = i + k - (long)(startDelay * 16000);
                    chunk[k] = idx >= 0 && idx < samples16k.Length ? (short)Math.Clamp(samples16k[idx] * 32767f, -32768, 32767) : (short)0;
                }
                Samples?.Invoke(chunk);
                i += n;
                if (i >= total && !loopSilence) { Ended?.Invoke(null); return; }
                var due = start + TimeSpan.FromSeconds(i / 16000.0);
                var wait = due - DateTime.UtcNow;
                if (wait > TimeSpan.Zero) { try { await Task.Delay(wait, t); } catch { return; } }
            }
        }, t);
    }

    public void Stop() => cts?.Cancel();
    public void Dispose() => Stop();
}

/// Renders into memory at real-time pace (what a device would have played).
public sealed class MemoryOutput(string name, JitterBuffer source) : IAudioOutput
{
    CancellationTokenSource? cts;
    readonly List<float> played = [];
    public string Name => name;
    public event Action<string?>? Failed;
    public float[] Played { get { lock (played) return [.. played]; } }
    public double SpeechSeconds { get; private set; }

    public void Start()
    {
        cts = new CancellationTokenSource();
        var t = cts.Token;
        Task.Run(async () =>
        {
            int n = source.Rate / 100;
            var buf = new float[n];
            var start = DateTime.UtcNow;
            long frames = 0;
            while (!t.IsCancellationRequested)
            {
                bool any = source.Read(buf);
                if (any) SpeechSeconds += n / (double)source.Rate;
                lock (played) played.AddRange(buf);
                frames++;
                var wait = start + TimeSpan.FromMilliseconds(frames * 10) - DateTime.UtcNow;
                if (wait > TimeSpan.Zero) { try { await Task.Delay(wait, t); } catch { return; } }
            }
        }, t);
        _ = Failed;
    }

    public void Stop() => cts?.Cancel();
    public void Dispose() => Stop();
}

/// Platform for tests / self-test: inputs are WAV files, outputs are memory.
public sealed class FilePlatform(float[] mine, float[] theirs, double theirDelay = 0) : IAudioPlatform
{
    public readonly List<MemoryOutput> Outputs_ = [];
    public IReadOnlyList<AudioDevice> Inputs() => [new("file:mic", "Test microphone (WAV)", false)];
    public IReadOnlyList<AudioDevice> Outputs() => [new("mem:headphones", "Test headphones", false), new("mem:cable", "CABLE Input (test)", true)];
    public AudioDevice? VirtualMic() => new("mem:cable", "CABLE Input (test)", true);
    public IAudioInput OpenMicrophone(string? id) => new WavInput("mic.wav", mine);
    public IAudioInput OpenRemoteCapture(string? processName) => new WavInput("remote.wav", theirs, theirDelay);
    public IAudioOutput OpenOutput(string? deviceId, JitterBuffer source, Func<int, float[]?>? mixIn = null)
    {
        var o = new MemoryOutput(deviceId ?? "mem:headphones", source);
        lock (Outputs_) Outputs_.Add(o);
        return o;
    }
    public ISessionVolume? RemoteVolume(string? processName) => null;
    public bool PushToTalkDown() => false;
}
