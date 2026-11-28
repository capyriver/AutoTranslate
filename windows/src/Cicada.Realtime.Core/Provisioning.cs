using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cicada.Realtime;

/// One installable piece: a file with a known size and SHA-256, from a URL or from the offline
/// package. `Kind`: "file" (copied to Dest), "zip" (extracted into Dest), "wheel" (kept for pip).
public sealed class Component
{
    public string Id { get; set; } = "";
    public string Kind { get; set; } = "file";
    public string Url { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public long Size { get; set; }
    public string Dest { get; set; } = "";              // relative to the Cicada root
    public string Group { get; set; } = "core";         // core | gpu | model:<name> | llm | tts
    public bool Optional { get; set; }
    public string License { get; set; } = "";
}

public sealed class Manifest
{
    public int Version { get; set; } = 1;
    public string PythonVersion { get; set; } = "3.12";
    public List<Component> Components { get; set; } = [];
    public List<string> PipRequirements { get; set; } = [];     // name==version, hashes inside wheels
    public List<List<string>> PostInstall { get; set; } = [];   // private-python argv, "{root}" = Cicada root

    static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNameCaseInsensitive = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault };
    public static Manifest Parse(string json) => JsonSerializer.Deserialize<Manifest>(json, Json) ?? new Manifest();
    public string ToJson() => JsonSerializer.Serialize(this, Json);
}

public sealed record InstallCheck(bool RuntimeOk, bool EngineOk, IReadOnlyList<string> MissingModels, IReadOnlyList<string> Notes)
{
    public bool Ready => RuntimeOk && EngineOk && MissingModels.Count == 0;
    public string? Problem => !RuntimeOk ? "runtime: private Python not installed" : !EngineOk ? "runtime: engine files missing"
        : MissingModels.Count > 0 ? "models: " + string.Join(", ", MissingModels) : null;
}

/// What gets installed for each hardware choice on the first-run screen.
public static class InstallProfiles
{
    // GPU keeps the small CPU recognizer too: it is the fallback if CUDA runs out of memory.
    public static readonly string[] Cpu = ["core", "mt-src", "mt", "asr-cpu", "fasttts"];
    public static readonly string[] Gpu = ["core", "mt-src", "mt", "asr-cpu", "fasttts", "asr", "llm", "tts", "llama"];
    public static string[] Groups(string profile) => profile == "gpu" ? Gpu : Cpu;

    public static List<Component> Select(Manifest m, string profile)
    {
        var g = Groups(profile).ToHashSet();
        return m.Components.Where(c => g.Contains(c.Group)).ToList();
    }

    /// Display rows: wheels collapse into one "runtime" row, model files into one row per model.
    public static List<(string Key, long Bytes)> Summary(IEnumerable<Component> comps)
    {
        static string Key(Component c) => c.Group switch
        {
            "core" => c.Kind == "zip" ? "python" : "runtime",
            "asr" => "asr-turbo", "asr-cpu" => "asr-small", "mt-src" or "mt" => "opus-mt",
            "llm" => "llm", "tts" => "tts", "llama" => "llama", "fasttts" => "fasttts", _ => c.Group,
        };
        return comps.GroupBy(Key).Select(g => (g.Key, g.Sum(c => c.Size))).ToList();
    }
}

public sealed class Provisioner(AppPaths paths, Action<string>? log = null)
{
    readonly Action<string> log = log ?? (_ => { });

    /// What START needs: Python, engine, one recognizer, the opus-mt pair; the LLM and the TTS
    /// are needed for BALANCED/MAX and cloned voices (missing ones are reported as notes, and the
    /// engine falls back: opus-mt translation, Windows voice).
    public InstallCheck Check(PerformanceMode mode)
    {
        var notes = new List<string>();
        var missing = new List<string>();
        bool rt = File.Exists(paths.Python);
        bool eng = File.Exists(Path.Combine(paths.Engine, "cicada_engine", "__main__.py"));
        var m = paths.Models;
        string[] asr = ["whisper-large-v3-turbo", "whisper-medium", "whisper-small"];
        if (!asr.Any(a => File.Exists(Path.Combine(m, "asr", a, "model.bin")))) missing.Add("asr/whisper-large-v3-turbo");
        foreach (var p in new[] { "opus-mt-ru-en", "opus-mt-en-ru" })
            if (!File.Exists(Path.Combine(m, "mt", p, "model.bin"))) missing.Add("mt/" + p);
        // The fast voice is what ULTRA FAST speaks with and what every other mode falls back to
        // (CPU, safe GPU mode): required in all modes, or cloning silently becomes the Windows voice.
        if (!File.Exists(Path.Combine(m, "tts", "openvoice", "converter", "checkpoint.pth"))
            || !Directory.Exists(Path.Combine(m, "tts", "piper"))
            || Directory.GetFiles(Path.Combine(m, "tts", "piper"), "*.onnx", SearchOption.AllDirectories).Length < 4)
            missing.Add("tts/fast-voice");
        if (!File.Exists(Path.Combine(m, "tts", "Qwen3-TTS-12Hz-0.6B-Base", "model.safetensors"))) notes.Add("Qwen3-TTS missing: the fast voice speaks");
        if (mode != PerformanceMode.UltraFast && !File.Exists(Path.Combine(m, "llm", "Qwen3-4B-Instruct-2507-Q4_K_M.gguf"))) notes.Add("llm missing: opus-mt will translate");
        return new InstallCheck(rt, eng, missing, notes);
    }

    /// The offline package sits next to CapyTranslate.exe (or the installer) as a folder, or as the
    /// release's split archive CapyTranslate-Offline-Package.zip.001, .002… (unpacked here in place).
    public static string? FindOfflinePackage(string exeDir, Action<string>? progress = null)
    {
        var dirs = new List<string> { exeDir, Path.GetDirectoryName(exeDir.TrimEnd(Path.DirectorySeparatorChar)) ?? exeDir,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads") };
        // The installer records the folder it ran from (the offline package is usually beside it).
        try { var hint = Path.Combine(exeDir, "offline-path.txt"); if (File.Exists(hint)) dirs.Insert(0, File.ReadAllText(hint).Trim()); } catch { }
        foreach (var d in dirs.Where(Directory.Exists))
        {
            var p = Path.Combine(d, "CapyTranslate-Offline-Package");
            if (File.Exists(Path.Combine(p, "manifest.json"))) return p;
            var first = Path.Combine(d, "CapyTranslate-Offline-Package.zip.001");
            if (File.Exists(first))
            {
                try { return UnpackSplit(d, progress); }
                catch (Exception e) { progress?.Invoke("offline package: " + e.Message); }
            }
        }
        return null;
    }

    /// Reads the parts as one stream (no joined copy on disk) and extracts the stored zip next to them.
    public static string UnpackSplit(string dir, Action<string>? progress = null)
    {
        var parts = Directory.GetFiles(dir, "CapyTranslate-Offline-Package.zip.*").Where(f => int.TryParse(Path.GetExtension(f).TrimStart('.'), out _)).OrderBy(f => f).ToList();
        var sums = Path.Combine(dir, "CapyTranslate-Offline-Package.sha256");
        if (File.Exists(sums))
        {
            var expected = File.ReadAllLines(sums).Where(l => l.Length > 66).ToDictionary(l => l[66..].Trim(), l => l[..64]);
            foreach (var part in parts)
            {
                progress?.Invoke("verifying " + Path.GetFileName(part));
                if (!expected.TryGetValue(Path.GetFileName(part), out var want) || Sha256Of(part).GetAwaiter().GetResult() != want)
                    throw new InvalidDataException(Path.GetFileName(part) + ": checksum mismatch");
            }
        }
        using var stream = new MultiPartStream(parts);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        foreach (var e in zip.Entries)
        {
            var dest = Path.GetFullPath(Path.Combine(dir, e.FullName));
            if (!dest.StartsWith(Path.GetFullPath(dir))) throw new InvalidDataException("bad path in archive");
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            if (File.Exists(dest) && new FileInfo(dest).Length == e.Length) continue;
            progress?.Invoke("unpacking " + e.Name);
            e.ExtractToFile(dest, true);
        }
        return Path.Combine(dir, "CapyTranslate-Offline-Package");
    }

    /// Runs the manifest's post-install steps with the private Python (e.g. model conversion).
    public async Task<(int Code, string Output)> RunPostInstall(Manifest m, CancellationToken ct)
    {
        var all = new StringBuilderLite();
        foreach (var argv in m.PostInstall)
        {
            var psi = new ProcessStartInfo(paths.Python) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in argv) psi.ArgumentList.Add(a.Replace("{root}", paths.Root));
            psi.Environment["PYTHONNOUSERSITE"] = "1";
            using var p = Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEndAsync(ct);
            var e = p.StandardError.ReadToEndAsync(ct);
            await p.WaitForExitAsync(ct);
            all.Add(await o); all.Add(await e);
            if (p.ExitCode != 0) return (p.ExitCode, all.ToString());
        }
        return (0, all.ToString());
    }

    sealed class StringBuilderLite { readonly System.Text.StringBuilder b = new(); public void Add(string s) { if (b.Length < 20000) b.Append(s); } public override string ToString() => b.ToString(); }

    public static async Task<string> Sha256Of(string file, CancellationToken ct = default)
    {
        await using var f = File.OpenRead(file);
        return Convert.ToHexString(await SHA256.HashDataAsync(f, ct)).ToLowerInvariant();
    }

    public async Task<bool> IsInstalled(Component c, CancellationToken ct)
    {
        var marker = MarkerPath(c);
        if (!File.Exists(marker)) return false;
        return (await File.ReadAllTextAsync(marker, ct)).Trim() == c.Sha256;
    }

    string MarkerPath(Component c) => Path.Combine(paths.Root, "installed", c.Id.Replace('/', '_') + ".sha256");

    /// Gets the component's file (offline package first, else download with resume), verifies its
    /// SHA-256, then installs it. A file that fails verification is deleted and never used.
    public async Task Install(Component c, string? offlineDir, HttpClient http, IProgress<(long Done, long Total)>? progress, CancellationToken ct)
    {
        if (await IsInstalled(c, ct)) return;
        Directory.CreateDirectory(paths.Downloads);
        var file = Path.Combine(paths.Downloads, c.Id.Replace('/', '_'));
        string? local = offlineDir is null ? null : Path.Combine(offlineDir, "files", c.Id.Replace('/', '_'));
        if (local is not null && File.Exists(local)) file = local;
        else
        {
            if (string.IsNullOrEmpty(c.Url)) throw new InvalidOperationException($"{c.Id}: not in the offline package and no download URL");
            await Download(c, file, http, progress, ct);
        }
        var sum = await Sha256Of(file, ct);
        if (!string.Equals(sum, c.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            if (file.StartsWith(paths.Downloads)) File.Delete(file);
            throw new InvalidDataException($"{c.Id}: checksum mismatch (expected '{c.Sha256}', got '{sum}', {new FileInfo(file).Length} bytes)");
        }
        var dest = Path.Combine(paths.Root, c.Dest);
        switch (c.Kind)
        {
            case "zip":
                Directory.CreateDirectory(dest);
                ZipFile.ExtractToDirectory(file, dest, overwriteFiles: true);
                break;
            case "wheel":
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(file, dest, true);
                break;
            default:
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                if (!string.Equals(Path.GetFullPath(file), Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase)) File.Copy(file, dest, true);
                break;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(MarkerPath(c))!);
        await File.WriteAllTextAsync(MarkerPath(c), c.Sha256, ct);
        if (file.StartsWith(paths.Downloads) && c.Kind != "file") File.Delete(file);
        log($"installed {c.Id}");
    }

    static async Task Download(Component c, string file, HttpClient http, IProgress<(long, long)>? progress, CancellationToken ct)
    {
        var part = file + ".part";
        long have = File.Exists(part) ? new FileInfo(part).Length : 0;
        using var req = new HttpRequestMessage(HttpMethod.Get, c.Url);
        if (have > 0) req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(have, null);
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (have > 0 && resp.StatusCode != System.Net.HttpStatusCode.PartialContent) have = 0;
        resp.EnsureSuccessStatusCode();
        long total = c.Size > 0 ? c.Size : have + (resp.Content.Headers.ContentLength ?? 0);
        await using (var outp = new FileStream(part, have > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
        await using (var inp = await resp.Content.ReadAsStreamAsync(ct))
        {
            var buf = new byte[1 << 20];
            long done = have;
            int n;
            var sw = Stopwatch.StartNew();
            while ((n = await inp.ReadAsync(buf, ct)) > 0)
            {
                await outp.WriteAsync(buf.AsMemory(0, n), ct);
                done += n;
                if (sw.ElapsedMilliseconds > 200) { progress?.Report((done, total)); sw.Restart(); }
            }
            progress?.Report((done, total));
        }
        File.Move(part, file, true);
    }

    /// After the Python zip and wheels are in place: make the embeddable Python see site-packages
    /// and install the wheels offline (no network, no console window).
    public async Task<(int Code, string Output)> InstallWheels(string wheelDir, IEnumerable<string> requirements, CancellationToken ct)
    {
        var py = paths.Python;
        var pyDir = Path.GetDirectoryName(py)!;
        foreach (var pth in Directory.GetFiles(pyDir, "python3*._pth"))
        {
            var lines = File.ReadAllLines(pth).ToList();
            if (!lines.Contains("import site")) lines.RemoveAll(l => l.Trim() == "#import site");
            if (!lines.Contains("import site")) lines.Add("import site");
            if (!lines.Contains("Lib\\site-packages")) lines.Insert(0, "Lib\\site-packages");
            // A ._pth file makes Python ignore PYTHONPATH (isolated mode): list the engine folder here
            // (runtime\python -> ..\..\engine) so `python -m cicada_engine` finds it.
            if (!lines.Contains("..\\..\\engine")) lines.Insert(1, "..\\..\\engine");
            File.WriteAllLines(pth, lines);
        }
        var pipWheel = Directory.GetFiles(wheelDir, "pip-*.whl").FirstOrDefault() ?? throw new FileNotFoundException("pip wheel missing in " + wheelDir);
        var psi = new ProcessStartInfo(py) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { Path.Combine(pipWheel, "pip"), "install", "--no-index", "--find-links", wheelDir, "--no-warn-script-location", "--disable-pip-version-check" })
            psi.ArgumentList.Add(a);
        foreach (var r in requirements) psi.ArgumentList.Add(r);
        psi.Environment["PYTHONNOUSERSITE"] = "1";
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEndAsync(ct);
        var e = p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        return (p.ExitCode, (await o) + (await e));
    }

    /// Engine source ships inside CapyTranslate.exe (zip resource); extract when the version changes.
    public static bool ExtractEngine(Stream zip, string version, string dest)
    {
        var stamp = Path.Combine(dest, ".version");
        if (File.Exists(stamp) && File.ReadAllText(stamp).Trim() == version) return false;
        if (Directory.Exists(dest)) Directory.Delete(dest, true);
        Directory.CreateDirectory(dest);
        using (var a = new ZipArchive(zip, ZipArchiveMode.Read))
            a.ExtractToDirectory(dest, overwriteFiles: true);
        File.WriteAllText(stamp, version);
        return true;
    }

    public static long FreeBytes(string path)
    {
        try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace; } catch { return -1; }
    }

    /// Delete voice profiles, transcripts and recordings (Settings › Privacy).
    public int DeleteUserData()
    {
        int n = 0;
        foreach (var d in new[] { Path.Combine(paths.Data, "voices"), Path.Combine(paths.Data, "transcripts"), Path.Combine(paths.Data, "recordings") })
            if (Directory.Exists(d)) { n += Directory.GetFiles(d, "*", SearchOption.AllDirectories).Length; Directory.Delete(d, true); }
        return n;
    }
}

/// Several files read as one seekable stream (the split offline archive).
public sealed class MultiPartStream : Stream
{
    readonly List<FileStream> parts;
    readonly long[] starts;
    readonly long length;
    long pos;

    public MultiPartStream(IEnumerable<string> files)
    {
        parts = files.Select(f => new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20)).ToList();
        starts = new long[parts.Count];
        long s = 0;
        for (int i = 0; i < parts.Count; i++) { starts[i] = s; s += parts[i].Length; }
        length = s;
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => length;
    public override long Position { get => pos; set => pos = value; }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => pos = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => pos + offset, _ => length + offset };
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (pos >= length) return 0;
        int i = Array.FindLastIndex(starts, s => s <= pos);
        var f = parts[i];
        f.Position = pos - starts[i];
        int n = f.Read(buffer, offset, (int)Math.Min(count, f.Length - f.Position));
        pos += n;
        return n;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) foreach (var p in parts) p.Dispose();
        base.Dispose(disposing);
    }
}
