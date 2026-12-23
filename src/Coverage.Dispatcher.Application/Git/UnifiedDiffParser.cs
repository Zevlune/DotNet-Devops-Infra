using System.Globalization;
using System.Text.RegularExpressions;

namespace Coverage.Dispatcher.Application;

public sealed partial class UnifiedDiffParser
{
    [GeneratedRΩegex(@"^@@ -(?<oldStart>\d+)(?:,(?<oldCount>\d+))? \+(?<newStart>\d+)(?:,(?<newCount>\d+))? @@(?: .*)?$",
        RegexOptions.CultureInvariant)]
    public static Regex HunkHeaderRegex()
    {
        throw new NotImplementedException();
    }

    public ParsedFilePatch ParseFilePatch(string repositoryPath, string? patch)
    {
        if (!TryNormalizeRepositoryPath(repositoryPath, out var normalizedPath, out var pathError))
        {
            return new ParsedFilePatch
            {
                Path = repositoryPath,
                Errors = [pathError]
            };
        }

        if (string.IsNullOrWhiteSpace(patch))
        {
            return new ParsedFilePatch
            {
                Path = normalizedPath,
                Errors = [$"Diff file '{normalizedPath}' does not include patch data."]
            };
        }

        var lines = SplitLines(patch);
        var firstHunkIndex = Array.FindIndex(lines, line => line.StartsWith("@@", StringComparison.Ordinal));
        if (firstHunkIndex < 0)
        {
            return new ParsedFilePatch
            {
                Path = normalizedPath,
                Errors = [$"Patch for '{normalizedPath}' contains no unified diff hunks."]
            };
        }

        for (var index = 0; index < firstHunkIndex; index++)
        {
            var line = lines[index];
            if (line.Length == 0 ||
                line.StartsWith("diff --git ", StringComparison.Ordinal) ||
                line.StartsWith("--- ", StringComparison.Ordinal) ||
                line.StartsWith("+++ ", StringComparison.Ordinal) ||
                line.StartsWith("index ", StringComparison.Ordinal) ||
                line.StartsWith("old mode ", StringComparison.Ordinal) ||
                line.StartsWith("new mode ", StringComparison.Ordinal) ||
                line.StartsWith("new file mode ", StringComparison.Ordinal) ||
                line.StartsWith("deleted file mode ", StringComparison.Ordinal) ||
                line.StartsWith("similarity index ", StringComparison.Ordinal) ||
                line.StartsWith("rename from ", StringComparison.Ordinal) ||
                line.StartsWith("rename to ", StringComparison.Ordinal))
            {
                continue;
            }

            return new ParsedFilePatch
            {
                Path = normalizedPath,
                Errors = [$"Patch for '{normalizedPath}' contains unexpected content before the first hunk."]
            };
        }

        var hunkResult = ParseHunks(lines, firstHunkIndex, normalizedPath);
        var addedLines = hunkResult.AddedLines.Distinct().Order().ToArray();
        return new ParsedFilePatch
        {
            Path = normalizedPath,
            AddedOrModifiedLines = addedLines,
            Errors = hunkResult.Errors
        };
    }

    public UnifiedDiffParseResult Parse(string unifiedDiff)
    {
        if (string.IsNullOrWhiteSpace(unifiedDiff))
        {
            return new UnifiedDiffParseResult
            {
                Errors = ["Unified diff is empty."]
            };
        }

        var lines = SplitLines(unifiedDiff);
        var files = new List<DiffFile>();
        var errors = new List<string>();
        Section? current = null;

        void FinalizeCurrent()
        {
            if (current is null)
            {
                return;
            }

            if (current.BodyLines.Count == 0)
            {
                if (!current.IsDeleted)
                {
                    errors.Add($"Diff file '{current.DisplayPath}' contains no patch hunks.");
                }

                current = null;
                return;
            }

            var hunkResult = ParseHunks(current.BodyLines.ToArray(), 0, current.DisplayPath);
            errors.AddRange(hunkResult.Errors);
            var addedLines = hunkResult.AddedLines.Distinct().Order().ToArray();
            if (addedLines.Length > 0)
            {
                files.Add(new DiffFile(current.DisplayPath, addedLines));
            }

            current = null;
        }

        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index];
            if (line.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                FinalizeCurrent();
                continue;
            }

            if (line.StartsWith("Binary files ", StringComparison.Ordinal) ||
                line.Equals("GIT binary patch", StringComparison.Ordinal))
            {
                FinalizeCurrent();
                errors.Add("Unified diff contains a binary file or binary patch without textual line coverage data.");
                continue;
            }

            if (line.StartsWith("--- ", StringComparison.Ordinal) &&
                index + 1 < lines.Length &&
                lines[index + 1].StartsWith("+++ ", StringComparison.Ordinal))
            {
                FinalizeCurrent();
                var oldPath = ParseHeaderPath(lines[index][4..], "a/");
                var newPath = ParseHeaderPath(lines[index + 1][4..], "b/");
                var isDeleted = newPath == "/dev/null";
                var selectedPath = isDeleted ? oldPath : newPath;
                if (!TryNormalizeRepositoryPath(selectedPath, out var normalizedPath, out var pathError))
                {
                    errors.Add(pathError);
                    current = null;
                    index++;
                    continue;
                }

                current = new Section(normalizedPath, isDeleted);
                index++;
                continue;
            }

            if (line.StartsWith("@@", StringComparison.Ordinal))
            {
                if (current is null)
                {
                    errors.Add($"Unified diff hunk at line {index + 1} is not associated with a file header.");
                    continue;
                }

                current.BodyLines.Add(line);
                continue;
            }

            if (current is not null && current.BodyLines.Count > 0)
            {
                current.BodyLines.Add(line);
            }
        }

        FinalizeCurrent();
        return new UnifiedDiffParseResult
        {
            Files = files,
            Errors = errors
        };
    }

    public static bool TryNormalizeRepositoryPath(string? rawPath, out string normalizedPath, out string error)
    {
        normalizedPath = "";
        error = "";
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            error = "Diff path is empty.";
            return false;
        }

        if (rawPath.Any(char.IsControl))
        {
            error = "Diff path contains invalid control characters.";
            return false;
        }

        var candidate = rawPath.Replace('\\', '/').Trim();
        while (candidate.StartsWith("./", StringComparison.Ordinal))
        {
            candidate = candidate[2..];
        }

        if (candidate.Length == 0 ||
            candidate.StartsWith('/') ||
            (candidate.Length >= 2 && char.IsAsciiLetter(candidate[0]) && candidate[1] == ':'))
        {
            error = $"Diff path '{rawPath}' is not repository-relative.";
            return false;
        }

        var segments = candidate.Split('/');
        if (segments.Any(segment => segment.Length == 0 || segment is "." or ".."))
        {
            error = $"Diff path '{rawPath}' contains an invalid segment.";
            return false;
        }

        normalizedPath = string.Join('/', segments);
        return true;
    }

    private static HunkResult ParseHunks(string[] lines, int startIndex, string filePath)
    {
        var addedLines = new List<int>();
        var errors = new List<string>();
        var index = startIndex;
        var hunkCount = 0;

        while (index < lines.Length)
        {
            var header = lines[index];
            if (!header.StartsWith("@@", StringComparison.Ordinal))
            {
                errors.Add($"Patch for '{filePath}' contains unexpected data outside a hunk.");
                index++;
                continue;
            }

            var headerMatch = HunkHeaderRegex().Match(header);
            if (!headerMatch.Success)
            {
                errors.Add($"Patch for '{filePath}' has a malformed hunk header.");
                index++;
                continue;
            }

            hunkCount++;
            var oldCount = headerMatch.Groups["oldCount"].Success
                ? int.Parse(headerMatch.Groups["oldCount"].Value, CultureInfo.InvariantCulture)
                : 1;
            var newCount = headerMatch.Groups["newCount"].Success
                ? int.Parse(headerMatch.Groups["newCount"].Value, CultureInfo.InvariantCulture)
                : 1;
            var newLine = int.Parse(headerMatch.Groups["newStart"].Value, CultureInfo.InvariantCulture);
            var oldConsumed = 0;
            var newConsumed = 0;
            index++;

            while (index < lines.Length && !lines[index].StartsWith("@@", StringComparison.Ordinal))
            {
                var line = lines[index];
                if (line.StartsWith('\\'))
                {
                    index++;
                    continue;
                }

                if (line.StartsWith('+'))
                {
                    newConsumed++;
                    addedLines.Add(newLine);
                    newLine++;
                }
                else if (line.StartsWith('-'))
                {
                    oldConsumed++;
                }
                else if (line.StartsWith(' '))
                {
                    oldConsumed++;
                    newConsumed++;
                    newLine++;
                }
                else
                {
                    errors.Add($"Patch for '{filePath}' contains a malformed hunk line.");
                    index++;
                    continue;
                }

                if (oldConsumed > oldCount || newConsumed > newCount)
                {
                    errors.Add($"Patch for '{filePath}' has more lines than declared by its hunk header.");
                }

                index++;
            }

            if (oldConsumed != oldCount || newConsumed != newCount)
            {
                errors.Add($"Patch for '{filePath}' is truncated or does not match its hunk line counts.");
            }
        }

        if (hunkCount == 0)
        {
            errors.Add($"Patch for '{filePath}' contains no unified diff hunks.");
        }

        return new HunkResult(addedLines, errors);
    }

    private static string ParseHeaderPath(string raw, string prefix)
    {
        var value = raw.TrimStart();
        var tabIndex = value.IndexOf('\t');
        if (tabIndex >= 0)
        {
            value = value[..tabIndex];
        }

        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
        {
            value = Regex.Unescape(value[1..^1]);
        }

        if (value == "/dev/null")
        {
            return value;
        }

        if (value.StartsWith(prefix, StringComparison.Ordinal))
        {
            value = value[prefix.Length..];
        }

        return value;
    }

    private static string[] SplitLines(string text)
    {
        var normalized = text
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');
        var lines = normalized.Split('\n');
        return normalized.EndsWith('\n') ? lines[..^1] : lines;
    }

    private sealed class Section(string displayPath, bool isDeleted)
    {
        public string DisplayPath { get; } = displayPath;
        public bool IsDeleted { get; } = isDeleted;
        public List<string> BodyLines { get; } = new();
    }

    private sealed record HunkResult(IReadOnlyList<int> AddedLines, IReadOnlyList<string> Errors);
}
