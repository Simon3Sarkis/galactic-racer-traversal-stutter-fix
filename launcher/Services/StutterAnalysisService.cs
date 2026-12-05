using GlidepathManager.Models;

namespace GlidepathManager.Services;

public enum FixVerdict { CanFix, MayHelp, CannotFix, Normal, Info }

/// <summary>One setting the analysis or the optimizer wants changed, and why.</summary>
public record SettingChange(string Section, string Key, string Value, string Reason)
{
    public string Label => SettingCatalog.Find(Section, Key)?.Label ?? $"{Section} › {Key}";
    public string ValueText
    {
        get
        {
            var def = SettingCatalog.Find(Section, Key);
            if (def?.Kind == SettingKind.Toggle) return Value == "0" ? "off" : "on";
            var opt = def?.Options?.FirstOrDefault(o => o.Value.Equals(Value, StringComparison.OrdinalIgnoreCase))?.Label;
            return opt ?? (def?.Unit is { Length: > 0 } u ? $"{Value} {u}" : Value);
        }
    }
    public string Line => $"• {Label}: {ValueText} ({Reason})";
}

/// <summary>Hitches that share a cause.</summary>
public class StutterGroup
{
    public string Title { get; init; } = "";
    public string Glyph { get; init; } = "";
    public int Count { get; set; }
    public double WorstMs { get; set; }
    public double TotalMs { get; set; }
    public List<double> Times { get; } = new();
    public string Explanation { get; set; } = "";
    public FixVerdict Verdict { get; set; }
    public string VerdictText { get; set; } = "";
    public List<SettingChange> Changes { get; set; } = new();

    public string CountText => $"{Count} {(Count == 1 ? "hitch" : "hitches")} · worst {WorstMs:F0} ms";
    public string WhenText
    {
        get
        {
            if (Times.Count == 0) return "";
            static string T(double s) => $"{(int)s / 60}:{(int)s % 60:00}";
            double a = Times.Min(), b = Times.Max();
            return a == b ? $"at {T(a)}" : $"between {T(a)} and {T(b)}";
        }
    }
    public string VerdictLabel => Verdict switch
    {
        FixVerdict.CanFix => "Glidepath can fix this",
        FixVerdict.MayHelp => "Glidepath may help",
        FixVerdict.CannotFix => "Inside the game",
        FixVerdict.Normal => "Normal",
        _ => "Good to know",
    };
    public bool HasChanges => Changes.Count > 0;
    public string ApplyText => Changes.Count == 0 ? "" : Changes.Count > 1 ? $"Apply {Changes.Count} changes"
        : Changes[0].ValueText == "on" ? $"Turn on “{Changes[0].Label}”" : $"Set “{Changes[0].Label}”";
    public string ChangesText => string.Join(Environment.NewLine, Changes.Select(c => c.Line));
}

public class StutterReport
{
    public bool HasData { get; set; }
    public string Headline { get; set; } = "";
    public string Summary { get; set; } = "";
    public List<StutterGroup> Groups { get; } = new();
    /// <summary>Everything any group suggests, without duplicates (used by the optimizer).</summary>
    public List<SettingChange> AllChanges =>
        Groups.SelectMany(g => g.Changes).GroupBy(c => (c.Section.ToLowerInvariant(), c.Key.ToLowerInvariant())).Select(x => x.First()).ToList();
}

/// <summary>
/// Reads the last session's log and sorts every stutter by its cause: loading, shaders, graphics
/// memory requests, waits on the driver or Windows, video memory running out, or the game's own
/// work. Each cause says whether Glidepath can do something about it, and which setting would.
/// </summary>
public static class StutterAnalysisService
{
    const double LoadingMs = 250;        // a pause this long is a loading screen or similar
    const double AfterLoadingSec = 8;    // the game finishes setting up an area for a few seconds after

    static string Get(Dictionary<string, string> ini, string section, string key)
    {
        if (ini.TryGetValue($"{section}:{key}", out var v) && v.Length > 0) return v;
        return SettingCatalog.Find(section, key)?.Default ?? "";
    }
    static bool On(Dictionary<string, string> ini, string section, string key) => Get(ini, section, key) is not ("0" or "");

    public static StutterReport Analyze(GameEntry g, LogSummary log, Dictionary<string, string> ini, HardwareInfo hw)
    {
        var r = new StutterReport();
        if (!log.HasLog || log.StatsWindows.Count == 0) return r;
        r.HasData = true;
        bool isUe = g.Engine.StartsWith("UE") || log.SawUeThreads || EngineTweaksService.FindUeRootAndProject(g.BinDir) != null;

        var loading = new StutterGroup { Title = "Loading pauses", Glyph = "" };
        var afterLoad = new StutterGroup { Title = "Right after loading", Glyph = "" };
        var shaders = new StutterGroup { Title = "Shaders being built", Glyph = "" };
        var memory = new StutterGroup { Title = "Graphics memory requests", Glyph = "" };
        var vram = new StutterGroup { Title = "Video memory running out", Glyph = "" };
        var driver = new StutterGroup { Title = "Waiting on the graphics driver or Windows", Glyph = "" };
        var game = new StutterGroup { Title = "The game's own work", Glyph = "" };

        bool vramTight = log.VramBudgetMB > 0 && log.MaxVramMB >= log.VramBudgetMB * 0.9;
        var loadEnds = log.AllHitches.Where(h => h.FrameMs >= LoadingMs).Select(h => h.EndTimeSec).ToList();
        int fixOff = 0, ueStreamingSpikes = 0;

        foreach (var h in log.AllHitches)
        {
            StutterGroup grp;
            double frame = h.FrameMs;
            bool uePlacedBurst = isUe && h.Committed <= 2 && h.Placed >= 50 && h.ResidencyWaitMs < 3;
            if (h.PipelinesMs >= Math.Max(5, frame * 0.3)) grp = shaders;
            else if (frame >= LoadingMs) grp = loading;
            else if (!uePlacedBurst && (h.CreateMs >= Math.Max(5, frame * 0.25) || (h.Creates >= 50 && h.CreateMs >= 3)))
                grp = vramTight && h.ResidencyWaitMs >= h.CreateMs * 0.5 ? vram : memory;
            else if (h.KmtWaitMs >= Math.Max(5, frame * 0.3)) grp = driver;
            else if (loadEnds.Any(t => h.EndTimeSec > t && h.EndTimeSec - t <= AfterLoadingSec)) grp = afterLoad;
            else grp = game;
            if (grp == memory && !h.FixOn) fixOff++;
            if (grp == game && isUe && (uePlacedBurst || frame >= 50)) ueStreamingSpikes++;
            grp.Count++;
            grp.TotalMs += frame;
            grp.WorstMs = Math.Max(grp.WorstMs, frame);
            grp.Times.Add(h.EndTimeSec);
        }

        // ---- what each cause means, and what can be done
        loading.Verdict = FixVerdict.Normal;
        loading.Explanation = "Long pauses of a quarter second or more, almost always a loading screen, a save being loaded or the game starting up. Every game does this.";

        afterLoad.Verdict = FixVerdict.Normal;
        afterLoad.Explanation = "Short hitches in the seconds after a loading pause, while the game finishes setting up the new area. They usually stop once you start playing.";
        if (isUe)
        {
            afterLoad.Verdict = FixVerdict.MayHelp;
            afterLoad.Explanation += " In Unreal Engine games the Streaming and memory clean-up settings can spread this work out.";
        }

        shaders.Explanation = "The game needed a shader (a small graphics program) that wasn't built yet, so the frame waited while the driver built it.";
        if (!On(ini, "Shaders", "Record") || !On(ini, "Shaders", "Preload") || !On(ini, "Shaders", "Hold"))
        {
            shaders.Verdict = FixVerdict.CanFix;
            shaders.VerdictText = "Remembering and preparing shaders is switched off.";
            foreach (var k in new[] { "Record", "Preload", "Hold" })
                if (!On(ini, "Shaders", k)) shaders.Changes.Add(new("Shaders", k, "1", "builds the shaders from earlier sessions before you need them"));
        }
        else if (log.ShadersNewToFile > 0)
        {
            shaders.Verdict = FixVerdict.CanFix;
            shaders.VerdictText = $"{log.ShadersNewToFile} shaders were new this session. Glidepath has remembered them, so these hitches won't come back in the same places next time.";
        }
        else
        {
            shaders.Verdict = FixVerdict.MayHelp;
            shaders.VerdictText = "These shaders were already remembered but weren't ready in time (often because the game asked for them while the preparing at startup was still running).";
        }
        if (g.HasRecipesInstalled && !On(ini, "Shaders", "Ahead"))
            shaders.Changes.Add(new("Shaders", "Ahead", "1", "builds the game's known shaders while a level loads"));
        if (On(ini, "Shaders", "Async") && (log.StandInsAvgMs >= 200 || log.StandInsDrawsSkipped >= 100) &&
            int.TryParse(Get(ini, "Shaders", "AsyncMaxQueue"), out int aq) && aq > 256)
        {
            shaders.Changes.Add(new("Shaders", "AsyncMaxQueue", "256", "keeps loading bursts compiling normally instead of building a multi-second stand-in backlog"));
        }

        memory.Explanation = "The game asked Windows and the driver for a lot of new graphics memory in one frame (new textures, buffers or screen buffers), and waited for it. This is traversal stutter.";
        int rtLeft = log.LeftWithGame.Where(kv => kv.Key.StartsWith("render target", StringComparison.OrdinalIgnoreCase)).Sum(kv => kv.Value);
        int tooLarge = log.LeftWithGame.TryGetValue("too large", out var tl) ? tl : 0;
        if (!On(ini, "Fix", "Suballocate") || fixOff > 0)
        {
            memory.Verdict = FixVerdict.CanFix;
            memory.VerdictText = fixOff > 0 ? $"The traversal fix was off for {fixOff} of these (switched with the in-game key or in settings)." : "The traversal fix is switched off.";
            if (!On(ini, "Fix", "Suballocate")) memory.Changes.Add(new("Fix", "Suballocate", "1", "hands out graphics memory from ready-made blocks"));
        }
        else
        {
            memory.Verdict = FixVerdict.MayHelp;
            var why = new List<string>();
            if (rtLeft >= 20 && !On(ini, "Fix", "SuballocateRenderTargets"))
            {
                why.Add($"{rtLeft} screen buffers were left to the game");
                memory.Changes.Add(new("Fix", "SuballocateRenderTargets", "1", "screen buffers come from the pool too (turn it off again if you see flicker)"));
                if (hw.VramMB >= 11500 && int.TryParse(Get(ini, "Fix", "BlockMB"), out int bmb) && bmb < 256)
                    memory.Changes.Add(new("Fix", "BlockMB", "256", "bigger blocks fit screen-sized buffers"));
                if (hw.VramMB >= 11500 && int.TryParse(Get(ini, "Fix", "MaxResourceKB"), out int mk) && mk < 131072)
                    memory.Changes.Add(new("Fix", "MaxResourceKB", "131072", "lets 4K / HDR screen buffers fit in the pool"));
            }
            int wantMaxKb = On(ini, "Fix", "SuballocateRenderTargets") && hw.VramMB >= 11500 ? 131072 : 65536;
            if (tooLarge >= 10 && int.TryParse(Get(ini, "Fix", "MaxResourceKB"), out int maxKb) && maxKb < wantMaxKb)
            {
                why.Add($"{tooLarge} requests were too large for the pool");
                memory.Changes.Add(new("Fix", "MaxResourceKB", wantMaxKb.ToString(), "lets larger requests and screen buffers be pooled"));
            }
            int zeroedLeft = log.LeftWithGame.Where(kv => kv.Key.StartsWith("heap flags", StringComparison.OrdinalIgnoreCase)).Sum(kv => kv.Value);
            if (zeroedLeft >= 50 && !On(ini, "Fix", "SuballocateZeroed"))
            {
                why.Add($"{zeroedLeft} requests for cleared memory were left to the game");
                memory.Changes.Add(new("Fix", "SuballocateZeroed", "1", "pools memory the game wants cleared, too"));
            }
            if (log.HasNotResidentFlags && zeroedLeft + rtLeft >= 50 && !On(ini, "Fix", "SuballocateNotResident"))
            {
                why.Add($"{zeroedLeft + rtLeft} requests used the not-resident flag (0x800) and stayed with the game");
                memory.Changes.Add(new("Fix", "SuballocateNotResident", "1", "pools not-resident memory requests inside Glidepath's resident blocks"));
            }
            if (log.FellBackAtCap > 0 && hw.RamMB >= 24000 && int.TryParse(Get(ini, "Fix", "MaxHostPoolMB"), out int hostCap) && hostCap < 2048)
            {
                why.Add($"{log.FellBackAtCap} requests hit a pool size cap");
                if (int.TryParse(Get(ini, "Fix", "HostBlockMB"), out int hb) && hb < 64)
                    memory.Changes.Add(new("Fix", "HostBlockMB", "64", "uses bigger upload blocks so fewer heaps are created during streaming bursts"));
                memory.Changes.Add(new("Fix", "MaxHostPoolMB", "2048", "raises the upload pool limit so streaming bursts don't fall back to Windows"));
            }
            memory.VerdictText = why.Count > 0
                ? "The fix was on, but part of these requests are kinds it leaves to the game: " + string.Join("; ", why) + "."
                : "The fix was on and already takes what it safely can. The rest are kinds of memory that have to come from the driver, so part of this stays.";
            if (memory.Changes.Count == 0) memory.Verdict = FixVerdict.CannotFix;
        }

        vram.Verdict = FixVerdict.CannotFix;
        vram.Explanation = $"The game used up to {log.MaxVramMB / 1024.0:F1} GB of the {log.VramBudgetMB / 1024.0:F1} GB of video memory it may use, so Windows had to move data in and out of the card.";
        vram.VerdictText = "Lower the game's texture quality or resolution a step. Glidepath can't make the card's memory bigger.";
        if (int.TryParse(Get(ini, "Fix", "MaxPoolMB"), out int pool) && (pool == 0 || pool > 2048))
        {
            vram.Verdict = FixVerdict.MayHelp;
            vram.Changes.Add(new("Fix", "MaxPoolMB", "2048", "keeps Glidepath's spare memory small, leaving more for the game"));
        }

        driver.Verdict = FixVerdict.CannotFix;
        driver.Explanation = "The frame spent its time waiting on the graphics driver or Windows itself (not on memory requests or shaders).";
        driver.VerdictText = "Usually background work: another program using the graphics card, an overlay or recording, or the driver. Check the PC check page, close overlays and recorders, and keep the graphics driver up to date.";

        game.Verdict = FixVerdict.CannotFix;
        game.Explanation = "The frame spent no notable time on graphics memory, shaders or driver waits. The time went into the game's own code: loading and starting things in the area, physics, scripts or audio.";
        game.VerdictText = "This is in the game's own code, so settings from outside can't remove it. A faster CPU or the game's own updates are what help.";
        if (isUe)
        {
            bool ueEnabled = !ini.TryGetValue("UE:Enabled", out var ueEn) || ueEn.Trim() != "0";
            var ueLines = EngineTweaksService.ReadSection(IniService.IniPath(g), EngineTweaksService.Section);
            if ((!ueEnabled || ueLines.Count == 0) && ueStreamingSpikes > 0)
            {
                game.Verdict = FixVerdict.CanFix;
                game.VerdictText = $"{ueStreamingSpikes} of these look like Unreal Engine level streaming or forced garbage collection stalls on the game thread, and Glidepath's UE streaming tweaks are currently off. Click Optimize to turn them on.";
            }
            else
            {
                game.Verdict = FixVerdict.MayHelp;
                game.VerdictText = "Mostly in the game's own code. In Unreal Engine games part of it is level streaming and memory clean-up, which the Streaming and memory clean-up settings can spread over more frames.";
            }
        }
        if (hw.IsDualCcdX3D && Get(ini, "Advanced", "CacheCores") == "0")
        {
            game.Changes.Add(new("Advanced", "CacheCores", "auto", "runs the game on the die with the extra cache, where game code runs fastest"));
            if (game.Verdict == FixVerdict.CannotFix)
            {
                game.Verdict = FixVerdict.MayHelp;
                game.VerdictText = "This is in the game's own code, so it can't be removed from outside. One thing can make that code run faster on this PC: keeping the game on the processor die with the extra cache.";
            }
        }

        foreach (var grp in new[] { memory, vram, shaders, driver, game, afterLoad, loading })
            if (grp.Count > 0) r.Groups.Add(grp);

        // ---- headline
        int gameplay = r.Groups.Where(x => x != loading && x != afterLoad).Sum(x => x.Count);
        double minutes = log.StatsWindows.Count * 0.5;
        var top = r.Groups.Where(x => x != loading && x != afterLoad).OrderByDescending(x => x.TotalMs).FirstOrDefault();
        if (gameplay == 0)
            r.Headline = loading.Count + afterLoad.Count > 0 ? "Smooth while playing: the only hitches were around loading." : "No stutters in the last session.";
        else
        {
            r.Headline = top == null ? "" : $"Mostly: {top.Title.ToLowerInvariant()}.";
            r.Summary = $"{gameplay} hitch{(gameplay == 1 ? "" : "es")} while playing" + (minutes >= 1 ? $" in about {minutes:F0} min" : "") +
                        (loading.Count + afterLoad.Count > 0 ? $", plus {loading.Count + afterLoad.Count} around loading." : ".");
        }
        // a quiet second half means the trouble was early
        int half = log.StatsWindows.Count / 2;
        if (log.StatsWindows.Count >= 4)
        {
            int early = log.StatsWindows.Take(half).Sum(w => w.Hitches), late = log.StatsWindows.Skip(half).Sum(w => w.Hitches);
            if (early >= 10 && late <= early / 5)
                r.Summary += $" Most came early ({early} in the first half, {late} in the second), so it settled down as you played.";
        }
        return r;
    }
}
