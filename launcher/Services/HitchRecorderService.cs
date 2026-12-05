using System.IO;
using System.Text.RegularExpressions;

namespace GlidepathManager.Services;

/// <summary>What the hitch recorder ([Diagnostics] HitchRecorder) saw during the hitches, summed up.</summary>
public class HitchFindings
{
    public DateTime When { get; init; }
    public int Hitches { get; set; }
    /// <summary>The thread that presents frames: share of its samples per kind of work (0..1), largest first.</summary>
    public List<(string What, double Share)> FrameThread { get; } = new();
    /// <summary>All other threads, counting only samples that were working (not waiting): share per kind of work.</summary>
    public List<(string What, double Share)> Busy { get; } = new();
}

/// <summary>
/// Reads glidepath_hitches.txt (sampler.cpp). Each hitch lists the busiest threads with their sampled
/// top-of-stack ("self:") locations; those are sorted into kinds of work a player can make sense of:
/// waiting on the GPU, waiting on other threads, the game's code, the graphics driver, physics, UI...
/// </summary>
public static class HitchRecorderService
{
    public const string FileName = "glidepath_hitches.txt";
    static readonly Regex HitchRx = new(@"^HITCH ([\d.]+) ms", RegexOptions.Compiled);
    static readonly Regex EntryRx = new(@"([^|]+?) x(\d+)\s*(?:\||$)", RegexOptions.Compiled);

    public static HitchFindings? Read(string binDir, string exeName, double minMs = 20, double maxMs = 250)
    {
        string path = Path.Combine(binDir, FileName);
        if (!File.Exists(path)) return null;
        var when = File.GetLastWriteTime(path);
        if (DateTime.Now - when > TimeSpan.FromDays(7)) return null;
        var f = new HitchFindings { When = when };
        var frame = new Dictionary<string, double>();
        var busy = new Dictionary<string, double>();
        string exe = Path.GetFileName(exeName).ToLowerInvariant();
        bool inHitch = false, framesThread = false;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs);
            string? line;
            while ((line = sr.ReadLine()) != null)
            {
                var m = HitchRx.Match(line);
                if (m.Success)
                {
                    double ms = double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                    inHitch = ms >= minMs && ms < maxMs;   // loading pauses are left out
                    if (inHitch) f.Hitches++;
                    continue;
                }
                if (!inHitch) continue;
                if (line.StartsWith("  ") && !line.StartsWith("    ")) { framesThread = line.Contains("(presents frames)"); continue; }
                string t = line.TrimStart();
                if (!t.StartsWith("self:")) continue;
                foreach (Match e in EntryRx.Matches(t.Substring(5)))
                {
                    string loc = e.Groups[1].Value.Trim();
                    double n = double.Parse(e.Groups[2].Value);
                    string what = Classify(loc, exe, out bool waiting);
                    if (framesThread) Add(frame, what, n);
                    else if (!waiting) Add(busy, what, n);
                }
            }
        }
        catch { return null; }
        if (f.Hitches < 3) return null;
        Fill(f.FrameThread, frame);
        Fill(f.Busy, busy);
        return f;
    }

    static void Add(Dictionary<string, double> d, string k, double n) => d[k] = d.TryGetValue(k, out var v) ? v + n : n;
    static void Fill(List<(string, double)> list, Dictionary<string, double> d)
    {
        double total = d.Values.Sum();
        if (total <= 0) return;
        list.AddRange(d.OrderByDescending(kv => kv.Value).Select(kv => (kv.Key, kv.Value / total)));
    }

    public const string WaitGpu = "waiting on the graphics card", WaitThreads = "waiting on the game's other threads",
                        Sleeping = "sleeping (frame pacing or a limiter)", GameCode = "the game's own code",
                        Driver = "the graphics driver (often building shaders)", Overlays = "overlays (RivaTuner, Steam, NVIDIA)";

    static string Classify(string loc, string exe, out bool waiting)
    {
        waiting = false;
        string l = loc.ToLowerInvariant();
        int cut = l.IndexOfAny(new[] { '!', '+' });
        string mod = cut > 0 ? l[..cut] : l;
        string fn = l.Contains('!') ? l[(l.IndexOf('!') + 1)..] : "";
        if (fn.Contains("waitforsynchronizationobjectfromcpu") || fn.Contains("waitforsynchronizationobject")) { waiting = true; return WaitGpu; }
        if (fn.Contains("delayexecution") || fn.Contains("sleepex")) { waiting = true; return Sleeping; }
        if (fn.Contains("waitforalertbythreadid") || fn.Contains("waitforsingleobject") || fn.Contains("waitformultipleobjects") ||
            fn.Contains("sleepconditionvariable") || fn.Contains("removeiocompletion") || fn.Contains("waitforworkviaworkerfactory") ||
            fn.Contains("waitforkeyedevent") || fn.Contains("signalandwaitforsingleobject"))
        { waiting = true; return WaitThreads; }
        if (mod == exe) return GameCode;
        if (mod.StartsWith("nvgpucomp") || mod.StartsWith("nvwgf2um") || mod.StartsWith("nvrtum") || mod.StartsWith("amdxc") ||
            mod.StartsWith("amdxx") || mod.StartsWith("atidxx") || mod.StartsWith("igc64") || mod.StartsWith("igd")) return Driver;
        if (mod.StartsWith("d3d12") || mod == "dxgi.dll" || mod == "win32u.dll" || mod.StartsWith("dxcore")) return "DirectX 12 and Windows' graphics";
        if (mod.StartsWith("physx") || mod.StartsWith("nvcloth") || mod.StartsWith("pxfoundation") || mod.StartsWith("havok")) return "physics and cloth";
        if (mod.StartsWith("cohtml") || mod.StartsWith("renoir") || mod.StartsWith("v8") || mod.StartsWith("gameface")) return "the game's menus and HUD";
        if (mod.StartsWith("bink") || mod.StartsWith("mfreadwrite") || mod.StartsWith("mediadecoders") || mod.StartsWith("mfplat")) return "video playback";
        if (mod.StartsWith("xaudio") || mod.StartsWith("fmod") || mod.StartsWith("wwise") || mod.StartsWith("audioses") || mod.StartsWith("aksoundengine")) return "audio";
        if (mod.StartsWith("sl.") || mod.Contains("nvngx") || mod.StartsWith("amd_fidelityfx") || mod.StartsWith("libxess")) return "DLSS / FSR / XeSS";
        if (mod.StartsWith("rtsshooks") || mod.StartsWith("gameoverlayrenderer") || mod.StartsWith("nvspcap") || mod.StartsWith("discordhook") ||
            mod.StartsWith("overlay64")) return Overlays;
        if (mod == "winmm.dll" || mod == "version.dll") return "Glidepath";
        if (mod is "ntdll.dll" or "kernelbase.dll" or "kernel32.dll" or "ucrtbase.dll" || mod.StartsWith("vcruntime") || mod.StartsWith("msvcp"))
            return "memory and file work in Windows";
        if (mod.StartsWith("oo2core") || mod.StartsWith("zlib") || mod.StartsWith("libzstd") || mod.StartsWith("oodle")) return "unpacking game files";
        return Path.GetFileNameWithoutExtension(loc.Split('!', '+')[0]);
    }
}
