using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using GlidepathManager.Models;

namespace GlidepathManager.Services;

public static class LogParserService
{
    private static readonly Regex RxStats = new(
        @"^STATS 30 s:\s*(\d+) frames,\s*avg ([0-9.]+) ms,\s*worst ([0-9.]+) ms,\s*hitches (\d+)\s*\|\s*creates (\d+).*?thread-ms in creates ([0-9.]+) \(residency wait ([0-9.]+)\)\s*\|\s*pipelines (\d+).*?VRAM (\d+) of (\d+) MB",
        RegexOptions.Compiled);

    private static readonly Regex RxHitch = new(
        @"^HITCH ([0-9.]+) ms \| creates (\d+) \(committed (\d+), sub (\d+).*?thread-ms in creates ([0-9.]+) \(residency wait ([0-9.]+)\).*?pipelines (\d+) ([0-9.]+) ms.*?top:\s*(.+?)\s*\|\s*ends at ([0-9.]+) ms",
        RegexOptions.Compiled);

    private static readonly Regex RxShaders = new(
        @"^SHADERS:\s*game asked (\d+)\s*\|\s*served at once (\d+)\s*\|\s*compiled by the driver (\d+)",
        RegexOptions.Compiled);

    public static LogSummary Parse(string binDir)
    {
        var sum = new LogSummary();
        string logPath = Path.Combine(binDir, "glidepath.log");
        sum.LogPath = logPath;

        if (Directory.Exists(binDir))
        {
            sum.CrashFiles = Directory.GetFiles(binDir, "glidepath_crash_*.log")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .ToList();
            sum.CrashCount = sum.CrashFiles.Count;
        }

        if (!File.Exists(logPath)) return sum;
        sum.HasLog = true;
        sum.LogTime = File.GetLastWriteTime(logPath);

        var hitches = new List<HitchEvent>();
        int winIdx = 0;

        using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var sr = new StreamReader(fs);
        string? line;
        while ((line = sr.ReadLine()) != null)
        {
            if (string.IsNullOrEmpty(sum.VersionLine) && line.StartsWith("--- Glidepath v"))
            {
                sum.VersionLine = line.Trim();
                var mv = Regex.Match(line, @"Glidepath v([0-9.]+)");
                if (mv.Success) sum.ParsedVersion = mv.Groups[1].Value;
            }
            else if (line.StartsWith("graphics memory:")) sum.GpuLine = line.Trim();
            else if (line.StartsWith("CPU:")) sum.CacheCoresLine = line.Trim();
            else if (line.StartsWith("SHADERS: game asked"))
            {
                sum.ShadersLine = line.Trim();
                var ms = RxShaders.Match(line);
                if (ms.Success)
                {
                    sum.ShadersAsked = int.Parse(ms.Groups[1].Value, CultureInfo.InvariantCulture);
                    sum.ShadersServed = int.Parse(ms.Groups[2].Value, CultureInfo.InvariantCulture);
                    sum.ShadersCompiled = int.Parse(ms.Groups[3].Value, CultureInfo.InvariantCulture);
                }
            }
            else if (line.StartsWith("AHEAD:")) sum.AheadLine = line.Trim();
            else if (line.StartsWith("MARK ") && line.Contains("by the player")) sum.Marks++;
            else if (line.StartsWith("SUB fix ")) sum.SubSummaryLine = line.Trim();
            else if (line.StartsWith("STATS 30 s:"))
            {
                var m = RxStats.Match(line);
                if (m.Success)
                {
                    winIdx++;
                    var w = new StatsWindow
                    {
                        WindowIndex = winIdx,
                        Frames = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture),
                        AvgMs = double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture),
                        WorstMs = double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture),
                        Hitches = int.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture),
                        Creates = int.Parse(m.Groups[5].Value, CultureInfo.InvariantCulture),
                        CreateMs = double.Parse(m.Groups[6].Value, CultureInfo.InvariantCulture),
                        ResidencyWaitMs = double.Parse(m.Groups[7].Value, CultureInfo.InvariantCulture),
                        Pipelines = int.Parse(m.Groups[8].Value, CultureInfo.InvariantCulture),
                        VramMB = int.Parse(m.Groups[9].Value, CultureInfo.InvariantCulture),
                        VramBudgetMB = int.Parse(m.Groups[10].Value, CultureInfo.InvariantCulture)
                    };
                    sum.StatsWindows.Add(w);
                    sum.TotalFrames += w.Frames;
                    sum.TotalHitches += w.Hitches;
                    if (w.WorstMs > sum.OverallWorstMs) sum.OverallWorstMs = w.WorstMs;
                }
            }
            else if (line.StartsWith("HITCH "))
            {
                var m = RxHitch.Match(line);
                if (m.Success)
                {
                    hitches.Add(new HitchEvent
                    {
                        FrameMs = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture),
                        Creates = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture),
                        Committed = int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture),
                        Suballocated = int.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture),
                        CreateMs = double.Parse(m.Groups[5].Value, CultureInfo.InvariantCulture),
                        ResidencyWaitMs = double.Parse(m.Groups[6].Value, CultureInfo.InvariantCulture),
                        Pipelines = int.Parse(m.Groups[7].Value, CultureInfo.InvariantCulture),
                        PipelinesMs = double.Parse(m.Groups[8].Value, CultureInfo.InvariantCulture),
                        TopThreads = m.Groups[9].Value.Trim(),
                        EndTimeSec = double.Parse(m.Groups[10].Value, CultureInfo.InvariantCulture) / 1000.0
                    });
                }
            }
        }

        if (sum.StatsWindows.Count > 0 && sum.TotalFrames > 0)
        {
            double weightedSum = sum.StatsWindows.Sum(w => w.AvgMs * w.Frames);
            sum.OverallAvgMs = weightedSum / sum.TotalFrames;
        }

        sum.TopHitches = hitches.OrderByDescending(h => h.FrameMs).Take(40).ToList();
        return sum;
    }
}
