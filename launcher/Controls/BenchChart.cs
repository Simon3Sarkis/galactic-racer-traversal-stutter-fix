using System.Globalization;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using GlidepathManager.Services;

namespace GlidepathManager.Controls;

public record BenchChartRun(string Title, string Sub, FrameStats Stats);

/// <summary>
/// Benchmark runs side by side: one group per run (up to 3), each with three horizontal bars:
/// average frame rate, 1% low and 0.1% low, on one frame-rate scale from 0. Every bar carries its
/// value, and runs 2 and 3 the change against run 1. Hover a bar for its frame time.
/// Colours: the first three categorical slots (blue, orange, aqua), stepped for light or dark.
/// </summary>
public class BenchChart : FrameworkElement
{
    List<BenchChartRun> _runs = new();
    Point? _hover;

    const double LegendH = 30, BarH = 14, BarGap = 2, GroupGap = 22, AxisH = 22, LabelW = 168, RightPad = 120;
    static readonly string[] Metric = { "Average", "1% low", "0.1% low" };
    static readonly Color[] Light = { C("#257de0"), C("#f47230"), C("#00b894") };
    static readonly Color[] Dark = { C("#338ced"), C("#e76624"), C("#00a888") };
    static Color C(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    public void SetRuns(IEnumerable<BenchChartRun> runs)
    {
        _runs = runs.Take(3).ToList();
        InvalidateMeasure();
        InvalidateVisual();
    }

    double GroupH => 3 * BarH + 2 * BarGap;

    protected override Size MeasureOverride(Size available) =>
        new(double.IsInfinity(available.Width) ? 600 : available.Width,
            LegendH + Math.Max(1, _runs.Count) * (GroupH + GroupGap) - GroupGap + AxisH + 8);

    protected override void OnMouseMove(MouseEventArgs e) { _hover = e.GetPosition(this); InvalidateVisual(); }
    protected override void OnMouseLeave(MouseEventArgs e) { _hover = null; InvalidateVisual(); }

    Brush Res(string key, Color fallback) => TryFindResource(key) as Brush ?? new SolidColorBrush(fallback);

    static double Value(FrameStats s, int m) => m == 0 ? s.AvgFps : m == 1 ? s.Low1Fps : s.Low01Fps;
    // the same tolerances as the session compare: small differences are run-to-run noise
    static double Tolerance(int m) => m == 0 ? 0.02 : m == 1 ? 0.03 : 0.05;

    bool IsDark()
    {
        var bg = TryFindResource("SolidBackgroundFillColorBaseBrush") as SolidColorBrush;
        if (bg == null) return true;
        var c = bg.Color;
        return (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0 < 0.5;
    }

    static Geometry Bar(double x, double y, double w, double h)
    {
        // square at the baseline, 4 px rounded at the value end
        double r = Math.Min(4, Math.Min(w, h / 2));
        var g = new StreamGeometry();
        using (var c = g.Open())
        {
            c.BeginFigure(new Point(x, y), true, true);
            c.LineTo(new Point(x + w - r, y), false, false);
            c.ArcTo(new Point(x + w, y + r), new Size(r, r), 0, false, SweepDirection.Clockwise, false, false);
            c.LineTo(new Point(x + w, y + h - r), false, false);
            c.ArcTo(new Point(x + w - r, y + h), new Size(r, r), 0, false, SweepDirection.Clockwise, false, false);
            c.LineTo(new Point(x, y + h), false, false);
        }
        g.Freeze();
        return g;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));   // hit-testable for hover
        if (_runs.Count == 0 || w < 300) return;

        var series = (IsDark() ? Dark : Light).Select(c => { var b = new SolidColorBrush(c); b.Freeze(); return (Brush)b; }).ToArray();
        var primary = Res("TextFillColorPrimaryBrush", Colors.White);
        var secondary = Res("TextFillColorSecondaryBrush", Colors.Gray);
        var good = Res("SystemFillColorSuccessBrush", Colors.SeaGreen);
        var bad = Res("SystemFillColorCriticalBrush", Colors.IndianRed);
        var gridPen = new Pen(Res("ControlStrokeColorDefaultBrush", Color.FromArgb(40, 128, 128, 128)), 1);
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var family = TextElement.GetFontFamily(this);
        var face = new Typeface(family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        var faceSemi = new Typeface(family, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        FormattedText Txt(string s, Brush b, double size = 12, bool semi = false) =>
            new(s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, semi ? faceSemi : face, size, b, dpi);

        // legend (always there: three series)
        double lx = 0;
        for (int m = 0; m < 3; m++)
        {
            dc.DrawRoundedRectangle(series[m], null, new Rect(lx, 7, 12, 12), 3, 3);
            var t = Txt(Metric[m], secondary);
            dc.DrawText(t, new Point(lx + 18, 13 - t.Height / 2));
            lx += 18 + t.Width + 22;
        }

        // one scale for all bars: 0 to a round number above the highest value
        double max = _runs.Max(r => Value(r.Stats, 0));
        double[] steps = { 10, 20, 25, 50, 100 };
        double step = steps.FirstOrDefault(s => max / s <= 6, 100);
        double top = Math.Max(step, Math.Ceiling(max * 1.02 / step) * step);
        double x0 = LabelW, pw = Math.Max(60, w - LabelW - RightPad);
        double X(double fps) => x0 + Math.Min(fps, top) / top * pw;
        double plotTop = LegendH, plotBottom = LegendH + _runs.Count * (GroupH + GroupGap) - GroupGap;

        for (double v = 0; v <= top + 1e-9; v += step)
        {
            double x = Math.Round(X(v)) + 0.5;
            dc.DrawLine(gridPen, new Point(x, plotTop - 4), new Point(x, plotBottom + 4));
            bool last = v + step > top + 1e-9;
            var t = Txt(v == 0 ? "0" : last ? $"{v:0} fps" : $"{v:0}", secondary, 11);
            // the number centred on its line; the last one's unit hangs to the right
            double nw = last ? Txt($"{v:0}", secondary, 11).Width : t.Width;
            dc.DrawText(t, new Point(Math.Min(x - nw / 2, w - t.Width), plotBottom + 6));
        }

        string? tip = null;
        var b0 = _runs[0].Stats;
        for (int r = 0; r < _runs.Count; r++)
        {
            var run = _runs[r];
            double gy = plotTop + r * (GroupH + GroupGap);
            var title = Txt(run.Title, primary, 13, semi: true);
            dc.DrawText(title, new Point(0, gy + GroupH / 2 - title.Height + 2));
            var sub = Txt(run.Sub, secondary, 11);
            if (sub.Width > LabelW - 12) sub.MaxTextWidth = LabelW - 12;
            sub.MaxLineCount = 1;
            sub.Trimming = TextTrimming.CharacterEllipsis;
            dc.DrawText(sub, new Point(0, gy + GroupH / 2 + 2));

            for (int m = 0; m < 3; m++)
            {
                double v = Value(run.Stats, m);
                double y = gy + m * (BarH + BarGap);
                double bw = Math.Max(2, X(v) - x0);
                dc.DrawGeometry(series[m], null, Bar(x0, y, bw, BarH));

                var val = Txt($"{v:F0} fps", primary, 12);
                double tx = x0 + bw + 6;
                dc.DrawText(val, new Point(tx, y + BarH / 2 - val.Height / 2));
                string delta = "";
                if (r > 0 && Value(b0, m) > 0)
                {
                    double base0 = Value(b0, m), pct = (v - base0) / base0;
                    delta = $"{pct * 100:+0;-0;0}%";
                    var brush = Math.Abs(pct) <= Tolerance(m) ? secondary : pct > 0 ? good : bad;
                    var dt = Txt(delta, brush, 11, semi: true);
                    dc.DrawText(dt, new Point(tx + val.Width + 6, y + BarH / 2 - dt.Height / 2));
                }

                // hover: the whole row band is the target, bigger than the bar
                if (_hover is Point p && p.Y >= y - BarGap / 2 && p.Y < y + BarH + BarGap / 2 && p.X >= x0 - 4 && p.X <= w)
                    tip = $"{run.Title} · {Metric[m]}: {v:F1} fps ({(v > 0 ? 1000 / v : 0):F1} ms per frame)" +
                          (delta.Length > 0 ? $" · {delta} against run 1" : r == 0 && _runs.Count > 1 ? " · the run the others are compared with" : "");
            }
        }

        if (tip != null && _hover is Point hp)
        {
            var ft = Txt(tip, primary, 12);
            double tx = Math.Max(0, Math.Min(hp.X + 12, w - ft.Width - 12));
            double ty = Math.Max(0, hp.Y - ft.Height - 14);
            var bg = TryFindResource("SolidBackgroundFillColorBaseBrush") as Brush ?? Brushes.Black;
            dc.DrawRoundedRectangle(bg, new Pen(Res("ControlStrokeColorDefaultBrush", Colors.Gray), 1), new Rect(tx - 6, ty - 3, ft.Width + 12, ft.Height + 6), 4, 4);
            dc.DrawText(ft, new Point(tx, ty));
        }
    }
}
