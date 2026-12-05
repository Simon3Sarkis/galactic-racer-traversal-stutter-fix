using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using GlidepathManager.Models;

namespace GlidepathManager.Services;

/// <summary>
/// Safe mode (0.6.2, safemode.cpp): after two crashed launches in a row the DLL starts the game with the
/// optional and experimental parts off (level 1); two more and it stays out of the game (level 2). The state is
/// glidepath_safemode.txt next to glidepath.ini, one section per game exe. Safe mode ends when glidepath.ini
/// changes or Level is set back to 0.
/// </summary>
public static class SafeModeService
{
    public record State(string Exe, int Level, string Reason, string Since);

    /// <summary>What level 1 turns off - the same list as safemode.cpp's OVERRIDES.</summary>
    public static readonly (string Section, string Key, string Value)[] Overrides =
    {
        ("Shaders", "Async", "0"), ("Shaders", "AsyncCompute", "0"), ("Shaders", "Ahead", "0"),
        ("Shaders", "AheadCompute", "0"), ("Shaders", "Scout", "0"),
        ("Fix", "SuballocateRenderTargets", "0"), ("Fix", "SuballocateNotResident", "0"),
        ("Fix", "ZeroedGpuWrittenTextures", "0"), ("Fix", "RenderTargetsNotZeroed", "0"), ("Fix", "SuballocateZeroed", "0"),
        ("Advanced", "SuballocateGpuWrittenTextures", "0"), ("Advanced", "RaiseDirectQueue", "0"),
        ("Advanced", "CacheCores", "0"), ("Advanced", "LoadD3D12Early", "0"),
        ("Advanced", "DebugLayer", "0"), ("Advanced", "FakeVramMB", "0"),
        ("FrameRate", "LowLatency", "0"),
        ("Overlay", "Overlay", "0"), ("Prefetch", "Prefetch", "0"), ("Input", "Mode", "off"),
        ("Diagnostics", "HitchRecorder", "0"),
        ("UE", "Enabled", "0"), ("UE", "RemoveBlock", "1"),
    };

    public static string StatePath(GameEntry g) =>
        Path.Combine(Path.GetDirectoryName(IniService.IniPath(g)) ?? g.BinDir, "glidepath_safemode.txt");

    /// <summary>The game's safe mode, if any exe of it is in safe mode now; null when all is normal.</summary>
    public static State? Get(GameEntry g)
    {
        string path = StatePath(g);
        if (!File.Exists(path)) return null;
        State? worst = null;
        string? sec = null;
        int level = 0; string reason = "", since = "";
        void Flush()
        {
            if (sec != null && level > 0 && (worst == null || level > worst.Level)) worst = new State(sec, level, reason, since);
            level = 0; reason = ""; since = "";
        }
        try
        {
            foreach (var raw in File.ReadAllLines(path))
            {
                string line = raw.Trim();
                if (line.StartsWith('[') && line.EndsWith(']')) { Flush(); sec = line[1..^1]; continue; }
                int eq = line.IndexOf('=');
                if (eq <= 0 || sec == null) continue;
                string k = line[..eq].Trim(), v = line[(eq + 1)..].Trim();
                if (k.Equals("Level", StringComparison.OrdinalIgnoreCase)) int.TryParse(v, out level);
                else if (k.Equals("Reason", StringComparison.OrdinalIgnoreCase)) reason = v;
                else if (k.Equals("Since", StringComparison.OrdinalIgnoreCase)) since = v;
            }
            Flush();
        }
        catch { return null; }
        // the DLL ends safe mode at the next launch when glidepath.ini changed; say so already
        return worst;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool WritePrivateProfileString(string section, string? key, string? value, string file);

    /// <summary>Back to normal at the next launch.</summary>
    public static void TryNormal(GameEntry g, string exe)
    {
        string path = StatePath(g);
        WritePrivateProfileString(exe, "Level", "0", path);
        WritePrivateProfileString(exe, "Crashes", "0", path);
        WritePrivateProfileString(exe, "Reason", null, path);
        WritePrivateProfileString(exe, "Since", null, path);
        WritePrivateProfileString(exe, "IniStamp", null, path);
    }
}
