using GlidepathManager.Models;

namespace GlidepathManager.Services;

public class OptimizePlan
{
    public List<SettingChange> Changes { get; } = new();
    /// <summary>Unreal Engine games: engine settings to use (null = leave the card as it is).</summary>
    public EnginePreset? EnginePreset { get; set; }
    public string EngineReason { get; set; } = "";
    /// <summary>Things the player can do in the game or Windows (not settings Glidepath can change).</summary>
    public List<string> Tips { get; } = new();
    public bool UsedSession { get; set; }
    public int Count => Changes.Count + (EnginePreset != null ? 1 : 0);
}

/// <summary>
/// One-click settings for a game, worked out from three things: this PC (video memory, memory,
/// processor), the kind of game (Unreal Engine or not, recipe file) and how the last session went
/// (the stutter analysis of its log). Only settings that differ from the current ones are listed,
/// each with the reason, so the player sees what changes and can undo it.
/// </summary>
public static class OptimizerService
{
    static string Get(Dictionary<string, string> ini, string section, string key)
    {
        if (ini.TryGetValue($"{section}:{key}", out var v) && v.Length > 0) return v;
        return SettingCatalog.Find(section, key)?.Default ?? "";
    }

    public static OptimizePlan Plan(GameEntry g, HardwareInfo hw, Dictionary<string, string> ini, StutterReport? report, LogSummary? log)
    {
        var plan = new OptimizePlan();
        void Want(string section, string key, string value, string reason)
        {
            if (string.Equals(Get(ini, section, key), value, StringComparison.OrdinalIgnoreCase)) return;
            if (plan.Changes.Any(c => c.Section.Equals(section, StringComparison.OrdinalIgnoreCase) && c.Key.Equals(key, StringComparison.OrdinalIgnoreCase))) return;
            plan.Changes.Add(new(section, key, value, reason));
        }

        // ---- the base every game gets
        Want("Fix", "Suballocate", "1", "the traversal stutter fix itself");
        Want("Fix", "RaiseCopyQueue", "1", "textures reach the graphics card sooner");
        Want("Shaders", "Record", "1", "remembers every shader the game builds");
        Want("Shaders", "Preload", "1", "builds remembered shaders at startup");
        Want("Shaders", "Hold", "1", "keeps them ready, so the game gets them at once");
        Want("FrameRate", "TimerResolution", "1", "steadier frame pacing");
        Want("Advanced", "FrameTimes", "1", "needed for the graph and for optimizing again later");
        if (int.TryParse(Get(ini, "Advanced", "Logging"), out int logging) && logging < 2)
            Want("Advanced", "Logging", "2", "lists each stutter and its cause, so the next optimize can use it");
        if (g.HasRecipesInstalled) Want("Shaders", "Ahead", "1", "this game has a recipe file: its shaders are built while levels load");

        // ---- this PC
        bool smallVram = hw.VramMB > 0 && hw.VramMB < 7800;
        bool smallRam = hw.RamMB > 0 && hw.RamMB < 15000;
        if (smallVram)
        {
            Want("Fix", "PrewarmBlocks", "2", $"{hw.VramMB / 1024.0:F0} GB of video memory: fewer blocks made ahead of time");
            Want("Fix", "MaxPoolMB", "1536", "keeps Glidepath's spare video memory small on this card");
        }
        if (smallRam) Want("Fix", "MaxHostPoolMB", "256", $"{hw.RamMB / 1024.0:F0} GB of memory: a smaller upload pool");
        if (hw.IsDualCcdX3D && Get(ini, "Advanced", "CacheCores") == "0")
            Want("Advanced", "CacheCores", "auto", $"{hw.CpuName.Replace(" Processor", "")} has two dies: games run fastest on the one with the extra cache");
        if (Get(ini, "Shaders", "Async") == "1" && int.TryParse(Get(ini, "Shaders", "AsyncMaxQueue"), out int aq) && aq > 256)
            Want("Shaders", "AsyncMaxQueue", "256", "keeps loading bursts compiling normally instead of building a multi-second stand-in backlog");

        // ---- how the last session went
        if (report is { HasData: true })
        {
            plan.UsedSession = true;
            // a game with a tested setup keeps its memory-pool settings: those changes stay suggestions
            var held = new List<SettingChange>();
            foreach (var c in report.AllChanges)
            {
                if (g.HasProfile && c.Section.Equals("Fix", StringComparison.OrdinalIgnoreCase) && !c.Key.Equals("Suballocate", StringComparison.OrdinalIgnoreCase))
                    held.Add(c);
                else Want(c.Section, c.Key, c.Value, c.Reason);
            }
            if (held.Count > 0)
                plan.Tips.Add($"This game has a tested setup, so these were left for you to try (and compare with the A/B test): {string.Join(", ", held.Select(c => $"{c.Label} {c.ValueText}"))}. They're under Last session › Why it stuttered.");
            if (log != null && log.VramBudgetMB > 0 && log.MaxVramMB >= log.VramBudgetMB * 0.9)
                plan.Tips.Add($"The game used {log.MaxVramMB / 1024.0:F1} of {log.VramBudgetMB / 1024.0:F1} GB of video memory. Lower texture quality one step in the game's settings.");
            if (log != null && log.MaxSystemRamSpillMB >= 1024 && log.VramBudgetMB > 0 && log.MaxVramMB >= log.VramBudgetMB * 0.8)
                plan.Tips.Add($"Up to {log.MaxSystemRamSpillMB / 1024.0:F1} GB of graphics data had to sit in system memory. Lower texture or shadow quality in the game.");
            if (report.Groups.Any(x => x.Title.StartsWith("Waiting on") && x.Count >= 5))
                plan.Tips.Add("Several hitches were waits on the driver or Windows: close overlays and recording apps while playing, and look at the PC check page.");
        }

        // ---- Unreal Engine: streaming and memory clean-up (also catches non-standard layouts like platform\steam\*.exe)
        bool isUe = g.Engine.StartsWith("UE") || (log?.SawUeThreads ?? false) || EngineTweaksService.FindUeRootAndProject(g.BinDir) != null;
        if (isUe)
        {
            var (folder, _, found) = EngineTweaksService.FindConfigFolder(g);
            if (found && string.IsNullOrWhiteSpace(Get(ini, "UE", "ConfigFolder")))
                Want("UE", "ConfigFolder", folder, $"found this game's Unreal Engine config folder ({folder})");
            bool enabled = !ini.TryGetValue("UE:Enabled", out var en) || en.Trim() != "0";
            var current = EngineTweaksService.ReadSection(IniService.IniPath(g), EngineTweaksService.Section);
            var want = EngineTweaksService.RecommendedFor(hw);
            if (!enabled || current.Count == 0)
            {
                plan.EnginePreset = want;
                plan.EngineReason = EngineTweaksService.IsHighEndPc(hw)
                    ? $"{hw.VramMB / 1024.0:F0} GB of video memory and {hw.RamMB / 1024.0:F0} GB of memory: the High-end set with bigger memory pools"
                    : "the Any PC set: smoother streaming without using extra memory";
            }
            else if (!EngineTweaksService.SameSettings(current, EngineTweaksService.AnyPc.Lines) &&
                     !EngineTweaksService.SameSettings(current, EngineTweaksService.HighEnd.Lines))
            {
                plan.Tips.Add("This game already has its own engine settings (from its setup or edited by you), so the optimizer leaves them alone.");
            }
            else if (EngineTweaksService.SameSettings(current, EngineTweaksService.HighEnd.Lines) && !EngineTweaksService.IsHighEndPc(hw))
            {
                plan.EnginePreset = EngineTweaksService.AnyPc;
                plan.EngineReason = "the High-end set needs 12 GB of video memory and 32 GB of memory; Any PC suits this PC";
            }
        }

        if (!plan.UsedSession)
            plan.Tips.Add("Play the game for 10 minutes or so with Glidepath, then optimize again: the next time it also uses what happened in that session.");
        return plan;
    }
}
