using System.Buffers.Binary;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Cicada.Realtime;

/// HTTP side of the engine protocol (see engine/cicada_engine/server.py). Never uses a proxy.
public sealed class EngineClient : IDisposable
{
    public Uri Base { get; }
    public string Token { get; }
    readonly HttpClient http;

    public EngineClient(Uri baseUri, string token)
    {
        Base = baseUri; Token = token;
        http = new HttpClient(new SocketsHttpHandler { UseProxy = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
        { BaseAddress = baseUri, Timeout = TimeSpan.FromMinutes(15) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    public async Task<JsonNode> Get(string path, CancellationToken ct = default)
    {
        using var r = await http.GetAsync(path, ct);
        return await Read(r, ct);
    }

    public async Task<JsonNode> Post(string path, object? body, CancellationToken ct = default)
    {
        using var content = new StringContent(body is null ? "{}" : JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        using var r = await http.PostAsync(path, content, ct);
        return await Read(r, ct);
    }

    static async Task<JsonNode> Read(HttpResponseMessage r, CancellationToken ct)
    {
        var s = await r.Content.ReadAsStringAsync(ct);
        if (!r.IsSuccessStatusCode) throw new EngineHttpException((int)r.StatusCode, s);
        return JsonNode.Parse(s) ?? new JsonObject();
    }

    public Task<JsonNode> Health(CancellationToken ct = default) => Get("/health", ct);
    public Task<JsonNode> Status(CancellationToken ct = default) => Get("/v1/status", ct);
    public Task<JsonNode> Load(PerformanceMode mode, bool tts = true, CancellationToken ct = default) =>
        Post("/v1/load", new { mode = Modes.Wire(mode), tts }, ct);
    public Task<JsonNode> Unload(CancellationToken ct = default) => Post("/v1/unload", null, ct);
    public Task<JsonNode> Metrics(CancellationToken ct = default) => Get("/v1/metrics", ct);
    public Task<JsonNode> Shutdown(CancellationToken ct = default) => Post("/shutdown", null, ct);
    public Task<JsonNode> Voices(CancellationToken ct = default) => Get("/v1/voices", ct);

    public async Task<JsonNode> DeleteVoice(string id, CancellationToken ct = default)
    {
        using var r = await http.DeleteAsync($"/v1/voices/{Uri.EscapeDataString(id)}", ct);
        return await Read(r, ct);
    }

    public async Task<JsonNode> DeleteAllVoices(CancellationToken ct = default)
    {
        using var r = await http.DeleteAsync("/v1/voices", ct);
        return await Read(r, ct);
    }

    public async Task<JsonNode> CreateVoice(string id, byte[] wav, string? transcript, CancellationToken ct = default)
    {
        using var form = new MultipartFormDataContent
        {
            { new ByteArrayContent(wav) { Headers = { ContentType = new MediaTypeHeaderValue("audio/wav") } }, "file", "voice.wav" },
            { new StringContent(id), "id" },
        };
        if (!string.IsNullOrWhiteSpace(transcript)) form.Add(new StringContent(transcript), "transcript");
        using var r = await http.PostAsync("/v1/voices", form, ct);
        return await Read(r, ct);
    }

    /// Returns WAV bytes and the measured speaker similarity (when a reference path is given).
    public async Task<(byte[] Wav, double? Similarity)> Preview(string id, string text, string language, double speed, double pitch,
        string? referenceWavPath = null, CancellationToken ct = default)
    {
        using var content = new StringContent(JsonSerializer.Serialize(new { text, language, speed, pitch, reference_wav_path = referenceWavPath }),
            Encoding.UTF8, "application/json");
        using var r = await http.PostAsync($"/v1/voices/{Uri.EscapeDataString(id)}/preview", content, ct);
        if (!r.IsSuccessStatusCode) throw new EngineHttpException((int)r.StatusCode, await r.Content.ReadAsStringAsync(ct));
        double? sim = r.Headers.TryGetValues("X-Voice-Similarity", out var v) && double.TryParse(v.First(), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : null;
        return (await r.Content.ReadAsByteArrayAsync(ct), sim);
    }

    public async Task<string> Transcribe(byte[] wav, string? language, CancellationToken ct = default)
    {
        using var form = new MultipartFormDataContent
        {
            { new ByteArrayContent(wav) { Headers = { ContentType = new MediaTypeHeaderValue("audio/wav") } }, "file", "a.wav" },
        };
        if (language is not null) form.Add(new StringContent(language), "language");
        using var r = await http.PostAsync("/v1/audio/transcriptions", form, ct);
        return (await Read(r, ct))["text"]?.GetValue<string>() ?? "";
    }

    public StreamSession OpenStream(string direction, string src, string tgt, PerformanceMode mode, string? voice, bool autoVoice = true,
        double speed = 1.0, double pitch = 0.0) =>
        new(Base, Token, direction, src, tgt, mode, voice, autoVoice, speed, pitch);

    public void Dispose() => http.Dispose();
}

public sealed class EngineHttpException(int status, string body) : Exception(Explain(status, body))
{
    public int Status { get; } = status;

    static string Explain(int status, string body)
    {
        try
        {
            var j = JsonNode.Parse(body);
            var msg = j?["error"]?.ToString() ?? j?["detail"]?.ToString();
            if (!string.IsNullOrWhiteSpace(msg)) return msg;
        }
        catch { }
        return $"engine HTTP {status}: {body}";
    }
}

/// One direction's websocket: 16 kHz PCM16 up, JSON events and 24 kHz PCM16 down.
/// Sending never blocks the capture thread: frames go through a bounded channel (60 s); if the
/// engine falls that far behind the stream is reported as failed rather than silently dropping.
public sealed class StreamSession : IAsyncDisposable
{
    readonly Uri uri;
    readonly ClientWebSocket ws = new();
    readonly Channel<ReadOnlyMemory<byte>> outbox = Channel.CreateBounded<ReadOnlyMemory<byte>>(new BoundedChannelOptions(3000)
    { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });   // Wait: TryWrite reports a full queue (DropWrite would hide it)
    readonly CancellationTokenSource cts = new();
    Task? sendLoop, recvLoop;
    public string Direction { get; }
    public event Action<JsonObject>? Event;
    public event Action<int, int, byte[]>? Audio;    // seg, seq, pcm16
    public event Action<string?>? Closed;
    public long FramesSent;
    public long FramesRejected;

    internal StreamSession(Uri baseUri, string token, string direction, string src, string tgt, PerformanceMode mode, string? voice, bool autoVoice,
        double speed, double pitch)
    {
        Direction = direction;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var q = $"dir={direction}&src={src}&tgt={tgt}&mode={Modes.Wire(mode)}&token={Uri.EscapeDataString(token)}&auto_voice={(autoVoice ? 1 : 0)}" +
                $"&speed={speed.ToString(inv)}&pitch={pitch.ToString(inv)}";
        if (!string.IsNullOrEmpty(voice)) q += "&voice=" + Uri.EscapeDataString(voice);
        uri = new Uri($"ws://{baseUri.Host}:{baseUri.Port}/v1/stream?{q}");
        ws.Options.Proxy = null;
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(10);
    }

    public async Task Connect(CancellationToken ct)
    {
        await ws.ConnectAsync(uri, ct);
        sendLoop = Task.Run(SendLoop);
        recvLoop = Task.Run(RecvLoop);
    }

    public bool SendPcm(ReadOnlySpan<short> samples)
    {
        var b = new byte[samples.Length * 2];
        for (int i = 0; i < samples.Length; i++) BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(i * 2), samples[i]);
        if (outbox.Writer.TryWrite(b)) { Interlocked.Increment(ref FramesSent); return true; }
        Interlocked.Increment(ref FramesRejected);
        return false;
    }

    public void Control(object message)
    {
        var b = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message));
        outbox.Writer.TryWrite(new ReadOnlyMemory<byte>(Prefix(b)));
    }

    // Text frames are marked with a leading 0xFF byte in the outbox (PCM never starts a frame like
    // that because frames are always even-length; the marker makes the frame odd).
    static byte[] Prefix(byte[] text) { var r = new byte[text.Length + 1]; r[0] = 0xFF; text.CopyTo(r, 1); return r; }

    async Task SendLoop()
    {
        try
        {
            await foreach (var m in outbox.Reader.ReadAllAsync(cts.Token))
            {
                if (m.Length % 2 == 1 && m.Span[0] == 0xFF)
                    await ws.SendAsync(m[1..], WebSocketMessageType.Text, true, cts.Token);
                else
                    await ws.SendAsync(m, WebSocketMessageType.Binary, true, cts.Token);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or WebSocketException or ObjectDisposedException) { }
    }

    async Task RecvLoop()
    {
        var buf = new byte[1 << 16];
        string? why = null;
        try
        {
            while (ws.State == WebSocketState.Open && !cts.IsCancellationRequested)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult r;
                do
                {
                    r = await ws.ReceiveAsync(buf, cts.Token);
                    if (r.MessageType == WebSocketMessageType.Close) { why = ws.CloseStatusDescription ?? ws.CloseStatus?.ToString(); goto done; }
                    ms.Write(buf, 0, r.Count);
                } while (!r.EndOfMessage);
                var data = ms.ToArray();
                if (r.MessageType == WebSocketMessageType.Text)
                {
                    if (JsonNode.Parse(data) is JsonObject o) Event?.Invoke(o);
                }
                else if (data.Length >= 8)
                {
                    int seg = BinaryPrimitives.ReadInt32LittleEndian(data);
                    int seq = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(4));
                    Audio?.Invoke(seg, seq, data[8..]);
                }
            }
        }
        catch (Exception e) when (e is OperationCanceledException or WebSocketException or ObjectDisposedException) { why ??= e.GetType().Name; }
        done:
        Closed?.Invoke(why);
    }

    public async ValueTask DisposeAsync()
    {
        outbox.Writer.TryComplete();
        try
        {
            if (ws.State == WebSocketState.Open)
            {
                using var t = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "stop", t.Token);
            }
        }
        catch { }
        cts.Cancel();
        try { if (sendLoop is not null) await sendLoop; } catch { }
        try { if (recvLoop is not null) await recvLoop; } catch { }
        ws.Dispose();
        cts.Dispose();
    }
}
