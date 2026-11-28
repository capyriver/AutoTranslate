namespace Cicada.Realtime;

/// Streaming linear-phase-ish resampler (windowed-sinc, 16 taps), stateful across calls so 10 ms
/// capture packets join without seams. Mono float in, mono float out.
public sealed class Resampler
{
    readonly double ratio;          // out/in
    readonly int src, dst;
    const int Half = 8;
    double pos = Half;              // read position in buf = history (2*Half) + new input
    float[] hist = new float[2 * Half];

    public Resampler(int src, int dst) { this.src = src; this.dst = dst; ratio = (double)dst / src; }

    public float[] Process(ReadOnlySpan<float> input)
    {
        if (src == dst) return input.ToArray();
        var buf = new float[hist.Length + input.Length];
        hist.CopyTo(buf, 0);
        input.CopyTo(buf.AsSpan(hist.Length));
        var outList = new List<float>((int)(input.Length * ratio) + 4);
        double step = 1.0 / ratio;
        double cutoff = Math.Min(1.0, ratio);   // low-pass when downsampling
        while ((int)Math.Floor(pos) + Half <= buf.Length - 1)
        {
            int center = (int)Math.Floor(pos);
            double frac = pos - center;
            double acc = 0, wsum = 0;
            for (int k = -Half + 1; k <= Half; k++)
            {
                double x = k - frac;
                double sinc = Math.Abs(x) < 1e-9 ? 1.0 : Math.Sin(Math.PI * x * cutoff) / (Math.PI * x * cutoff);
                double w = sinc * (0.5 + 0.5 * Math.Cos(Math.PI * x / Half));
                acc += buf[center + k] * w;
                wsum += w;
            }
            outList.Add((float)(wsum != 0 ? acc / wsum : 0));
            pos += step;
        }
        int drop = buf.Length - hist.Length;
        hist = buf[drop..];
        pos -= drop;
        return [.. outList];
    }
}

public static class Pcm
{
    public static float[] ToFloat(ReadOnlySpan<short> s)
    {
        var f = new float[s.Length];
        for (int i = 0; i < s.Length; i++) f[i] = s[i] / 32768f;
        return f;
    }

    public static short[] ToShort(ReadOnlySpan<float> f)
    {
        var s = new short[f.Length];
        for (int i = 0; i < f.Length; i++) s[i] = (short)Math.Clamp((int)MathF.Round(f[i] * 32767f), short.MinValue, short.MaxValue);
        return s;
    }

    public static short[] FromBytes(ReadOnlySpan<byte> b)
    {
        var s = new short[b.Length / 2];
        for (int i = 0; i < s.Length; i++) s[i] = (short)(b[2 * i] | (b[2 * i + 1] << 8));
        return s;
    }

    public static double Rms(ReadOnlySpan<float> x)
    {
        if (x.Length == 0) return 0;
        double s = 0;
        foreach (var v in x) s += v * v;
        return Math.Sqrt(s / x.Length);
    }

    public static double Rms(ReadOnlySpan<short> x)
    {
        if (x.Length == 0) return 0;
        double s = 0;
        foreach (var v in x) s += (double)v * v;
        return Math.Sqrt(s / x.Length) / 32768.0;
    }

    public static byte[] Wav(ReadOnlySpan<short> pcm, int rate)
    {
        var data = new byte[44 + pcm.Length * 2];
        void W(int o, string s) { for (int i = 0; i < 4; i++) data[o + i] = (byte)s[i]; }
        W(0, "RIFF"); BitConverter.GetBytes(36 + pcm.Length * 2).CopyTo(data, 4); W(8, "WAVE"); W(12, "fmt ");
        BitConverter.GetBytes(16).CopyTo(data, 16); BitConverter.GetBytes((short)1).CopyTo(data, 20); BitConverter.GetBytes((short)1).CopyTo(data, 22);
        BitConverter.GetBytes(rate).CopyTo(data, 24); BitConverter.GetBytes(rate * 2).CopyTo(data, 28);
        BitConverter.GetBytes((short)2).CopyTo(data, 32); BitConverter.GetBytes((short)16).CopyTo(data, 34);
        W(36, "data"); BitConverter.GetBytes(pcm.Length * 2).CopyTo(data, 40);
        for (int i = 0; i < pcm.Length; i++) { data[44 + 2 * i] = (byte)pcm[i]; data[45 + 2 * i] = (byte)(pcm[i] >> 8); }
        return data;
    }

    /// Reads a PCM16/float32 WAV (any rate/channels) to mono float.
    public static (float[] Samples, int Rate) ReadWav(byte[] d)
    {
        int i = 12, rate = 16000, ch = 1, bits = 16, fmtTag = 1;
        float[]? outp = null;
        while (i + 8 <= d.Length)
        {
            var id = System.Text.Encoding.ASCII.GetString(d, i, 4);
            int n = BitConverter.ToInt32(d, i + 4);
            if (id == "fmt ")
            {
                fmtTag = BitConverter.ToInt16(d, i + 8); ch = BitConverter.ToInt16(d, i + 10);
                rate = BitConverter.ToInt32(d, i + 12); bits = BitConverter.ToInt16(d, i + 22);
                if (fmtTag == -2 && n >= 26) fmtTag = BitConverter.ToInt16(d, i + 32);   // WAVE_FORMAT_EXTENSIBLE subformat
            }
            else if (id == "data")
            {
                n = Math.Min(n, d.Length - i - 8);
                int bytes = bits / 8, frames = n / (bytes * ch);
                outp = new float[frames];
                for (int f = 0; f < frames; f++)
                {
                    double sum = 0;
                    for (int c = 0; c < ch; c++)
                    {
                        int o = i + 8 + (f * ch + c) * bytes;
                        sum += bits switch
                        {
                            16 => BitConverter.ToInt16(d, o) / 32768.0,
                            32 when fmtTag == 3 => BitConverter.ToSingle(d, o),
                            32 => BitConverter.ToInt32(d, o) / 2147483648.0,
                            24 => ((d[o] | (d[o + 1] << 8) | (d[o + 2] << 16)) << 8 >> 8) / 8388608.0,
                            8 => (d[o] - 128) / 128.0,
                            _ => 0,
                        };
                    }
                    outp[f] = (float)(sum / ch);
                }
            }
            i += 8 + n + (n & 1);
        }
        return (outp ?? [], rate);
    }
}

/// Slow automatic gain for the microphone: brings speech toward -20 dBFS, never above +18 dB,
/// adapts only while the level suggests speech (doesn't pump noise up during silence).
public sealed class Agc
{
    double gain = 1.0;
    public double MaxGain { get; init; } = 8.0;
    public double TargetRms { get; init; } = 0.1;
    public bool Enabled { get; set; } = true;

    public void Process(Span<float> x)
    {
        if (!Enabled) return;
        double r = Pcm.Rms(x);
        if (r > 0.004)
        {
            double want = Math.Clamp(TargetRms / r, 0.25, MaxGain);
            double rate = want < gain ? 0.25 : 0.02;   // fast attack, slow release
            gain += (want - gain) * rate;
        }
        for (int i = 0; i < x.Length; i++) x[i] = Limiter.Soft((float)(x[i] * gain));
    }

    public double Gain => gain;
}

public static class Limiter
{
    /// Soft knee at 0.8, ceiling 0.98: no hard clipping.
    public static float Soft(float v)
    {
        float a = MathF.Abs(v);
        if (a <= 0.8f) return v;
        float over = a - 0.8f;
        return MathF.Sign(v) * (0.8f + 0.18f * MathF.Tanh(over / 0.18f));
    }
}

/// Converts the app's mono stream (e.g. 24 kHz) into a render device's own mix format (any rate,
/// any channel count, float32 or 16/24/32-bit integer), so playback never depends on Windows'
/// automatic format conversion. Pulls the source in 10 ms blocks; adds at most 10 ms of latency.
public sealed class DeviceFormatter
{
    readonly int srcRate, channels, bytesPerSample;
    readonly bool isFloat;
    readonly Resampler resampler;
    readonly float[] block;
    float[] pending = new float[4096];
    int pendingCount;

    public int DeviceRate { get; }
    public int BytesPerFrame => channels * bytesPerSample;

    public DeviceFormatter(int srcRate, int deviceRate, int channels, bool isFloat, int bytesPerSample)
    {
        if (channels < 1 || bytesPerSample is not (2 or 3 or 4) || (isFloat && bytesPerSample != 4))
            throw new ArgumentException($"unsupported device format: {channels} ch, {bytesPerSample * 8} bit, float={isFloat}");
        this.srcRate = srcRate; DeviceRate = deviceRate; this.channels = channels; this.isFloat = isFloat; this.bytesPerSample = bytesPerSample;
        resampler = new Resampler(srcRate, deviceRate);
        block = new float[Math.Max(1, srcRate / 100)];
    }

    /// Fills `frames` device frames into `dst` (frames * BytesPerFrame bytes). `read` fills a mono
    /// source block (silence when nothing is queued). Returns true if any source block had sound.
    public bool Fill(Func<float[], bool> read, int frames, Span<byte> dst)
    {
        bool any = false;
        while (pendingCount < frames)
        {
            any |= read(block);
            var r = resampler.Process(block);
            if (pendingCount + r.Length > pending.Length) Array.Resize(ref pending, (pendingCount + r.Length) * 2);
            r.CopyTo(pending, pendingCount);
            pendingCount += r.Length;
        }
        int o = 0;
        for (int i = 0; i < frames; i++)
        {
            float v = Math.Clamp(pending[i], -1f, 1f);
            for (int c = 0; c < channels; c++, o += bytesPerSample)
            {
                if (isFloat) BitConverter.TryWriteBytes(dst.Slice(o, 4), v);
                else if (bytesPerSample == 2) BitConverter.TryWriteBytes(dst.Slice(o, 2), (short)Math.Round(v * 32767f));
                else if (bytesPerSample == 4) BitConverter.TryWriteBytes(dst.Slice(o, 4), (int)Math.Round(v * 2147483647.0));
                else
                {
                    int s = (int)Math.Round(v * 8388607f);
                    dst[o] = (byte)s; dst[o + 1] = (byte)(s >> 8); dst[o + 2] = (byte)(s >> 16);
                }
            }
        }
        pendingCount -= frames;
        Array.Copy(pending, frames, pending, 0, pendingCount);
        return any;
    }
}
