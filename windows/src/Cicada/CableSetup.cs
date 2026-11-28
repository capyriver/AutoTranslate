using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Runtime.InteropServices;
using Cicada.Realtime;

namespace Cicada.App;

/// VB-Cable, the virtual microphone the call app listens to. Same approach as upstream Cicada:
/// downloaded from VB-Audio (never bundled: its license doesn't allow redistribution), checked
/// against a pinned SHA-256, installed by VB-Audio's own signed setup with Windows' UAC prompt.
/// Windows may make the new cable the default speaker/mic; the previous defaults are given back.
static class CableSetup
{
    public enum Result { Installed, AlreadyInstalled, DownloadFailed, BadPackage, Declined, Failed }

    public static bool Installed => Endpoints.All(Endpoints.Flow.Render).Any(d => d.IsVirtualCable);

    public static async Task<Result> Install(Action<string> progress)
    {
        if (Installed) return Result.AlreadyInstalled;
        progress("Downloading VB-Cable from vb-audio.com…");
        byte[] zip;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
            zip = await http.GetByteArrayAsync(Cicada.VirtualCable.PackageUrl);
        }
        catch (Exception e) { Log.Write($"cable: download failed {e.Message}"); return Result.DownloadFailed; }
        if (!Cicada.VirtualCable.Verify(zip)) { Log.Write("cable: package hash mismatch, not run"); return Result.BadPackage; }
        var dir = Path.Combine(Path.GetTempPath(), "cicada-vbcable");
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            using (var ms = new MemoryStream(zip)) ZipFile.ExtractToDirectory(ms, dir);
        }
        catch (Exception e) { Log.Write($"cable: extract failed {e.Message}"); return Result.Failed; }
        progress("Installing (Windows will ask for permission)…");
        var before = Defaults();
        var setup = Path.Combine(dir, "VBCABLE_Setup_x64.exe");
        try
        {
            using var p = Process.Start(new ProcessStartInfo(setup, "-i -h") { UseShellExecute = true, Verb = "runas", WorkingDirectory = dir });
            if (p is null) return Result.Failed;
            await p.WaitForExitAsync();
            Log.Write($"cable: setup exited {p.ExitCode}");
        }
        catch (System.ComponentModel.Win32Exception e) when (e.NativeErrorCode == 1223) { return Result.Declined; }
        catch (Exception e) { Log.Write($"cable: setup failed {e.Message}"); return Result.Failed; }
        for (int i = 0; i < 40; i++)
        {
            if (Installed) { await GiveBackDefaults(before); return Result.Installed; }
            await Task.Delay(500);
        }
        return Result.Failed;
    }

    static async Task GiveBackDefaults(Dictionary<string, string> before)
    {
        var cables = Endpoints.All(Endpoints.Flow.Render).Concat(Endpoints.All(Endpoints.Flow.Capture)).Where(d => d.IsVirtualCable).Select(d => d.Id).ToHashSet();
        for (int i = 0; i < 8; i++)
        {
            foreach (var (key, id) in Cicada.CableDefaults.Restore(before, Defaults(), cables.Contains))
                Log.Write($"cable: default {key} given back {SetDefault(id, int.Parse(key[2..]))}");
            await Task.Delay(500);
        }
    }

    static Dictionary<string, string> Defaults()
    {
        var map = new Dictionary<string, string>();
        foreach (var flow in new[] { Endpoints.Flow.Render, Endpoints.Flow.Capture })
            for (var role = 0; role < 3; role++)
                if (Endpoints.DefaultId(flow, role) is { } id) map[$"{(int)flow}/{role}"] = id;
        return map;
    }

    static bool SetDefault(string id, int role)
    {
        try
        {
            var policy = (IPolicyConfig)new PolicyConfigClient();
            var hr = policy.SetDefaultEndpoint(id, role);
            Marshal.ReleaseComObject(policy);
            return hr == 0;
        }
        catch { return false; }
    }

    [ComImport, Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")] class PolicyConfigClient { }

    [ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat(IntPtr a, IntPtr b);
        [PreserveSig] int GetDeviceFormat(IntPtr a, int b, IntPtr c);
        [PreserveSig] int ResetDeviceFormat(IntPtr a);
        [PreserveSig] int SetDeviceFormat(IntPtr a, IntPtr b, IntPtr c);
        [PreserveSig] int GetProcessingPeriod(IntPtr a, int b, IntPtr c, IntPtr d);
        [PreserveSig] int SetProcessingPeriod(IntPtr a, IntPtr b);
        [PreserveSig] int GetShareMode(IntPtr a, IntPtr b);
        [PreserveSig] int SetShareMode(IntPtr a, IntPtr b);
        [PreserveSig] int GetPropertyValue(IntPtr a, IntPtr b, IntPtr c);
        [PreserveSig] int SetPropertyValue(IntPtr a, IntPtr b, IntPtr c);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, int role);
        [PreserveSig] int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string id, int visible);
    }
}

/// Plays a clip on a device (previews, device tests).
static class Player
{
    static DeviceRender? current;
    static JitterBuffer? buffer;

    /// `status` gets "▶ device · format" once the device is open, or the error if it can't play.
    public static void Play(short[] pcm, int rate, string? deviceId = null, Action<string>? status = null)
    {
        Stop();
        buffer = new JitterBuffer(rate);
        buffer.Push(pcm);
        buffer.MarkEnd();
        current = new DeviceRender(deviceId, buffer, "preview");
        var r = current;
        if (status is not null)
        {
            var ui = System.Windows.Application.Current?.Dispatcher;
            void Post(string m) { if (ui is null) status(m); else ui.BeginInvoke(() => status(m)); }
            r.Opened += () => Post($"▶ {r.Name} · {r.Format}");
            r.Failed += e => Post((Strings.Language == "ru" ? "Не удалось воспроизвести: " : "Playback failed: ") + e);
        }
        current.Start();
        var b = buffer; var c = current;
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(pcm.Length / (double)rate + 0.6));
            if (ReferenceEquals(current, c)) Stop();
        });
    }

    public static void Stop()
    {
        current?.Stop();
        current = null;
        buffer = null;
    }

    public static short[] Tone(double seconds = 0.8, double hz = 660, int rate = 24000) =>
        Enumerable.Range(0, (int)(seconds * rate)).Select(i =>
        {
            double env = Math.Min(1, Math.Min(i, seconds * rate - i) / (0.02 * rate));
            return (short)(0.25 * env * Math.Sin(2 * Math.PI * hz * i / rate) * 32767);
        }).ToArray();
}
