using System.Globalization;
using System.Text;

namespace PerfLab.LoadTests;

public sealed record TestSetup(
    string EndpointTemplate, string Pagination, string Resources, string Database,
    string SweepRange, int StepSeconds, int WarmupSeconds, double FailThresholdPct);

public sealed record SweepStep(int Rate, double AchievedRps, double P95, double FailPct, long Ok, long Fail);

public sealed record StrategySweep(
    string Name, int? BreakingRate, int? MaxSustainedRate, string? Reason, List<SweepStep> Steps);

public sealed record SweepReport(string Timestamp, TestSetup Setup, List<StrategySweep> Strategies);

/// <summary>
/// Renders a single self-contained load-sweep report: for every strategy, the rate ramp, the
/// point where it starts failing (and why), and a throughput-vs-offered-load curve.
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
        var sb = new StringBuilder();
        sb.Append("""
            <!doctype html><html lang="en"><head><meta charset="utf-8">
            <meta name="viewport" content="width=device-width,initial-scale=1">
            <title>PerfLab — Load Sweep</title>
            <style>
              :root{color-scheme:light dark}
              body{font:15px/1.55 system-ui,sans-serif;margin:0;padding:2rem;max-width:960px;margin-inline:auto;background:#fff;color:#111}
              @media(prefers-color-scheme:dark){body{background:#0d1117;color:#e6edf3}}
              h1{font-size:1.5rem;margin:0 0 .25rem}h2{font-size:1.1rem;margin:2rem 0 .75rem}h3{font-size:1rem;margin:1.2rem 0 .5rem}
              .sub{opacity:.65;margin:0 0 1.5rem}
              table{border-collapse:collapse;width:100%;font-variant-numeric:tabular-nums}
              th,td{padding:.4rem .7rem;text-align:right;border-bottom:1px solid #8884}
              th:first-child,td:first-child{text-align:left}thead th{border-bottom:2px solid #8886}
              .broke td{background:#dc262618;font-weight:600;color:#dc2626}
              .ok{color:#16a34a}.chip{display:inline-block;width:.7rem;height:.7rem;border-radius:2px;margin-right:.4rem;vertical-align:middle}
              .card{border:1px solid #8883;border-radius:10px;padding:1rem 1.25rem;overflow-x:auto;margin-bottom:.5rem}
              .setup{list-style:none;margin:0;padding:0}.setup li{display:flex;gap:1rem;padding:.3rem 0;border-bottom:1px solid #8882}
              .setup li:last-child{border-bottom:0}.setup b{flex:0 0 9rem;font-weight:600;opacity:.75}
              code{font-family:ui-monospace,monospace;background:#8881;padding:.1rem .35rem;border-radius:4px}
              .why{color:#dc2626}.legend{margin:.5rem 0 0;opacity:.85}svg{max-width:100%;height:auto}
            </style></head><body>
            """);

        sb.Append("<h1>PerfLab — Load Sweep</h1>");
        sb.Append(CultureInfo.InvariantCulture, $"<p class=\"sub\">ramp until failure · {Esc(report.Timestamp)}</p>");

        var s = report.Setup;
        sb.Append("<h2>Test setup</h2><div class=\"card\"><ul class=\"setup\">");
        Row(sb, "Endpoint", $"<code>{Esc(s.EndpointTemplate)}</code>");
        Row(sb, "Pagination", Esc(s.Pagination));
        Row(sb, "Resources", Esc(s.Resources));
        Row(sb, "Database", Esc(s.Database));
        Row(sb, "Sweep", $"each step offers a fixed rate of <b>N req/s for {s.StepSeconds}s</b> (= N×{s.StepSeconds} requests), ramping N through {Esc(s.SweepRange)} req/s, after a {s.WarmupSeconds}s warm-up. A strategy \"breaks\" at the first rate where more than {s.FailThresholdPct:0.#}% of that step's requests fail.");
        Row(sb, "Method", "Each strategy on its own fresh, resource-capped API + Postgres containers (real Kestrel over HTTP). Ramp stops at the first failing step; the reason is read from the API container logs.");
        sb.Append("</ul></div>");

        // Summary: breaking point per strategy.
        sb.Append("<h2>Breaking point</h2><div class=\"card\"><table><thead><tr>")
          .Append("<th>strategy</th><th>max sustained (req/s)</th><th>breaks at (req/s)</th><th>why it broke</th></tr></thead><tbody>");
        foreach (var st in report.Strategies)
        {
            var ci = names.IndexOf(st.Name);
            sb.Append("<tr><td><span class=\"chip\" style=\"background:").Append(Palette[ci % Palette.Length]).Append("\"></span>").Append(Esc(st.Name)).Append("</td>")
              .Append("<td class=\"ok\">").Append(st.MaxSustainedRate?.ToString() ?? "—").Append("</td>")
              .Append("<td>").Append(st.BreakingRate?.ToString() ?? "did not break").Append("</td>")
              .Append("<td style=\"text-align:left\" class=\"why\">").Append(Esc(st.Reason ?? "—")).Append("</td></tr>");
        }
        sb.Append("</tbody></table></div>");

        // Throughput curve: offered rate vs achieved rps.
        sb.Append("<h2>Throughput vs offered load</h2><div class=\"card\">");
        sb.Append(Chart(report.Strategies, names));
        sb.Append("<div class=\"legend\">");
        for (var i = 0; i < names.Count; i++)
            sb.Append("<span style=\"margin-right:1rem\"><span class=\"chip\" style=\"background:").Append(Palette[i % Palette.Length]).Append("\"></span>").Append(Esc(names[i])).Append("</span>");
        sb.Append("</div></div>");

        // Per-strategy step detail.
        sb.Append("<h2>Sweep detail</h2>");
        sb.Append(CultureInfo.InvariantCulture,
            $"<p class=\"sub\">Each row is one {report.Setup.StepSeconds}s step. <b>offered</b> = target req/s. " +
            $"<b>achieved</b> = req/s actually completed (drops below offered once saturated). " +
            $"<b>ok + fail</b> = total requests in that step (offered × {report.Setup.StepSeconds}s).</p>");
        foreach (var st in report.Strategies)
        {
            sb.Append("<h3>").Append(Esc(st.Name)).Append("</h3><div class=\"card\"><table><thead><tr>")
              .Append("<th>offered req/s</th><th>achieved req/s</th><th>p95 ms</th><th>fail %</th><th>ok</th><th>fail</th></tr></thead><tbody>");
            foreach (var step in st.Steps)
            {
                var broke = st.BreakingRate.HasValue && step.Rate == st.BreakingRate.Value;
                sb.Append(broke ? "<tr class=\"broke\">" : "<tr>")
                  .Append("<td>").Append(step.Rate).Append("</td>")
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
            foreach (var step in st.Steps)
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
        // ideal y=x reference
        svg.Append(CultureInfo.InvariantCulture, $"<line x1=\"{F(X(0))}\" y1=\"{F(Y(0))}\" x2=\"{F(X(axisMax))}\" y2=\"{F(Y(axisMax))}\" stroke=\"#8884\" stroke-dasharray=\"4 4\"/>");
        for (var g = 0; g <= 4; g++)
        {
            var val = axisMax * g / 4;
            svg.Append(CultureInfo.InvariantCulture, $"<line x1=\"{ml}\" y1=\"{F(Y(val))}\" x2=\"{w - mr}\" y2=\"{F(Y(val))}\" stroke=\"#8882\"/>");
            svg.Append(CultureInfo.InvariantCulture, $"<text x=\"{ml - 8}\" y=\"{F(Y(val) + 4)}\" text-anchor=\"end\" font-size=\"11\" fill=\"currentColor\" opacity=\".6\">{val.ToString("F0", CultureInfo.InvariantCulture)}</text>");
            svg.Append(CultureInfo.InvariantCulture, $"<text x=\"{F(X(val))}\" y=\"{h - mb + 16}\" text-anchor=\"middle\" font-size=\"11\" fill=\"currentColor\" opacity=\".6\">{val.ToString("F0", CultureInfo.InvariantCulture)}</text>");
        }
        svg.Append(CultureInfo.InvariantCulture, $"<text x=\"{ml + innerW / 2}\" y=\"{h - 6}\" text-anchor=\"middle\" font-size=\"12\" fill=\"currentColor\" opacity=\".7\">offered req/s →  (dashed = ideal)</text>");

        for (var si = 0; si < strategies.Count; si++)
        {
            var color = Palette[si % Palette.Length];
            var pts = strategies[si].Steps.Select(step => (X(step.Rate), Y(step.AchievedRps))).ToList();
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
