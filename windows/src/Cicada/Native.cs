using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Cicada.Realtime;

namespace Cicada.App;

/// Every process Cicada starts (the engine, and llama-server which the engine starts) lives in this
/// Job Object. JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE: when CapyTranslate.exe's last handle to the job closes
/// (normal exit, crash, Task Manager "End task") Windows kills them all. Nothing is orphaned.
sealed class JobObjectGuard : IProcessGuard
{
    readonly IntPtr job;
    public string Kind => "job-object(kill-on-close)";

    public JobObjectGuard()
    {
        job = CreateJobObject(IntPtr.Zero, null);
        if (job == IntPtr.Zero) throw new Win32Exception();
        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        int size = Marshal.SizeOf(info);
        var p = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, p, false);
            if (!SetInformationJobObject(job, 9 /* JobObjectExtendedLimitInformation */, p, (uint)size)) throw new Win32Exception();
        }
        finally { Marshal.FreeHGlobal(p); }
    }

    public void Adopt(Process p)
    {
        if (!AssignProcessToJobObject(job, p.Handle))
        {
            var err = Marshal.GetLastWin32Error();
            Log.Write($"job: assign failed {err}; killing the process rather than leaving it unguarded");
            try { p.Kill(true); } catch { }
            throw new Win32Exception(err);
        }
    }

    /// Processes currently in the job (Diagnostics shows them).
    public int[] Members()
    {
        int n = 64 + 2;
        var buf = Marshal.AllocHGlobal(8 + n * IntPtr.Size);
        try
        {
            if (!QueryInformationJobObject(job, 3 /* JobObjectBasicProcessIdList */, buf, (uint)(8 + n * IntPtr.Size), IntPtr.Zero)) return [];
            int count = Marshal.ReadInt32(buf, 4);
            var ids = new int[count];
            for (int i = 0; i < count; i++) ids[i] = (int)Marshal.ReadIntPtr(buf, 8 + i * IntPtr.Size);
            return ids;
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    public void Dispose() { if (job != IntPtr.Zero) CloseHandle(job); }

    const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

    [StructLayout(LayoutKind.Sequential)]
    struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct IO_COUNTERS { public ulong a, b, c, d, e, f; }

    [StructLayout(LayoutKind.Sequential)]
    struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr CreateJobObject(IntPtr a, string? name);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetInformationJobObject(IntPtr job, int cls, IntPtr info, uint len);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool QueryInformationJobObject(IntPtr job, int cls, IntPtr info, uint len, IntPtr ret);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool CloseHandle(IntPtr h);
}

static class Log
{
    static readonly object gate = new();
    static string? file;
    public static void Init(string folder)
    {
        Directory.CreateDirectory(folder);
        file = Path.Combine(folder, "cicada.log");
        try { if (File.Exists(file) && new FileInfo(file).Length > 4_000_000) File.Move(file, file + ".old", true); } catch { }
    }

    public static void Write(string line)
    {
        var s = $"{DateTime.Now:HH:mm:ss.fff} {line}";
        Debug.WriteLine(s);
        lock (gate)
        {
            Tail.Add(s);
            if (Tail.Count > 400) Tail.RemoveAt(0);
            if (file is not null) try { File.AppendAllText(file, s + Environment.NewLine); } catch { }
        }
    }

    public static readonly List<string> Tail = [];
}

static class Win32
{
    [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int vk);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string? cls, string title);
    [DllImport("dwmapi.dll")] public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    public static int VirtualKey(string name) => name switch
    {
        "RightCtrl" => 0xA3, "LeftCtrl" => 0xA2, "RightAlt" => 0xA5, "CapsLock" => 0x14, "F13" => 0x7C, "F14" => 0x7D,
        "MouseX1" => 0x05, "MouseX2" => 0x06, _ => 0xA3,
    };

    /// Dark title bar / Mica backdrop where the OS supports it (Windows 11). Harmless elsewhere.
    public static void DarkChrome(IntPtr hwnd, bool dark)
    {
        int v = dark ? 1 : 0;
        DwmSetWindowAttribute(hwnd, 20 /* DWMWA_USE_IMMERSIVE_DARK_MODE */, ref v, 4);
        int round = 2; // DWMWCP_ROUND
        DwmSetWindowAttribute(hwnd, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, ref round, 4);
    }
}
