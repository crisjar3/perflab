using System.Globalization;
using System.Text;

namespace PerfLab.LoadTests;

public sealed record TestSetup(
    string EndpointTemplate,
    string Pagination,
    string Resources,
    string Database,
    string SweepMode,
    string SweepRange,
    int DiscoveryStepSeconds,
    int ConfirmStepSeconds,
    int WarmupSeconds,
    double FailThresholdPct,
    string SeedFingerprint,
    bool SeedReused,
    string ApiImage,
    bool ApiImageReused,
    int Parallelism,
    double WallClockSeconds,
    int PlannedLoadSeconds,
    int LegacyEquivalentSeconds);

public sealed record SweepStep(
    string Phase,
    int Rate,
    int DurationSeconds,
    double AchievedRps,
    double P95,
    double FailPct,
    long Ok,
    long Fail);

public sealed record StrategySweep(
    string Name,
    int StartRate,
    int? BreakingRate,
    int? MaxSustainedRate,
    string? Reason,
    string DatabaseVolume,
    List<SweepStep> Steps);

public sealed record SweepReport(string Timestamp, TestSetup Setup, List<StrategySweep> Strategies);

/// <summary>
/// Renders a self-contained load-sweep report with discovery and confirmed steps.
/// </summary>
public static class ConsolidatedReport
{
    private static readonly string[] Palette =
        ["#2563eb", "#16a34a", "#dc2626", "#d97706", "#7c3aed", "#0891b2", "#db2777"];

    public static string Render(string reportsRoot, SweepReport report)
    {
        Directory.CreateDirectory(reportsRoot);
        var htmlPath = Path.Combine(reportsRoot, "comparison.html");
        File.WriteAllText(htmlPath, Html(report));
        return htmlPath;
    }

    private static string Html(SweepReport report)
    {
        var names = report.Strategies.Select(s => s.Name).ToList();
        var speedup = report.Setup.PlannedLoadSeconds > 0
            ? report.Setup.LegacyEquivalentSeconds / (double)report.Setup.PlannedLoadSeconds
            : 0;
        var wallSpeedup = report.Setup.WallClockSeconds > 0
            ? report.Setup.LegacyEquivalentSeconds / report.Setup.WallClockSeconds
            : 0;

        var sb = new StringBuilder();
        sb.Append("""
            <!doctype html><html lang="en"><head><meta charset="utf-8">
            <meta name="viewport" content="width=device-width,initial-scale=1">
            <title>PerfLab - Load Sweep</title>
            <style>
              :root{color-scheme:light dark}
              body{font:15px/1.55 system-ui,sans-serif;margin:0;padding:2rem;max-width:1040px;margin-inline:auto;background:#fff;color:#111}
              @media(prefers-color-scheme:dark){body{background:#0d1117;color:#e6edf3}}
              h1{font-size:1.5rem;margin:0 0 .25rem}h2{font-size:1.1rem;margin:2rem 0 .75rem}h3{font-size:1rem;margin:1.2rem 0 .5rem}
              .sub{opacity:.65;margin:0 0 1.5rem}
              table{border-collapse:collapse;width:100%;font-variant-numeric:tabular-nums}
              th,td{padding:.4rem .7rem;text-align:right;border-bottom:1px solid #8884}
              th:first-child,td:first-child{text-align:left}thead th{border-bottom:2px solid #8886}
              .broke td{background:#dc262618;font-weight:600;color:#dc2626}.confirmed td{background:#16a34a10}
              .ok{color:#16a34a}.chip{display:inline-block;width:.7rem;height:.7rem;border-radius:2px;margin-right:.4rem;vertical-align:middle}
              .card{border:1px solid #8883;border-radius:10px;padding:1rem 1.25rem;overflow-x:auto;margin-bottom:.5rem}
              .setup{list-style:none;margin:0;padding:0}.setup li{display:flex;gap:1rem;padding:.3rem 0;border-bottom:1px solid #8882}
              .setup li:last-child{border-bottom:0}.setup b{flex:0 0 11rem;font-weight:600;opacity:.75}
              code{font-family:ui-monospace,monospace;background:#8881;padding:.1rem .35rem;border-radius:4px}
              .why{color:#dc2626}.legend{margin:.5rem 0 0;opacity:.85}svg{max-width:100%;height:auto}
            </style></head><body>
            """);

        sb.Append("<h1>PerfLab - Load Sweep</h1>");
        sb.Append(CultureInfo.InvariantCulture, $"<p class=\"sub\">{Esc(report.Setup.SweepMode)} - {Esc(report.Timestamp)}</p>");

        var s = report.Setup;
        sb.Append("<h2>Test setup</h2><div class=\"card\"><ul class=\"setup\">");
        Row(sb, "Endpoint", $"<code>{Esc(s.EndpointTemplate)}</code>");
        Row(sb, "Pagination", Esc(s.Pagination));
        Row(sb, "Resources", Esc(s.Resources));
        Row(sb, "Database", Esc(s.Database));
        var sweep = s.SweepMode == "full"
            ? $"full: <b>{s.ConfirmStepSeconds}s</b> per rate until the first failure, warm-up: <b>{s.WarmupSeconds}s</b>, rates: {Esc(s.SweepRange)}, fail threshold: {s.FailThresholdPct:0.#}%."
            : $"discovery: <b>{s.DiscoveryStepSeconds}s</b>, confirmed: <b>{s.ConfirmStepSeconds}s</b>, warm-up: <b>{s.WarmupSeconds}s</b>, rates: {Esc(s.SweepRange)}, fail threshold: {s.FailThresholdPct:0.#}%.";
        Row(sb, "Sweep", sweep);
        Row(sb, "Seed", $"{Esc(s.SeedFingerprint)} (reused: {s.SeedReused.ToString().ToLowerInvariant()})");
        Row(sb, "API image", $"{Esc(s.ApiImage)} (reused: {s.ApiImageReused.ToString().ToLowerInvariant()})");
        Row(sb, "Load seconds", $"{s.PlannedLoadSeconds}s planned vs {s.LegacyEquivalentSeconds}s legacy-equivalent; legacy/new = {speedup:F2}x");
        Row(sb, "Wall clock", $"{s.WallClockSeconds:F1}s total; legacy-equivalent/wall = {wallSpeedup:F2}x");
        var method = s.Parallelism == 1
            ? "Strict local isolation: one strategy active at a time; each strategy starts at the previous strategy's max sustained rate and gets its own API container, Postgres container, Docker network, and cloned DB volume."
            : $"Parallel mode (max {s.Parallelism} strategies): every strategy starts at the lowest configured rate and still gets its own API container, Postgres container, Docker network, and cloned DB volume. Strategies share only the inactive seed template and host CPU/I/O; use parallelism 1 for official comparisons.";
        Row(sb, "Method", Esc(method));
        sb.Append("</ul></div>");

        sb.Append("<h2>Breaking point</h2><div class=\"card\"><table><thead><tr>")
          .Append("<th>strategy</th><th>starts at (req/s)</th><th>max sustained (req/s)</th><th>breaks at (req/s)</th><th>DB volume</th><th>why it broke</th></tr></thead><tbody>");
        foreach (var st in report.Strategies)
        {
            var ci = names.IndexOf(st.Name);
            sb.Append("<tr><td><span class=\"chip\" style=\"background:").Append(Palette[ci % Palette.Length]).Append("\"></span>").Append(Esc(st.Name)).Append("</td>")
              .Append("<td>").Append(st.StartRate).Append("</td>")
              .Append("<td class=\"ok\">").Append(st.MaxSustainedRate?.ToString(CultureInfo.InvariantCulture) ?? "-").Append("</td>")
              .Append("<td>").Append(st.BreakingRate?.ToString(CultureInfo.InvariantCulture) ?? "did not break").Append("</td>")
              .Append("<td><code>").Append(Esc(st.DatabaseVolume)).Append("</code></td>")
              .Append("<td style=\"text-align:left\" class=\"why\">").Append(Esc(st.Reason ?? "-")).Append("</td></tr>");
        }
        sb.Append("</tbody></table></div>");

        sb.Append("<h2>Throughput vs offered load</h2><div class=\"card\">");
        sb.Append(Chart(report.Strategies, names));
        sb.Append("<div class=\"legend\">");
        for (var i = 0; i < names.Count; i++)
            sb.Append("<span style=\"margin-right:1rem\"><span class=\"chip\" style=\"background:").Append(Palette[i % Palette.Length]).Append("\"></span>").Append(Esc(names[i])).Append("</span>");
        sb.Append("</div></div>");

        sb.Append("<h2>Sweep detail</h2>");
        sb.Append(s.SweepMode == "full"
            ? "<p class=\"sub\">In sequential full mode, each strategy starts at the previous strategy's max sustained rate. A passing start searches upward; a failing start searches downward. The first strategy and all parallel strategies start at the lowest configured rate.</p>"
            : "<p class=\"sub\">Discovery rows are short probes. Confirmed rows are the official long measurements used for max sustained / breaking rate.</p>");
        foreach (var st in report.Strategies)
        {
            sb.Append("<h3>").Append(Esc(st.Name)).Append("</h3><div class=\"card\"><table><thead><tr>")
              .Append("<th>phase</th><th>offered req/s</th><th>seconds</th><th>achieved req/s</th><th>p95 ms</th><th>fail %</th><th>ok</th><th>fail</th></tr></thead><tbody>");
            foreach (var step in st.Steps)
            {
                var broke = step.Phase == "confirmed" && step.FailPct > report.Setup.FailThresholdPct;
                var confirmed = step.Phase == "confirmed";
                sb.Append(broke ? "<tr class=\"broke\">" : confirmed ? "<tr class=\"confirmed\">" : "<tr>")
                  .Append("<td>").Append(Esc(step.Phase)).Append("</td>")
                  .Append("<td>").Append(step.Rate).Append("</td>")
                  .Append("<td>").Append(step.DurationSeconds).Append("</td>")
                  .Append(Num(step.AchievedRps)).Append(Num(step.P95))
                  .Append("<td>").Append(step.FailPct.ToString("F1", CultureInfo.InvariantCulture)).Append("%</td>")
                  .Append(NumL(step.Ok)).Append(NumL(step.Fail)).Append("</tr>");
            }
            sb.Append("</tbody></table></div>");
        }

        sb.Append("</body></html>");
        return sb.ToString();
    }

    private static string Chart(List<StrategySweep> strategies, List<string> names)
    {
        const int w = 860, h = 380, ml = 64, mr = 16, mt = 20, mb = 48;
        int innerW = w - ml - mr, innerH = h - mt - mb;

        double maxRate = 1, maxRps = 1;
        foreach (var st in strategies)
            foreach (var step in st.Steps.Where(x => x.Phase == "confirmed"))
            {
                maxRate = Math.Max(maxRate, step.Rate);
                maxRps = Math.Max(maxRps, step.AchievedRps);
            }
        var axisMax = Math.Max(maxRate, maxRps) * 1.05;

        double X(double v) => ml + innerW * v / axisMax;
        double Y(double v) => mt + innerH * (1 - v / axisMax);
        string F(double d) => d.ToString("F1", CultureInfo.InvariantCulture);

        var svg = new StringBuilder();
        svg.Append(CultureInfo.InvariantCulture, $"<svg viewBox=\"0 0 {w} {h}\" xmlns=\"http://www.w3.org/2000/svg\" role=\"img\">");
        svg.Append(CultureInfo.InvariantCulture, $"<line x1=\"{F(X(0))}\" y1=\"{F(Y(0))}\" x2=\"{F(X(axisMax))}\" y2=\"{F(Y(axisMax))}\" stroke=\"#8884\" stroke-dasharray=\"4 4\"/>");
        for (var g = 0; g <= 4; g++)
        {
            var val = axisMax * g / 4;
            svg.Append(CultureInfo.InvariantCulture, $"<line x1=\"{ml}\" y1=\"{F(Y(val))}\" x2=\"{w - mr}\" y2=\"{F(Y(val))}\" stroke=\"#8882\"/>");
            svg.Append(CultureInfo.InvariantCulture, $"<text x=\"{ml - 8}\" y=\"{F(Y(val) + 4)}\" text-anchor=\"end\" font-size=\"11\" fill=\"currentColor\" opacity=\".6\">{val.ToString("F0", CultureInfo.InvariantCulture)}</text>");
            svg.Append(CultureInfo.InvariantCulture, $"<text x=\"{F(X(val))}\" y=\"{h - mb + 16}\" text-anchor=\"middle\" font-size=\"11\" fill=\"currentColor\" opacity=\".6\">{val.ToString("F0", CultureInfo.InvariantCulture)}</text>");
        }
        svg.Append(CultureInfo.InvariantCulture, $"<text x=\"{ml + innerW / 2}\" y=\"{h - 6}\" text-anchor=\"middle\" font-size=\"12\" fill=\"currentColor\" opacity=\".7\">offered req/s - confirmed steps only</text>");

        for (var si = 0; si < strategies.Count; si++)
        {
            var color = Palette[si % Palette.Length];
            var pts = strategies[si].Steps
                .Where(step => step.Phase == "confirmed")
                .Select(step => (X(step.Rate), Y(step.AchievedRps)))
                .ToList();
            if (pts.Count > 1)
                svg.Append(CultureInfo.InvariantCulture, $"<polyline points=\"{string.Join(" ", pts.Select(p => $"{F(p.Item1)},{F(p.Item2)}"))}\" fill=\"none\" stroke=\"{color}\" stroke-width=\"2\"/>");
            foreach (var p in pts)
                svg.Append(CultureInfo.InvariantCulture, $"<circle cx=\"{F(p.Item1)}\" cy=\"{F(p.Item2)}\" r=\"3.5\" fill=\"{color}\"/>");
        }
        svg.Append("</svg>");
        return svg.ToString();
    }

    private static void Row(StringBuilder sb, string label, string valueHtml) =>
        sb.Append("<li><b>").Append(Esc(label)).Append("</b><span>").Append(valueHtml).Append("</span></li>");

    private static string Num(double d) => "<td>" + d.ToString("F1", CultureInfo.InvariantCulture) + "</td>";
    private static string NumL(long l) => "<td>" + l.ToString(CultureInfo.InvariantCulture) + "</td>";
    private static string Esc(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
}
