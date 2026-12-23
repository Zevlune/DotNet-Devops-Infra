using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Coverage.Dispatcher.Application;

public sealed record FinalReportArtifacts(string JsonPath, string HtmlPath);

public sealed class FinalReportBuilder(IArtifactStore artifactStore)
{
    public async Task<FinalReportArtifacts> BuildAndSaveAsync(
        CoverageComparisonResult result,
        CancellationToken cancellationToken = default)
    {
        var jsonPath = $"runs/{result.RunId}/result.json";
        var htmlPath = $"runs/{result.RunId}/report.html";
        var json = JsonSerializer.Serialize(result, DispatcherJson.Options);
        var html = BuildHtml(result);

        await artifactStore.WriteTextAsync(jsonPath, json, cancellationToken);
        await artifactStore.WriteTextAsync(htmlPath, html, cancellationToken);
        return new FinalReportArtifacts(jsonPath, htmlPath);
    }

    private static string BuildHtml(CoverageComparisonResult result)
    {
        var builder = new StringBuilder(8192);
        builder.AppendLine("<!doctype html>");
        builder.AppendLine("<html lang=\"zh-CN\">");
        builder.AppendLine("<head>");
        builder.AppendLine("  <meta charset=\"utf-8\">");
        builder.AppendLine("  <meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">");
        builder.AppendLine("  <title>Coverage Dispatcher Report</title>");
        builder.AppendLine("  <style>");
        builder.AppendLine("    :root { color-scheme: light; --ink:#1f2933; --muted:#52606d; --line:#d9e2ec; --ok:#0b6b45; --warn:#9c2e00; --bg:#f7f9fb; }");
        builder.AppendLine("    * { box-sizing: border-box; }");
        builder.AppendLine("    body { margin:0; background:var(--bg); color:var(--ink); font:14px/1.55 -apple-system,BlinkMacSystemFont,\"Segoe UI\",sans-serif; }");
        builder.AppendLine("    main { max-width:1100px; margin:0 auto; padding:32px 20px 56px; }");
        builder.AppendLine("    h1 { font-size:28px; margin:0 0 8px; }");
        builder.AppendLine("    h2 { font-size:18px; margin:28px 0 10px; padding-bottom:6px; border-bottom:1px solid var(--line); }");
        builder.AppendLine("    .badge { display:inline-block; padding:4px 10px; border-radius:999px; font-weight:700; letter-spacing:0; background:#e4e7eb; }");
        builder.AppendLine("    .badge.trusted { color:#fff; background:var(--ok); }");
        builder.AppendLine("    .badge.untrusted { color:#fff; background:var(--warn); }");
        builder.AppendLine("    .notice { margin:14px 0 0; padding:12px 14px; border-left:4px solid var(--warn); background:#fff4ed; color:#6b1d00; }");
        builder.AppendLine("    .summary { display:grid; grid-template-columns:repeat(auto-fit,minmax(160px,1fr)); gap:10px; margin-top:14px; }");
        builder.AppendLine("    .metric { border:1px solid var(--line); background:#fff; padding:12px; border-radius:6px; }");
        builder.AppendLine("    .metric span { display:block; color:var(--muted); font-size:12px; }");
        builder.AppendLine("    .metric strong { display:block; margin-top:4px; font-size:20px; }");
        builder.AppendLine("    table { width:100%; border-collapse:collapse; background:#fff; border:1px solid var(--line); }");
        builder.AppendLine("    th, td { text-align:left; vertical-align:top; padding:8px 10px; border-bottom:1px solid var(--line); overflow-wrap:anywhere; }");
        builder.AppendLine("    th { width:240px; color:var(--muted); font-weight:600; }");
        builder.AppendLine("    ul { margin:8px 0; padding-left:22px; }");
        builder.AppendLine("    code { font-family:ui-monospace,SFMono-Regular,Menlo,monospace; font-size:13px; }");
        builder.AppendLine("    .errors li { color:#8a1c1c; }");
        builder.AppendLine("  </style>");
        builder.AppendLine("</head>");
        builder.AppendLine("<body>");
        builder.AppendLine("<main>");
        builder.AppendLine("  <h1>Coverage Dispatcher Report</h1>");
        builder.Append("  <span class=\"badge ");
        builder.Append(result.Trusted ? "trusted" : "untrusted");
        builder.Append("\">");
        AppendEncoded(builder, result.Status);
        builder.Append(result.Trusted ? " / trusted" : " / not trusted");
        builder.AppendLine("</span>");

        if (!result.Trusted)
        {
            builder.AppendLine("  <p class=\"notice\">结果不可判定：本次比较不发布可信覆盖率，coverageRate 为 null。请处理下方 errors 后重试。</p>");
        }

        builder.AppendLine("  <h2>Metadata</h2>");
        builder.AppendLine("  <table>");
        AppendRow(builder, "Source", result.Source);
        AppendRow(builder, "Target", result.Target);
        AppendRow(builder, "Provider", result.Provider);
        AppendRow(builder, "Repository", result.Repository);
        AppendRow(builder, "Issue Key", result.IssueKey);
        AppendRow(builder, "Run ID", result.RunId);
        AppendRow(builder, "Build SHA", result.BuildSha ?? "not provided");
        AppendRow(builder, "Source SHA", result.SourceSha ?? "not resolved");
        AppendRow(builder, "Target SHA", result.TargetSha ?? "not resolved");
        AppendRow(builder, "Baseline SHA", result.BaselineSha ?? "not resolved");
        AppendRow(builder, "Merge-base SHA", result.MergeBaseSha ?? "not provided by provider");
        AppendRow(builder, "Build Provenance Verified", result.BuildProvenanceVerified ? "true" : "false");
        AppendRow(builder, "Generated At", result.GeneratedAt.ToString("O", CultureInfo.InvariantCulture));
        builder.AppendLine("  </table>");

        builder.AppendLine("  <h2>Change Coverage</h2>");
        builder.AppendLine("  <div class=\"summary\">");
        AppendMetric(builder, "Changed files", result.ChangedFiles.Count.ToString(CultureInfo.InvariantCulture));
        AppendMetric(builder, "Changed executable lines", result.ChangedLines.ToString(CultureInfo.InvariantCulture));
        AppendMetric(builder, "Covered changed lines", result.CoveredChangedLines.ToString(CultureInfo.InvariantCulture));
        AppendMetric(builder, "Uncovered changed lines", result.UncoveredChangedLines.ToString(CultureInfo.InvariantCulture));
        AppendMetric(builder, "Change line coverage", FormatCoverageRate(result.CoverageRate));
        builder.AppendLine("  </div>");

        builder.AppendLine("  <h2>Changed Files</h2>");
        AppendStringList(builder, result.ChangedFiles, "No changed files with added or modified lines.");

        builder.AppendLine("  <h2>Uncovered Files</h2>");
        AppendStringList(builder, result.UncoveredFiles, "No uncovered executable changed files.");

        builder.AppendLine("  <h2>Uncovered Lines</h2>");
        if (result.UncoveredLines.Count == 0)
        {
            builder.AppendLine("  <p>No uncovered executable changed lines.</p>");
        }
        else
        {
            builder.AppendLine("  <table>");
            builder.AppendLine("    <thead><tr><th>File</th><th>Line</th><th>Hits</th></tr></thead>");
            builder.AppendLine("    <tbody>");
            foreach (var line in result.UncoveredLines)
            {
                builder.Append("      <tr><td><code>");
                AppendEncoded(builder, line.File);
                builder.Append("</code></td><td>");
                builder.Append(line.Line.ToString(CultureInfo.InvariantCulture));
                builder.Append("</td><td>");
                builder.Append(line.Hits.ToString(CultureInfo.InvariantCulture));
                builder.AppendLine("</td></tr>");
            }

            builder.AppendLine("    </tbody>");
            builder.AppendLine("  </table>");
        }

        builder.AppendLine("  <h2>Unmapped Coverage Files</h2>");
        AppendStringList(builder, result.UnmappedCoverageFiles, "No unmapped coverage files.");

        builder.AppendLine("  <h2>Errors</h2>");
        if (result.Errors.Count == 0)
        {
            builder.AppendLine("  <p>No errors.</p>");
        }
        else
        {
            builder.AppendLine("  <ul class=\"errors\">");
            foreach (var error in result.Errors)
            {
                builder.Append("    <li>");
                AppendEncoded(builder, error);
                builder.AppendLine("</li>");
            }

            builder.AppendLine("  </ul>");
        }

        builder.AppendLine("</main>");
        builder.AppendLine("</body>");
        builder.AppendLine("</html>");
        return builder.ToString();
    }

    private static void AppendRow(StringBuilder builder, string label, string? value)
    {
        builder.Append("    <tr><th>");
        AppendEncoded(builder, label);
        builder.Append("</th><td>");
        AppendEncoded(builder, value ?? "");
        builder.AppendLine("</td></tr>");
    }

    private static void AppendMetric(StringBuilder builder, string label, string value)
    {
        builder.Append("    <div class=\"metric\"><span>");
        AppendEncoded(builder, label);
        builder.Append("</span><strong>");
        AppendEncoded(builder, value);
        builder.AppendLine("</strong></div>");
    }

    private static void AppendStringList(
        StringBuilder builder,
        IReadOnlyList<string> values,
        string emptyMessage)
    {
        if (values.Count == 0)
        {
            builder.Append("  <p>");
            AppendEncoded(builder, emptyMessage);
            builder.AppendLine("</p>");
            return;
        }

        builder.AppendLine("  <ul>");
        foreach (var value in values)
        {
            builder.Append("    <li><code>");
            AppendEncoded(builder, value);
            builder.AppendLine("</code></li>");
        }

        builder.AppendLine("  </ul>");
    }

    private static string FormatCoverageRate(double? rate)
    {
        return rate.HasValue
            ? (rate.Value * 100).ToString("0.00", CultureInfo.InvariantCulture) + "%"
            : "not determinable";
    }

    private static void AppendEncoded(StringBuilder builder, string value) =>
        builder.Append(WebUtility.HtmlEncode(value));
}
