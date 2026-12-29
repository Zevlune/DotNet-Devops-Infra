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
        var pullRequest = result.PullRequest;
        var pullRequestNumber = result.PullRequestNumber ?? pullRequest?.Number;
        builder.AppendLine("<!doctype html>");
        builder.AppendLine("<html lang=\"zh-CN\">");
        builder.AppendLine("<head>");
        builder.AppendLine("  <meta charset=\"utf-8\">");
        builder.AppendLine("  <meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">");
        builder.AppendLine("  <title>增量覆盖率报告</title>");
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
        builder.AppendLine("    .metric.reference { border-color:#e7b89f; background:#fff7f2; }");
        builder.AppendLine("    .metric.reference strong { color:var(--warn); }");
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
        builder.AppendLine("  <h1>增量覆盖率报告</h1>");
        builder.Append("  <span class=\"badge ");
        builder.Append(result.Trusted ? "trusted" : "untrusted");
        builder.Append("\">");
        AppendEncoded(builder, result.Status);
        builder.Append(result.Trusted ? " / trusted / 可信" : " / not trusted / 不可信");
        builder.AppendLine("</span>");

        if (!result.Trusted)
        {
            var message = result.ObservedCoverageRate.HasValue
                ? "变更行覆盖率仅供参考。构建来源尚未通过独立验证，不能用于发布门禁。"
                : "本次无法确定变更行覆盖率，请检查下方错误。";
            builder.AppendLine($"  <p class=\"notice\">{message}</p>");
        }

        builder.AppendLine("  <h2>比较范围</h2>");
        builder.AppendLine("  <table>");
        AppendRow(builder, "需求", result.IssueKey);
        AppendRow(builder, "服务", result.ServiceUk);
        AppendRow(builder, "环境", result.Env);
        AppendRow(builder, "仓库", $"{result.Provider} / {result.Repository}");
        if (pullRequestNumber.HasValue)
            AppendRow(builder, "PR 编号", $"#{pullRequestNumber}");
        if (pullRequest is not null)
        {
            AppendRow(builder, "PR 状态", pullRequest.Merged ? "已合并" : "未合并");
            AppendRow(builder, "PR Head SHA", pullRequest.HeadSha);
            AppendRow(builder, "PR Base SHA", pullRequest.BaseSha);
            if (pullRequest.MergeCommitSha is not null)
                AppendRow(builder, pullRequest.Merged ? "合并提交" : "测试合并提交", pullRequest.MergeCommitSha);
        }
        AppendRow(builder, "来源分支或引用", result.Source);
        AppendRow(builder, "目标分支或引用", result.Target);
        AppendRow(builder, "Run ID", result.RunId);
        AppendRow(builder, "构建 SHA", result.BuildSha ?? "未提供");
        AppendRow(builder, "实际比较源 SHA", result.SourceSha ?? "未解析");
        AppendRow(builder, "实际比较目标 SHA", result.TargetSha ?? "未解析");
        AppendRow(builder, "差异基线 SHA", result.BaselineSha ?? "未解析");
        AppendRow(builder, "构建来源已验证", result.BuildProvenanceVerified ? "是" : "否");
        AppendRow(builder, "生成时间", result.GeneratedAt.ToString("O", CultureInfo.InvariantCulture));
        builder.AppendLine("  </table>");

        builder.AppendLine("  <h2>变更行覆盖率</h2>");
        builder.AppendLine("  <div class=\"summary\">");
        AppendMetric(builder, "变更文件数", result.ChangedFiles.Count.ToString(CultureInfo.InvariantCulture));
        AppendMetric(builder, "可执行变更行", result.ChangedLines.ToString(CultureInfo.InvariantCulture));
        AppendMetric(builder, "已覆盖变更行", result.CoveredChangedLines.ToString(CultureInfo.InvariantCulture));
        AppendMetric(builder, "未覆盖变更行", result.UncoveredChangedLines.ToString(CultureInfo.InvariantCulture));
        AppendMetric(
            builder,
            "可信变更行覆盖率",
            FormatTrustedCoverageRate(result));
        if (!result.Trusted && result.ObservedCoverageRate.HasValue)
        {
            AppendMetric(
                builder,
                "变更行覆盖率（仅供参考）",
                FormatCoverageRate(result.ObservedCoverageRate),
                reference: true);
        }

        builder.AppendLine("  </div>");

        builder.AppendLine("  <h2>变更文件</h2>");
        AppendStringList(builder, result.ChangedFiles, "没有新增或修改行。");

        builder.AppendLine("  <h2>存在未覆盖行的文件</h2>");
        AppendStringList(builder, result.UncoveredFiles, "无记录。");

        builder.AppendLine("  <h2>未覆盖行</h2>");
        if (result.UncoveredLines.Count == 0)
        {
            builder.AppendLine("  <p>无记录。</p>");
        }
        else
        {
            builder.AppendLine("  <table>");
            builder.AppendLine("    <thead><tr><th>文件</th><th>行号</th><th>命中次数</th></tr></thead>");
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

        builder.AppendLine("  <h2>路径未匹配的文件</h2>");
        AppendStringList(builder, result.UnmappedCoverageFiles, "无记录。");

        builder.AppendLine("  <h2>错误</h2>");
        if (result.Errors.Count == 0)
        {
            builder.AppendLine("  <p>无错误。</p>");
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

    private static void AppendMetric(
        StringBuilder builder,
        string label,
        string value,
        bool reference = false)
    {
        builder.Append("    <div class=\"metric");
        if (reference)
        {
            builder.Append(" reference");
        }

        builder.Append("\"><span>");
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

    private static string FormatTrustedCoverageRate(CoverageComparisonResult result)
    {
        return result.Trusted
            ? FormatCoverageRate(result.CoverageRate)
            : "不可判定";
    }

    private static void AppendEncoded(StringBuilder builder, string value) =>
        builder.Append(WebUtility.HtmlEncode(value));
}
