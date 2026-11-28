using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cicada.Realtime;

public enum PerformanceMode { UltraFast, Balanced, MaxQuality }

public static class Modes
{
    public static string Wire(PerformanceMode m) => m switch
    {
        PerformanceMode.UltraFast => "ultra_fast",
        PerformanceMode.MaxQuality => "max_quality",
        _ => "balanced",
    };

    public static PerformanceMode Parse(string? s) => s switch
    {
        "ultra_fast" => PerformanceMode.UltraFast,
        "max_quality" => PerformanceMode.MaxQuality,
        _ => PerformanceMode.Balanced,
    };
}

/// Everything the user chooses, stored as JSON in %LOCALAPPDATA%\Cicada\settings.json. Unknown or
/// invalid values are repaired to defaults on load (`Validate`), never crash the app.
public sealed class AppConfig
{
    public int Version { get; set; } = 1;
    public string UiLanguage { get; set; } = "ru";             // "ru" | "en"
    public string Theme { get; set; } = "dark";                // "dark" | "light"
    public bool ReducedMotion { get; set; }
    public PerformanceMode Mode { get; set; } = PerformanceMode.UltraFast;
    public bool ModeChosenByUser { get; set; }

    public string MyLanguage { get; set; } = "ru";
    public string TheirLanguage { get; set; } = "en";

    public string? MicrophoneId { get; set; }                 // null: Windows default
    public string? HeadphonesId { get; set; }                 // null: Windows default
    public string? VirtualMicId { get; set; }                 // null: VB-Cable "CABLE Input" if present
    public string? RemoteApp { get; set; }                    // process name (e.g. "Discord"); null: all apps except Cicada

    public double OriginalVolume { get; set; } = 0.35;        // the remote app's own audio (0..1)
    public double TranslatedVolume { get; set; } = 1.0;       // translated speech in my headphones
    public double OutgoingVolume { get; set; } = 1.0;         // my translated voice into the virtual mic
    public bool MuteOriginalIncoming { get; set; }
    public bool TranslationOnlyOutgoing { get; set; } = true; // remote hears only my translated voice
    public bool MonitorMyTranslation { get; set; }            // hear my own translated voice too
    public bool OnSpeakers { get; set; }                      // no headphones: mute my mic while their translation plays

    public bool PushToTalk { get; set; }
    public string PushToTalkKey { get; set; } = "RightCtrl";
    public bool BargeIn { get; set; } = true;                 // my speech ducks incoming translated speech

    public string? MyVoiceProfile { get; set; }                // engine voice id
    public bool CloneRemoteVoice { get; set; } = true;
    public double VoiceSpeed { get; set; } = 1.0;
    public double VoicePitch { get; set; }

    public bool SaveTranscripts { get; set; }                  // off: nothing is written to disk
    public bool SaveRecordings { get; set; }
    public bool Telemetry { get; set; }                        // always false: there is no telemetry
    public bool SetupCompleted { get; set; }
    public string? InstallProfile { get; set; }                // "cpu" | "gpu", chosen on the first-run screen
    public string? BenchmarkSummary { get; set; }

    [JsonIgnore] public string? LoadProblem { get; private set; }

    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        PropertyNameCaseInsensitive = true,
    };

    public static AppConfig Load(string path)
    {
        AppConfig c;
        string? problem = null;
        try
        {
            c = File.Exists(path) ? JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(path), Json) ?? new AppConfig() : new AppConfig();
        }
        catch (Exception e)
        {
            problem = $"settings.json was unreadable ({e.GetType().Name}); defaults restored, the old file kept as settings.bad.json";
            try { File.Copy(path, Path.ChangeExtension(path, ".bad.json"), true); } catch { }
            c = new AppConfig();
        }
        var fixes = c.Validate();
        if (fixes.Count > 0) problem = (problem is null ? "" : problem + "; ") + "repaired: " + string.Join(", ", fixes);
        c.LoadProblem = problem;
        return c;
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
        File.Move(tmp, path, true);
    }

    /// Repairs out-of-range values; returns what was fixed.
    public List<string> Validate()
    {
        var f = new List<string>();
        if (UiLanguage is not ("ru" or "en")) { UiLanguage = "ru"; f.Add("UiLanguage"); }
        if (Theme is not ("dark" or "light")) { Theme = "dark"; f.Add("Theme"); }
        if (MyLanguage is not ("ru" or "en")) { MyLanguage = "ru"; f.Add("MyLanguage"); }
        if (TheirLanguage is not ("ru" or "en") || TheirLanguage == MyLanguage) { TheirLanguage = MyLanguage == "ru" ? "en" : "ru"; f.Add("TheirLanguage"); }
        if (!Enum.IsDefined(Mode)) { Mode = PerformanceMode.Balanced; f.Add("Mode"); }
        OriginalVolume = Clamp(OriginalVolume, 0, 1, "OriginalVolume", f);
        TranslatedVolume = Clamp(TranslatedVolume, 0, 1.5, "TranslatedVolume", f);
        OutgoingVolume = Clamp(OutgoingVolume, 0, 1.5, "OutgoingVolume", f);
        VoiceSpeed = Clamp(VoiceSpeed, 0.75, 1.35, "VoiceSpeed", f);
        VoicePitch = Clamp(VoicePitch, -4, 4, "VoicePitch", f);
        if (Telemetry) { Telemetry = false; f.Add("Telemetry"); }
        if (InstallProfile is not (null or "cpu" or "gpu")) { InstallProfile = null; f.Add("InstallProfile"); }
        if (string.IsNullOrWhiteSpace(PushToTalkKey)) { PushToTalkKey = "RightCtrl"; f.Add("PushToTalkKey"); }
        return f;
    }

    static double Clamp(double v, double lo, double hi, string name, List<string> f)
    {
        if (double.IsNaN(v) || v < lo || v > hi) { f.Add(name); return double.IsNaN(v) ? lo : Math.Clamp(v, lo, hi); }
        return v;
    }
}

/// Where everything lives. All of it is under one per-user folder; nothing goes to the cloud.
public sealed class AppPaths
{
    public string Root { get; }
    public AppPaths(string? root = null)
    {
        Root = root ?? Environment.GetEnvironmentVariable("CICADA_HOME")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CapyTranslate");
    }

    public string Settings => Path.Combine(Root, "settings.json");
    public string Runtime => Path.Combine(Root, "runtime");          // private Python
    public string Python => OperatingSystem.IsWindows() ? Path.Combine(Runtime, "python", "python.exe") : Path.Combine(Runtime, "python", "bin", "python3");
    public string Engine => Path.Combine(Root, "engine");            // engine source (extracted from the exe)
    public string Models => Environment.GetEnvironmentVariable("CICADA_MODELS") ?? Path.Combine(Root, "models");
    public string Data => Path.Combine(Root, "data");                // voice profiles, transcripts if enabled
    public string Logs => Path.Combine(Root, "logs");
    public string Processes => Path.Combine(Root, "processes.json");
    public string Downloads => Path.Combine(Root, "downloads");

    public void Ensure()
    {
        foreach (var d in new[] { Root, Data, Logs, Downloads }) Directory.CreateDirectory(d);
    }
}
