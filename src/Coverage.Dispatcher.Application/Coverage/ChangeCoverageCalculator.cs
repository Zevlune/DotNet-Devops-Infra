namespace Coverage.Dispatcher.Application;

public sealed class ChangeCoverageResult
{
    public IReadOnlyList<string> ChangedFiles { get; init; } = Array.Empty<string>();
    public int ChangedLines { get; init; }
    public int CoveredChangedLines { get; init; }
    public int UncoveredChangedLines { get; init; }
    public double? CoverageRate { get; init; }
    public IReadOnlyList<string> UnmappedCoverageFiles { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> UncoveredFiles { get; init; } = Array.Empty<string>();
    public IReadOnlyList<UncoveredLine> UncoveredLines { get; init; } = Array.Empty<UncoveredLine>();
    public IReadOnlyList<string> Errors { get; init; } = Array.Empty<string>();
}

public sealed class ChangeCoverageCalculator
{
    public ChangeCoverageResult Calculate(
        IReadOnlyList<DiffFile> diffFiles,
        CoberturaParseResult coverage)
    {
        var errors = new List<string>();
        var errorSet = new HashSet<string>(StringComparer.Ordinal);
        var unmappedFiles = new HashSet<string>(coverage.UnmappedFiles, StringComparer.Ordinal);
        var changedFiles = new HashSet<string>(StringComparer.Ordinal);
        var uncoveredFiles = new HashSet<string>(StringComparer.Ordinal);
        var uncoveredLines = new List<UncoveredLine>();
        var changedLines = 0;
        var coveredChangedLines = 0;
        var pathMappingFailed = false;

        void AddError(string message)
        {
            if (errorSet.Add(message))
            {
                errors.Add(message);
            }
        }

        foreach (var coverageError in coverage.Errors)
        {
            AddError(coverageError);
        }

        foreach (var unmappedCoverageFile in coverage.UnmappedFiles)
        {
            unmappedFiles.Add(unmappedCoverageFile);
        }

        foreach (var diffFile in diffFiles.OrderBy(file => file.Path, StringComparer.Ordinal))
        {
            if (!UnifiedDiffParser.TryNormalizeRepositoryPath(diffFile.Path, out var normalizedDiffPath, out var pathError))
            {
                AddError(pathError);
                pathMappingFailed = true;
                continue;
            }

            if (diffFile.AddedOrModifiedLines.Count == 0)
            {
                continue;
            }

            changedFiles.Add(normalizedDiffPath);

            if (!coverage.Files.TryGetValue(normalizedDiffPath, out var coverageFile))
            {
                AddError($"Diff file '{normalizedDiffPath}' does not exactly map to any Cobertura file after normalization.");
                unmappedFiles.Add(normalizedDiffPath);
                pathMappingFailed = true;
                continue;
            }

            foreach (var lineNumber in diffFile.AddedOrModifiedLines.Distinct().Order())
            {
                if (!coverageFile.Lines.TryGetValue(lineNumber, out var hits))
                {
                    continue;
                }

                changedLines++;
                if (hits > 0)
                {
                    coveredChangedLines++;
                }
                else
                {
                    uncoveredFiles.Add(coverageFile.NormalizedPath);
                    uncoveredLines.Add(new UncoveredLine(
                        coverageFile.NormalizedPath,
                        lineNumber,
                        hits));
                }
            }
        }

        if (coverage.Files.Count == 0)
        {
            AddError("No Cobertura coverage files are available for comparison.");
        }

        if (changedLines == 0)
        {
            AddError("No executable added or modified lines could be mapped to Cobertura coverage data.");
        }

        double? coverageRate = null;
        if (errors.Count == 0 && !pathMappingFailed && changedLines > 0)
        {
            coverageRate = Math.Round(
                (double)coveredChangedLines / changedLines,
                6,
                MidpointRounding.AwayFromZero);
        }

        return new ChangeCoverageResult
        {
            ChangedFiles = changedFiles.Order(StringComparer.Ordinal).ToArray(),
            ChangedLines = changedLines,
            CoveredChangedLines = coveredChangedLines,
            UncoveredChangedLines = changedLines - coveredChangedLines,
            CoverageRate = coverageRate,
            UnmappedCoverageFiles = unmappedFiles.Order(StringComparer.Ordinal).ToArray(),
            UncoveredFiles = uncoveredFiles.Order(StringComparer.Ordinal).ToArray(),
            UncoveredLines = uncoveredLines
                .OrderBy(line => line.File, StringComparer.Ordinal)
                .ThenBy(line => line.Line)
                .ToArray(),
            Errors = errors
        };
    }
}
