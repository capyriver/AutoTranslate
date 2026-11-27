namespace Cicada.Realtime;

/// Playback queue for one output (translated speech). The engine pushes 24 kHz PCM fragments; the
/// render thread pulls exact frame counts every device period.
///  - Adaptive prebuffer: starts playing after 40 ms buffered; each underrun mid-utterance adds
///    20 ms (max 160 ms), a long clean run lowers it again.
///  - Joins fragments with a 5 ms crossfade when they are contiguous, fades in/out at gaps (no clicks).
///  - `Backlog` (seconds queued) is reported to the engine, which speeds speech up when it grows,
///    so delay can never accumulate over a long conversation. Nothing is dropped.
///  - `Volume` and a soft limiter apply on the way out.
public sealed class JitterBuffer
{
    readonly int rate;
    readonly Queue<float[]> chunks = new();
    float[]? current;
    int offset;
    int queued;                      // samples queued (incl. remainder of current)
    bool playing;
    int prebuffer;
    int cleanFrames;
    float lastSample;
    int fadeIn;
    bool expectMore;
    int waited;                 // pushed audio whose utterance hasn't ended: running dry = underrun
    readonly object gate = new();
    public double Volume { get; set; } = 1.0;
    public int Underruns { get; private set; }
    public long SamplesPlayed { get; private set; }
    public double PrebufferMs => prebuffer * 1000.0 / rate;
    public event Action? StartedPlaying;
    public event Action? Drained;

    public JitterBuffer(int rate = 24000) { this.rate = rate; prebuffer = rate * 40 / 1000; }

    public int Rate => rate;
    public double Backlog { get { lock (gate) return queued / (double)rate; } }
    public bool IsPlaying { get { lock (gate) return playing; } }

    public void Push(ReadOnlySpan<short> pcm)
    {
        if (pcm.Length == 0) return;
        var f = Pcm.ToFloat(pcm);
        lock (gate) { chunks.Enqueue(f); queued += f.Length; expectMore = true; }
    }

    /// The engine finished an utterance: draining after this is the natural end, not an underrun.
    public void MarkEnd() { lock (gate) expectMore = false; }

    public void Clear()
    {
        lock (gate) { chunks.Clear(); current = null; offset = 0; queued = 0; playing = false; expectMore = false; }
    }

    /// Fills `dst` completely (silence where nothing is queued). Returns true if any speech was in it.
    public bool Read(Span<float> dst)
    {
        bool any = false, started = false, drained = false;
        lock (gate)
        {
            if (!playing)
            {
                // Start at the prebuffer, or when the utterance is complete, or when audio has waited
                // as long as the prebuffer lasts (a short tail must never sit unplayed).
                if (queued > 0) waited += dst.Length; else waited = 0;
                if (queued >= prebuffer || (queued > 0 && !expectMore) || waited >= prebuffer)
                {
                    playing = true; started = true; fadeIn = rate * 5 / 1000; waited = 0;
                }
                else { dst.Clear(); return false; }
            }
            int i = 0;
            while (i < dst.Length)
            {
                if (current is null || offset >= current.Length)
                {
                    if (chunks.Count == 0) break;
                    current = chunks.Dequeue(); offset = 0;
                }
                int n = Math.Min(dst.Length - i, current.Length - offset);
                for (int k = 0; k < n; k++)
                {
                    float v = current[offset + k];
                    if (fadeIn > 0) { int total = rate * 5 / 1000; v *= 1f - fadeIn / (float)total; fadeIn--; }
                    dst[i + k] = Limiter.Soft((float)(v * Volume));
                }
                offset += n; i += n; queued -= n;
                any = true;
            }
            SamplesPlayed += i;
            if (i < dst.Length)
            {
                // Ran dry: fade the tail of what we had into silence over 5 ms.
                int fade = Math.Min(i, rate * 5 / 1000);
                for (int k = 0; k < fade; k++) dst[i - fade + k] *= 1f - (k + 1) / (float)fade;
                dst[i..].Clear();
                if (expectMore) { Underruns++; prebuffer = Math.Min(rate * 160 / 1000, prebuffer + rate * 20 / 1000); cleanFrames = 0; }
                playing = false; drained = true;
            }
            else if (++cleanFrames > 500 && prebuffer > rate * 40 / 1000)
            {
                prebuffer -= rate * 10 / 1000; cleanFrames = 0;
            }
            if (i > 0) lastSample = dst[i - 1];
        }
        if (started) StartedPlaying?.Invoke();
        if (drained) Drained?.Invoke();
        return any;
    }
}
