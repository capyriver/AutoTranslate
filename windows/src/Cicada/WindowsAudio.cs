using System.Diagnostics;
using System.Runtime.InteropServices;
using Cicada.Realtime;

namespace Cicada.App;

// WASAPI for the translator. Adapted from upstream Cicada's Wasapi.cs / EchoMic.cs / SystemAudioTap.cs
// (Apache-2.0): endpoint enumeration, a communications-category microphone (Windows' echo
// cancellation + noise suppression), process loopback capture, event-driven render from a
// JitterBuffer, and per-application session volume for the original voice.

static class Endpoints
{
    public enum Flow { Render = 0, Capture = 1 }
    public const string CableInput = "CABLE Input", CableOutput = "CABLE Output";

    public static List<AudioDevice> All(Flow flow)
    {
        var list = new List<AudioDevice>();
        try
        {
            var e = (IMMDeviceEnumerator)new MMDeviceEnumerator();
            Marshal.ThrowExceptionForHR(e.EnumAudioEndpoints((int)flow, 1, out var all));
            all.GetCount(out var n);
            for (uint i = 0; i < n; i++)
            {
                all.Item(i, out var d);
                d.GetId(out var id);
                var name = Prop(d, 14) ?? id;
                var desc = Prop(d, 2) ?? "";
                list.Add(new AudioDevice(id, name, IsCable(name, desc)));
            }
        }
        catch (Exception ex) { Log.Write($"endpoints: list failed {ex.GetType().Name}"); }
        return list;
    }

    public static bool IsCable(string name, string desc) =>
        desc is CableInput or CableOutput || name.StartsWith(CableInput) || name.StartsWith(CableOutput)
        || name.Contains("VB-Audio Virtual Cable", StringComparison.OrdinalIgnoreCase);

    public static string? DefaultId(Flow flow, int role = 1)
    {
        try
        {
            var e = (IMMDeviceEnumerator)new MMDeviceEnumerator();
            if (e.GetDefaultAudioEndpoint((int)flow, role, out var d) != 0) return null;
            d.GetId(out var id);
            return id;
        }
        catch { return null; }
    }

    static string? Prop(IMMDevice d, int pid)
    {
        if (d.OpenPropertyStore(0, out var store) != 0) return null;
        var key = new PropertyKey { fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), pid = pid };
        if (store.GetValue(ref key, out var v) != 0) return null;
        var s = v.vt == 31 ? Marshal.PtrToStringUni(v.pointer) : null;
        PropVariantClear(ref v);
        return s;
    }

    internal static IMMDevice Device(string id)
    {
        var e = (IMMDeviceEnumerator)new MMDeviceEnumerator();
        Marshal.ThrowExceptionForHR(e.GetDevice(id, out var d));
        return d;
    }

    internal static object ActivateOn(IMMDevice d, Guid iid)
    {
        Marshal.ThrowExceptionForHR(d.Activate(ref iid, 23, IntPtr.Zero, out var o));
        return o;
    }

    internal static IAudioClient2 Client(string id) => (IAudioClient2)ActivateOn(Device(id), typeof(IAudioClient2).GUID);

    internal static IntPtr Pcm16(int rate, int channels = 1)
    {
        var p = Marshal.AllocHGlobal(18);
        var b = new byte[18];
        BitConverter.GetBytes((ushort)1).CopyTo(b, 0); BitConverter.GetBytes((ushort)channels).CopyTo(b, 2);
        BitConverter.GetBytes(rate).CopyTo(b, 4); BitConverter.GetBytes(rate * 2 * channels).CopyTo(b, 8);
        BitConverter.GetBytes((ushort)(2 * channels)).CopyTo(b, 12); BitConverter.GetBytes((ushort)16).CopyTo(b, 14);
        Marshal.Copy(b, 0, p, 18);
        return p;
    }

    internal const uint AutoConvert = 0x80000000 | 0x08000000, EventCallback = 0x00040000, Loopback = 0x00020000;

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMDeviceEnumerator { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        [PreserveSig] int OpenPropertyStore(int access, out IPropertyStore store);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out int state);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IPropertyStore
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetAt(int index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
    }

    [StructLayout(LayoutKind.Sequential)] internal struct PropertyKey { public Guid fmtid; public int pid; }
    [StructLayout(LayoutKind.Explicit, Size = 24)] internal struct PropVariant { [FieldOffset(0)] public ushort vt; [FieldOffset(8)] public IntPtr pointer; }
    [DllImport("ole32.dll")] static extern int PropVariantClear(ref PropVariant value);
}

[ComImport, Guid("726778CD-F60A-4eda-82DE-E47610CD78AA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioClient2
{
    [PreserveSig] int Initialize(int shareMode, uint streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr sessionGuid);
    [PreserveSig] int GetBufferSize(out uint frames);
    [PreserveSig] int GetStreamLatency(out long latency);
    [PreserveSig] int GetCurrentPadding(out uint padding);
    [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
    [PreserveSig] int GetMixFormat(out IntPtr format);
    [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
    [PreserveSig] int Start();
    [PreserveSig] int Stop();
    [PreserveSig] int Reset();
    [PreserveSig] int SetEventHandle(IntPtr handle);
    [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    [PreserveSig] int IsOffloadCapable(int category, out int capable);
    [PreserveSig] int SetClientProperties(ref AudioClientProperties properties);
    [PreserveSig] int GetBufferSizeLimits(IntPtr format, int eventDriven, out long min, out long max);
}

[StructLayout(LayoutKind.Sequential)] struct AudioClientProperties { public uint cbSize; public int bIsOffload; public int eCategory; public int Options; }

[ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioClient
{
    [PreserveSig] int Initialize(int shareMode, uint streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr sessionGuid);
    [PreserveSig] int GetBufferSize(out uint frames);
    [PreserveSig] int GetStreamLatency(out long latency);
    [PreserveSig] int GetCurrentPadding(out uint padding);
    [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
    [PreserveSig] int GetMixFormat(out IntPtr format);
    [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
    [PreserveSig] int Start();
    [PreserveSig] int Stop();
    [PreserveSig] int Reset();
    [PreserveSig] int SetEventHandle(IntPtr handle);
    [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
}

[ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioCaptureClient
{
    [PreserveSig] int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
    [PreserveSig] int ReleaseBuffer(uint frames);
    [PreserveSig] int GetNextPacketSize(out uint frames);
}

[ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioRenderClient
{
    [PreserveSig] int GetBuffer(uint frames, out IntPtr data);
    [PreserveSig] int ReleaseBuffer(uint frames, uint flags);
}

[ComImport, Guid("4460B3AE-4B44-4527-8676-7548A8ACD260"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioEffectsManager
{
    [PreserveSig] int RegisterAudioEffectsChangedNotificationCallback(IntPtr client);
    [PreserveSig] int UnregisterAudioEffectsChangedNotificationCallback(IntPtr client);
    [PreserveSig] int GetAudioEffects(out IntPtr effects, out uint count);
    [PreserveSig] int SetAudioEffectState(Guid effectId, int state);
}

[StructLayout(LayoutKind.Sequential)] struct AudioEffectInfo { public Guid id; public int canSetState; public int state; }

/// The microphone, opened in the communications category so Windows applies its voice DSP
/// (acoustic echo cancellation, noise suppression, AGC where the driver provides them).
/// 16 kHz mono, 10 ms packets, event-driven.
sealed class MicCapture(string? deviceId) : IAudioInput
{
    static readonly Guid AecEffect = new("6f64adbe-8211-11e2-8c70-2c27d7f001fa");   // AUDIO_EFFECT_TYPE_ACOUSTIC_ECHO_CANCELLATION
    Thread? thread;
    volatile bool running;
    public event Action<short[]>? Samples;
    public event Action<string?>? Ended;
    public string Name { get; private set; } = "Microphone";
    public bool EchoCancelled { get; private set; }

    public void Start()
    {
        running = true;
        var ready = new ManualResetEventSlim();
        thread = new Thread(() => Run(ready)) { IsBackground = true, Name = "MicCapture", Priority = ThreadPriority.Highest };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
        ready.Wait(3000);
    }

    public void Stop() { running = false; thread?.Join(1500); }
    public void Dispose() => Stop();

    void Run(ManualResetEventSlim ready)
    {
        IAudioClient2? client = null;
        try
        {
            var id = deviceId ?? Endpoints.DefaultId(Endpoints.Flow.Capture, 2 /* eCommunications */) ?? Endpoints.DefaultId(Endpoints.Flow.Capture)
                ?? throw new InvalidOperationException("no microphone");
            Name = Endpoints.All(Endpoints.Flow.Capture).FirstOrDefault(d => d.Id == id)?.Name ?? "Microphone";
            client = Endpoints.Client(id);
            var props = new AudioClientProperties { cbSize = 16, eCategory = 3 /* Communications */ };
            client.SetClientProperties(ref props);
            var fmt = Endpoints.Pcm16(16000);
            int hr = client.Initialize(0, Endpoints.AutoConvert | Endpoints.EventCallback, 200_000 /* 20 ms */, 0, fmt, IntPtr.Zero);
            Marshal.FreeHGlobal(fmt);
            Marshal.ThrowExceptionForHR(hr);
            EchoCancelled = AecOn(client);
            using var evt = new AutoResetEvent(false);
            Marshal.ThrowExceptionForHR(client.SetEventHandle(evt.SafeWaitHandle.DangerousGetHandle()));
            var iid = typeof(IAudioCaptureClient).GUID;
            Marshal.ThrowExceptionForHR(client.GetService(ref iid, out var s));
            var cap = (IAudioCaptureClient)s;
            Marshal.ThrowExceptionForHR(client.Start());
            Log.Write($"mic: {Name}, AEC {(EchoCancelled ? "on" : "off")}");
            ready.Set();
            var acc = new List<short>(320);
            while (running)
            {
                if (!evt.WaitOne(200)) continue;
                while (true)
                {
                    Marshal.ThrowExceptionForHR(cap.GetNextPacketSize(out var n));
                    if (n == 0) break;
                    Marshal.ThrowExceptionForHR(cap.GetBuffer(out var data, out var frames, out var flags, out _, out _));
                    var buf = new short[frames];
                    if ((flags & 0x2) == 0) Marshal.Copy(data, buf, 0, (int)frames);
                    cap.ReleaseBuffer(frames);
                    acc.AddRange(buf);
                    while (acc.Count >= 160) { Samples?.Invoke(acc.GetRange(0, 160).ToArray()); acc.RemoveRange(0, 160); }
                }
            }
            client.Stop();
            Ended?.Invoke(null);
        }
        catch (Exception e)
        {
            Log.Write($"mic: failed 0x{e.HResult:X8} {e.Message}");
            ready.Set();
            if (running) Ended?.Invoke(e.HResult == unchecked((int)0x80070005) ? "microphone access denied" : $"microphone failed (0x{e.HResult:X8})");
        }
        finally { if (client is not null) Marshal.ReleaseComObject(client); }
    }

    static bool AecOn(IAudioClient2 client)
    {
        try
        {
            var iid = typeof(IAudioEffectsManager).GUID;
            if (client.GetService(ref iid, out var o) != 0 || o is not IAudioEffectsManager m) return false;
            bool Read(out bool canSet)
            {
                canSet = false;
                if (m.GetAudioEffects(out var p, out var n) != 0) return false;
                bool on = false;
                try
                {
                    for (int i = 0; i < n; i++)
                    {
                        var e = Marshal.PtrToStructure<AudioEffectInfo>(p + i * Marshal.SizeOf<AudioEffectInfo>());
                        if (e.id == AecEffect) { on = e.state == 1; canSet = e.canSetState != 0; }
                    }
                }
                finally { Marshal.FreeCoTaskMem(p); }
                return on;
            }
            if (Read(out var can)) return true;
            if (can && m.SetAudioEffectState(AecEffect, 1) == 0) return Read(out _);
            return false;
        }
        catch { return false; }
    }
}

/// What the call application plays, captured with WASAPI process loopback (Windows 10 2004+):
/// INCLUDE the call app's process tree when one is chosen, else everything EXCEPT Cicada's own tree.
/// Either way Cicada's own output (translated speech) can never be captured: no feedback loop.
sealed class AppLoopbackCapture(string? processName) : IAudioInput
{
    Thread? thread;
    volatile bool running;
    public event Action<short[]>? Samples;
    public event Action<string?>? Ended;
    public string Name { get; private set; } = "";
    public bool EchoCancelled => true;

    public void Start()
    {
        running = true;
        thread = new Thread(Run) { IsBackground = true, Name = "AppLoopback", Priority = ThreadPriority.Highest };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
    }

    public void Stop() { running = false; thread?.Join(1500); }
    public void Dispose() => Stop();

    public static int? RootPid(string name)
    {
        var procs = Process.GetProcessesByName(name);
        if (procs.Length == 0) return null;
        // The tree's root: the instance whose parent isn't another instance of the same app.
        var ids = procs.Select(p => p.Id).ToHashSet();
        foreach (var p in procs.OrderBy(p => { try { return p.StartTime; } catch { return DateTime.MaxValue; } }))
            if (!ids.Contains(ParentPid(p.Id))) return p.Id;
        return procs[0].Id;
    }

    static int ParentPid(int pid)
    {
        try
        {
            using var h = Process.GetProcessById(pid);
            var pbi = new PROCESS_BASIC_INFORMATION();
            if (NtQueryInformationProcess(h.Handle, 0, ref pbi, Marshal.SizeOf(pbi), out _) == 0) return (int)pbi.InheritedFromUniqueProcessId;
        }
        catch { }
        return 0;
    }

    void Run()
    {
        int failures = 0;
        while (running)
        {
            try { Capture(); if (!running) break; }
            catch (Exception e)
            {
                Log.Write($"loopback: failed 0x{e.HResult:X8} {e.Message}");
                if (++failures > 5) { Ended?.Invoke($"call audio capture failed (0x{e.HResult:X8})"); return; }
                Thread.Sleep(300 * failures);
            }
        }
        Ended?.Invoke(null);
    }

    void Capture()
    {
        int? target = processName is { Length: > 0 } ? RootPid(processName) : null;
        bool include = target is not null;
        Name = include ? processName! : Cicada.Realtime.Strings.T("dev.app.all");
        var client = Activate((uint)(target ?? Environment.ProcessId), include);
        var fmt = Endpoints.Pcm16(16000);
        int hr = client.Initialize(0, Endpoints.Loopback | Endpoints.EventCallback | Endpoints.AutoConvert, 2_000_000, 0, fmt, IntPtr.Zero);
        Marshal.FreeHGlobal(fmt);
        Marshal.ThrowExceptionForHR(hr);
        using var evt = new AutoResetEvent(false);
        Marshal.ThrowExceptionForHR(client.SetEventHandle(evt.SafeWaitHandle.DangerousGetHandle()));
        var iid = typeof(IAudioCaptureClient).GUID;
        Marshal.ThrowExceptionForHR(client.GetService(ref iid, out var s));
        var cap = (IAudioCaptureClient)s;
        Marshal.ThrowExceptionForHR(client.Start());
        Log.Write($"loopback: {(include ? "include" : "exclude self")} {Name} pid {target ?? Environment.ProcessId}");
        var last = Stopwatch.StartNew();
        var acc = new List<short>(320);
        try
        {
            while (running)
            {
                if (!evt.WaitOne(20))
                {
                    // Loopback is silent while nothing plays: feed silence so the VAD's clock runs.
                    if (last.ElapsedMilliseconds >= 20) { Samples?.Invoke(new short[160 * (int)(last.ElapsedMilliseconds / 10)]); last.Restart(); }
                    if (include && target is { } t && !ProcessAlive(t)) return;   // the app closed: find it again
                    continue;
                }
                while (true)
                {
                    Marshal.ThrowExceptionForHR(cap.GetNextPacketSize(out var n));
                    if (n == 0) break;
                    Marshal.ThrowExceptionForHR(cap.GetBuffer(out var data, out var frames, out var flags, out _, out _));
                    var buf = new short[frames];
                    if ((flags & 0x2) == 0) Marshal.Copy(data, buf, 0, (int)frames);
                    cap.ReleaseBuffer(frames);
                    acc.AddRange(buf);
                    while (acc.Count >= 160) { Samples?.Invoke(acc.GetRange(0, 160).ToArray()); acc.RemoveRange(0, 160); }
                }
                last.Restart();
            }
        }
        finally { client.Stop(); Marshal.ReleaseComObject(client); }
    }

    static bool ProcessAlive(int pid) { try { using var p = Process.GetProcessById(pid); return !p.HasExited; } catch { return false; } }

    static IAudioClient Activate(uint pid, bool include)
    {
        var p = new ActivationParams { ActivationType = 1, TargetProcessId = pid, ProcessLoopbackMode = include ? 0 : 1 };
        int size = Marshal.SizeOf<ActivationParams>();
        var blob = Marshal.AllocHGlobal(size);
        Marshal.StructureToPtr(p, blob, false);
        var variant = new PropVariantBlob { vt = 65, cbSize = (uint)size, pBlobData = blob };
        var handler = new Completion();
        var iid = typeof(IAudioClient).GUID;
        try
        {
            Marshal.ThrowExceptionForHR(ActivateAudioInterfaceAsync("VAD\\Process_Loopback", ref iid, ref variant, handler, out var op));
            if (!handler.Done.Wait(5000)) throw new TimeoutException("audio activation did not complete");
            Marshal.ThrowExceptionForHR(op.GetActivateResult(out var hr, out var iface));
            Marshal.ThrowExceptionForHR(hr);
            return (IAudioClient)iface;
        }
        finally { Marshal.FreeHGlobal(blob); }
    }

    [DllImport("Mmdevapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern int ActivateAudioInterfaceAsync(string path, ref Guid riid, ref PropVariantBlob activationParams,
        IActivateAudioInterfaceCompletionHandler handler, out IActivateAudioInterfaceAsyncOperation op);

    [DllImport("ntdll.dll")] static extern int NtQueryInformationProcess(IntPtr h, int cls, ref PROCESS_BASIC_INFORMATION pbi, int len, out int ret);
    [StructLayout(LayoutKind.Sequential)]
    struct PROCESS_BASIC_INFORMATION { public IntPtr Reserved1, PebBaseAddress, Reserved2_0, Reserved2_1, UniqueProcessId, InheritedFromUniqueProcessId; }

    [ComVisible(true)]
    sealed class Completion : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        public readonly ManualResetEventSlim Done = new(false);
        public int ActivateCompleted(IActivateAudioInterfaceAsyncOperation op) { Done.Set(); return 0; }
    }

    [StructLayout(LayoutKind.Sequential)] struct ActivationParams { public int ActivationType; public uint TargetProcessId; public int ProcessLoopbackMode; }
    [StructLayout(LayoutKind.Explicit)] struct PropVariantBlob { [FieldOffset(0)] public ushort vt; [FieldOffset(8)] public uint cbSize; [FieldOffset(16)] public IntPtr pBlobData; }

    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IActivateAudioInterfaceAsyncOperation { [PreserveSig] int GetActivateResult(out int hr, [MarshalAs(UnmanagedType.IUnknown)] out object iface); }
    [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IActivateAudioInterfaceCompletionHandler { [PreserveSig] int ActivateCompleted(IActivateAudioInterfaceAsyncOperation op); }
    [ComImport, Guid("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAgileObject { }
}

/// Plays a JitterBuffer on one device, event-driven with a 30 ms buffer: the render thread pulls
/// exactly what the device asks for, so latency stays at buffer + device period.
sealed class DeviceRender(string? deviceId, JitterBuffer source, string label) : IAudioOutput
{
    Thread? thread;
    volatile bool running;
    public string Name { get; private set; } = label;
    public event Action<string?>? Failed;

    public void Start()
    {
        running = true;
        thread = new Thread(Run) { IsBackground = true, Name = "Render:" + label, Priority = ThreadPriority.Highest };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
    }

    public void Stop() { running = false; thread?.Join(1500); }
    public void Dispose() => Stop();

    public string? Format { get; private set; }
    public string? Error { get; private set; }
    public event Action? Opened;

    /// Opens the device in its own mix format (what every audio app uses; we convert), and only if
    /// the driver refuses that, in 16-bit mono with Windows' automatic conversion.
    (IAudioClient2 client, DeviceFormatter? fmt) Open(string id)
    {
        var client = Endpoints.Client(id);
        try
        {
            Marshal.ThrowExceptionForHR(client.GetMixFormat(out var mix));
            try
            {
                int tag = Marshal.ReadInt16(mix, 0) & 0xFFFF, ch = Marshal.ReadInt16(mix, 2), rate = Marshal.ReadInt32(mix, 4);
                int align = Marshal.ReadInt16(mix, 12), bits = Marshal.ReadInt16(mix, 14);
                bool isFloat = tag == 3;
                if (tag == 0xFFFE)
                {
                    var b = new byte[16]; Marshal.Copy(mix + 24, b, 0, 16);
                    isFloat = new Guid(b) == new Guid("00000003-0000-0010-8000-00aa00389b71");
                }
                var fmt = new DeviceFormatter(source.Rate, rate, ch, isFloat, align / Math.Max(1, ch));
                int hr = client.Initialize(0, Endpoints.EventCallback, 300_000 /* 30 ms */, 0, mix, IntPtr.Zero);
                Marshal.ThrowExceptionForHR(hr);
                Format = $"{rate} Hz, {ch} ch, {(isFloat ? "float" : "int")}{bits}";
                return (client, fmt);
            }
            finally { Marshal.FreeCoTaskMem(mix); }
        }
        catch (Exception e)
        {
            Log.Write($"render {label}: mix format failed 0x{e.HResult:X8} {e.Message}; trying 16-bit auto-convert");
            Marshal.ReleaseComObject(client);
        }
        client = Endpoints.Client(id);
        var pcm16 = Endpoints.Pcm16(source.Rate);
        int hr2 = client.Initialize(0, Endpoints.AutoConvert | Endpoints.EventCallback, 300_000, 0, pcm16, IntPtr.Zero);
        Marshal.FreeHGlobal(pcm16);
        if (hr2 < 0) { Marshal.ReleaseComObject(client); Marshal.ThrowExceptionForHR(hr2); }
        Format = $"{source.Rate} Hz, 1 ch, int16 (auto-convert)";
        return (client, new DeviceFormatter(source.Rate, source.Rate, 1, false, 2));
    }

    void Run()
    {
        IAudioClient2? client = null;
        try
        {
            var id = deviceId ?? Endpoints.DefaultId(Endpoints.Flow.Render) ?? throw new InvalidOperationException("no output device");
            Name = Endpoints.All(Endpoints.Flow.Render).FirstOrDefault(d => d.Id == id)?.Name ?? label;
            (client, var conv) = Open(id);
            client.GetBufferSize(out var size);
            using var evt = new AutoResetEvent(false);
            Marshal.ThrowExceptionForHR(client.SetEventHandle(evt.SafeWaitHandle.DangerousGetHandle()));
            var iid = typeof(IAudioRenderClient).GUID;
            Marshal.ThrowExceptionForHR(client.GetService(ref iid, out var s));
            var render = (IAudioRenderClient)s;
            var bytes = new byte[size * conv!.BytesPerFrame];
            // Pre-fill with silence so the first event comes immediately.
            if (render.GetBuffer(size, out var d0) == 0) render.ReleaseBuffer(size, 2 /* AUDCLNT_BUFFERFLAGS_SILENT */);
            Marshal.ThrowExceptionForHR(client.Start());
            Log.Write($"render: {label} on {Name}, {Format}, buffer {size} frames");
            Opened?.Invoke();
            while (running)
            {
                if (!evt.WaitOne(200)) continue;
                Marshal.ThrowExceptionForHR(client.GetCurrentPadding(out var padding));
                int room = (int)(size - padding);
                if (room <= 0) continue;
                conv.Fill(b => source.Read(b), room, bytes);
                Marshal.ThrowExceptionForHR(render.GetBuffer((uint)room, out var data));
                Marshal.Copy(bytes, 0, data, room * conv.BytesPerFrame);
                render.ReleaseBuffer((uint)room, 0);
            }
            client.Stop();
        }
        catch (Exception e)
        {
            Error = $"0x{e.HResult:X8} {e.Message}";
            Log.Write($"render {label}: failed {Error}");
            Failed?.Invoke($"{Name}: {Error}");
        }
        finally { if (client is not null) Marshal.ReleaseComObject(client); }
    }
}

/// The call app's own session volume on every render device (the original voice the user hears).
/// The previous volumes are remembered and restored at STOP.
sealed class AppSessionVolume(string processName) : ISessionVolume
{
    readonly List<(ISimpleAudioVolume Vol, float Before)> touched = [];

    public void Set(double volume)
    {
        var pids = Process.GetProcessesByName(processName).Select(p => (uint)p.Id).ToHashSet();
        if (pids.Count == 0) return;
        foreach (var dev in Endpoints.All(Endpoints.Flow.Render))
        {
            try
            {
                var mgr = (IAudioSessionManager2)Endpoints.ActivateOn(Endpoints.Device(dev.Id), typeof(IAudioSessionManager2).GUID);
                if (mgr.GetSessionEnumerator(out var en) != 0) continue;
                en.GetCount(out var n);
                for (int i = 0; i < n; i++)
                {
                    if (en.GetSession(i, out var ctl) != 0) continue;
                    var c2 = (IAudioSessionControl2)ctl;
                    if (c2.GetProcessId(out var pid) != 0 || !pids.Contains(pid)) continue;
                    var vol = (ISimpleAudioVolume)ctl;
                    vol.GetMasterVolume(out var before);
                    var g = Guid.Empty;
                    vol.SetMasterVolume((float)Math.Clamp(volume, 0, 1), ref g);
                    if (!touched.Any(t => ReferenceEquals(t.Vol, vol))) touched.Add((vol, before));
                }
            }
            catch (Exception e) { Log.Write($"session volume: {e.Message}"); }
        }
    }

    public void Restore()
    {
        foreach (var (vol, before) in touched)
        {
            try { var g = Guid.Empty; vol.SetMasterVolume(before, ref g); } catch { }
        }
        touched.Clear();
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionManager2
    {
        [PreserveSig] int GetAudioSessionControl(IntPtr guid, int flags, out IntPtr control);
        [PreserveSig] int GetSimpleAudioVolume(IntPtr guid, int flags, out IntPtr volume);
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator e);
        [PreserveSig] int RegisterSessionNotification(IntPtr n);
        [PreserveSig] int UnregisterSessionNotification(IntPtr n);
        [PreserveSig] int RegisterDuckNotification(IntPtr id, IntPtr n);
        [PreserveSig] int UnregisterDuckNotification(IntPtr n);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetSession(int index, [MarshalAs(UnmanagedType.IUnknown)] out object session);
    }

    [ComImport, Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionControl2
    {
        [PreserveSig] int GetState(out int state);
        [PreserveSig] int GetDisplayName(out IntPtr name);
        [PreserveSig] int SetDisplayName(IntPtr name, IntPtr ctx);
        [PreserveSig] int GetIconPath(out IntPtr path);
        [PreserveSig] int SetIconPath(IntPtr path, IntPtr ctx);
        [PreserveSig] int GetGroupingParam(out Guid g);
        [PreserveSig] int SetGroupingParam(IntPtr g, IntPtr ctx);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr n);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr n);
        [PreserveSig] int GetSessionIdentifier(out IntPtr id);
        [PreserveSig] int GetSessionInstanceIdentifier(out IntPtr id);
        [PreserveSig] int GetProcessId(out uint pid);
        [PreserveSig] int IsSystemSoundsSession();
        [PreserveSig] int SetDuckingPreference(int optOut);
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ISimpleAudioVolume
    {
        [PreserveSig] int SetMasterVolume(float level, ref Guid ctx);
        [PreserveSig] int GetMasterVolume(out float level);
        [PreserveSig] int SetMute(int mute, ref Guid ctx);
        [PreserveSig] int GetMute(out int mute);
    }
}

sealed class WindowsPlatform(Func<AppConfig> config) : IAudioPlatform
{
    public IReadOnlyList<AudioDevice> Inputs() => Endpoints.All(Endpoints.Flow.Capture).Where(d => !d.IsVirtualCable).ToList();
    public IReadOnlyList<AudioDevice> Outputs() => Endpoints.All(Endpoints.Flow.Render);
    public AudioDevice? VirtualMic() => Endpoints.All(Endpoints.Flow.Render).FirstOrDefault(d => d.IsVirtualCable);
    public IAudioInput OpenMicrophone(string? id) => new MicCapture(id);
    public IAudioInput OpenRemoteCapture(string? processName) => new AppLoopbackCapture(processName);
    public IAudioOutput OpenOutput(string? deviceId, JitterBuffer source, Func<int, float[]?>? mixIn = null) => new DeviceRender(deviceId, source, deviceId is null ? "headphones" : "device");
    public ISessionVolume? RemoteVolume(string? processName) => processName is { Length: > 0 } ? new AppSessionVolume(processName) : null;
    public bool PushToTalkDown() => (Win32.GetAsyncKeyState(Win32.VirtualKey(config().PushToTalkKey)) & 0x8000) != 0;

    /// Running apps that look like voice-call applications, for the picker.
    public static List<string> CallApps()
    {
        string[] known = ["Discord", "Telegram", "Zoom", "Teams", "ms-teams", "Skype", "WhatsApp", "Viber", "slack", "chrome", "msedge", "firefox", "opera", "brave", "RobloxPlayerBeta", "steam", "TeamSpeak", "ts3client_win64", "Mumble", "Element", "Signal"];
        var running = Process.GetProcesses().Select(p => p.ProcessName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return known.Where(running.Contains).ToList();
    }
}

/// Windows' own OneCore voice: the emergency fallback when neural synthesis isn't available.
static class WindowsVoice
{
    public static async Task<short[]?> Speak(string text, string language, int rate = 24000)
    {
        try
        {
            using var synth = new Windows.Media.SpeechSynthesis.SpeechSynthesizer();
            var voice = Windows.Media.SpeechSynthesis.SpeechSynthesizer.AllVoices.FirstOrDefault(v => v.Language.StartsWith(language, StringComparison.OrdinalIgnoreCase));
            if (voice is null) { Log.Write($"windows voice: none for {language}"); return null; }
            synth.Voice = voice;
            using var stream = await synth.SynthesizeTextToStreamAsync(text);
            var bytes = new byte[stream.Size];
            using (var reader = new Windows.Storage.Streams.DataReader(stream.GetInputStreamAt(0)))
            {
                await reader.LoadAsync((uint)stream.Size);
                reader.ReadBytes(bytes);
            }
            var (f, r) = Pcm.ReadWav(bytes);
            var res = r == rate ? f : new Resampler(r, rate).Process(f);
            return Pcm.ToShort(res);
        }
        catch (Exception e) { Log.Write($"windows voice: failed {e.Message}"); return null; }
    }

    public static bool Has(string language)
    {
        try { return Windows.Media.SpeechSynthesis.SpeechSynthesizer.AllVoices.Any(v => v.Language.StartsWith(language, StringComparison.OrdinalIgnoreCase)); }
        catch { return false; }
    }
}
