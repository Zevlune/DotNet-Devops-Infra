using System.Globalization;
using System.Xml;

namespace Coverage.Dispatcher.Application;

public sealed record CoberturaFile(
    string NormalizedPath,
    IReadOnlyDictionary<int, long> Lines);

public sealed class CoberturaParseResult
{
    public IReadOnlyDictionary<string, CoberturaFile> Files { get; init; } =
        new Dictionary<string, CoberturaFile>(StringComparer.Ordinal);

    public IReadOnlyList<string> UnmappedFiles { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Errors { get; init; } = Array.Empty<string>();
    public int ExecutableLineCount { get; init; }
}

public sealed class CoberturaPathNormalizer
{
    public static bool TryNormalize(
        string? rawPath,
        string? pathPrefix,
        out string normalizedPath,
        out string error)
    {
        normalizedPath = "";
        error = "";
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            error = "Cobertura class filename is empty.";
            return false;
        }

        if (rawPath.Any(char.IsControl))
        {
            error = "Cobertura file path contains control characters.";
            return false;
        }

        var raw = CollapseSlashes(rawPath.Trim().Replace('\\', '/'));
        var isWindowsDrive = raw.Length >= 2 && char.IsAsciiLetter(raw[0]) && raw[1] == ':';
        var isAbsolute = isWindowsDrive || raw.StartsWith('/');

        if (isWindowsDrive)
        {
            raw = raw[2..];
        }

        raw = CollapseSlashes(raw);

        string normalizedPrefix;
        if (!string.IsNullOrWhiteSpace(pathPrefix))
        {
            if (!TryNormalizePrefix(pathPrefix, out normalizedPrefix, out error))
            {
                return false;
            }
        }
        else
        {
            normalizedPrefix = "";
        }

        if (!isAbsolute)
        {
            while (raw.StartsWith("./", StringComparison.Ordinal))
            {
                raw = raw[2..];
            }
        }

        if (normalizedPrefix.Length > 0)
        {
            var prefixWithoutLeadingSlash = normalizedPrefix.TrimStart('/');
            var rawWithoutLeadingSlash = raw.TrimStart('/');
            if (rawWithoutLeadingSlash.Equals(prefixWithoutLeadingSlash, StringComparison.OrdinalIgnoreCase) ||
                rawWithoutLeadingSlash.StartsWith(prefixWithoutLeadingSlash + "/", StringComparison.OrdinalIgnoreCase))
            {
                raw = rawWithoutLeadingSlash[prefixWithoutLeadingSlash.Length..].TrimStart('/');
                isAbsolute = false;
            }
        }

        if (isAbsolute)
        {
            if (raw.StartsWith("/app/", StringComparison.OrdinalIgnoreCase))
            {
                raw = raw["/app/".Length..];
            }
            else if (raw.StartsWith("/src/", StringComparison.OrdinalIgnoreCase))
            {
                raw = raw["/src/".Length..];
            }
            else
            {
                error = "Absolute Cobertura path cannot be mapped to the repository; configure pathPrefix to the build/repository root.";
                return false;
            }
        }

        raw = raw.Trim('/');
        if (raw.Length == 0)
        {
            error = "Cobertura path normalizes to an empty repository path.";
            return false;
        }

        var segments = raw.Split('/');
        if (segments.Any(segment => segment.Length == 0 || segment is "." or ".."))
        {
            error = "Cobertura path contains an invalid segment.";
            return false;
        }

        normalizedPath = string.Join('/', segments);
        return true;
    }

    private static bool TryNormalizePrefix(string pathPrefix, out string normalizedPrefix, out string error)
    {
        normalizedPrefix = "";
        error = "";
        var prefix = CollapseSlashes(pathPrefix.Trim().Replace('\\', '/'));
        if (prefix.Any(char.IsControl))
        {
            error = "pathPrefix contains control characters.";
            return false;
        }

        if (prefix.Length >= 2 && char.IsAsciiLetter(prefix[0]) && prefix[1] == ':')
        {
            prefix = prefix[2..];
        }

        prefix = CollapseSlashes(prefix).TrimEnd('/');
        if (prefix.Length == 0 || prefix == "/")
        {
            return true;
        }

        var segments = prefix.Trim('/').Split('/');
        if (segments.Any(segment => segment.Length == 0 || segment is "." or ".."))
        {
            error = "pathPrefix contains an invalid segment.";
            return false;
        }

        normalizedPrefix = prefix;
        return true;
    }

    private static string CollapseSlashes(string path)
    {
        var builder = new System.Text.StringBuilder(path.Length);
        var previousWasSlash = false;
        foreach (var character in path)
        {
            if (character == '/')
            {
                if (!previousWasSlash)
                {
                    builder.Append(character);
                }

                previousWasSlash = true;
            }
            else
            {
                builder.Append(character);
                previousWasSlash = false;
            }
        }

        return builder.ToString();
    }
}

public sealed class CoberturaParser
{
    public async Task<CoberturaParseResult> ParseAsync(
        Stream coverageStream,
        string? pathPrefix,
        CancellationToken cancellationToken = default,
        string repositorySubdirectory = "")
    {
        var errors = new List<string>();
        var unmappedFiles = new HashSet<string>(StringComparer.Ordinal);
        var rawFiles = new Dictionary<string, Dictionary<int, long>>(StringComparer.Ordinal);
        var classCount = 0;
        var sawRoot = false;
        var currentFile = (string?)null;
        var currentClassDepth = -1;

        try
        {
            var settings = new XmlReaderSettings
            {
                Async = true,
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreComments = true,
                IgnoreProcessingInstructions = true,
                IgnoreWhitespace = true
            };

            using var reader = XmlReader.Create(coverageStream, settings);
            while (await reader.ReadAsync())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (reader.NodeType == XmlNodeType.Element)
                {
                    if (!sawRoot)
                    {
                        sawRoot = true;
                        if (!reader.LocalName.Equals("coverage", StringComparison.OrdinalIgnoreCase))
                        {
                            errors.Add("Coverage document root element is not <coverage>.");
                            return EmptyResult(errors, unmappedFiles);
                        }
                    }

                    if (reader.LocalName.Equals("class", StringComparison.OrdinalIgnoreCase))
                    {
                        classCount++;
                        var filename = reader.GetAttribute("filename");
                        if (!CoberturaPathNormalizer.TryNormalize(filename, pathPrefix, out var normalized, out var pathError))
                        {
                            var display = string.IsNullOrWhiteSpace(filename) ? "(missing filename)" : filename;
                            unmappedFiles.Add(display);
                            errors.Add($"Unmapped Cobertura file '{display}': {pathError}");
                            currentFile = null;
                            currentClassDepth = reader.Depth;
                        }
                        else
                        {
                            if (repositorySubdirectory.Length > 0)
                                normalized = $"{repositorySubdirectory}/{normalized}";
                            currentFile = normalized;
                            currentClassDepth = reader.Depth;
                            if (!rawFiles.ContainsKey(normalized))
                            {
                                rawFiles[normalized] = new Dictionary<int, long>();
                            }
                        }
                    }
                    else if (reader.LocalName.Equals("line", StringComparison.OrdinalIgnoreCase) &&
                             currentFile is not null &&
                             reader.Depth > currentClassDepth)
                    {
                        var numberText = reader.GetAttribute("number");
                        var hitsText = reader.GetAttribute("hits");
                        if (!int.TryParse(
                                numberText,
                                NumberStyles.Integer,
                                CultureInfo.InvariantCulture,
                                out var lineNumber) ||
                            lineNumber <= 0)
                        {
                            errors.Add($"Cobertura file '{currentFile}' contains a line with an invalid number.");
                            continue;
                        }

                        if (!long.TryParse(
                                hitsText,
                                NumberStyles.Integer,
                                CultureInfo.InvariantCulture,
                                out var hits) ||
                            hits < 0)
                        {
                            errors.Add($"Cobertura file '{currentFile}' line {lineNumber} contains invalid hits.");
                            continue;
                        }

                        var lineHits = rawFiles[currentFile];
                        if (!lineHits.TryGetValue(lineNumber, out var existingHits) || hits > existingHits)
                        {
                            lineHits[lineNumber] = hits;
                        }
                    }
                }
                else if (reader.NodeType == XmlNodeType.EndElement &&
                         reader.LocalName.Equals("class", StringComparison.OrdinalIgnoreCase))
                {
                    currentFile = null;
                    currentClassDepth = -1;
                }
            }
        }
        catch (XmlException exception)
        {
            errors.Add($"Invalid Cobertura XML at line {exception.LineNumber}, position {exception.LinePosition}.");
        }
        catch (IOException)
        {
            errors.Add("Cobertura XML could not be read.");
        }

        if (!sawRoot && errors.Count == 0)
        {
            errors.Add("Coverage document is empty.");
        }

        if (classCount == 0)
        {
            errors.Add("Cobertura report contains no <class> entries.");
        }

        var executableLineCount = rawFiles.Values.Sum(lines => lines.Count);
        if (executableLineCount == 0)
        {
            errors.Add("Cobertura report is empty: no executable lines were found.");
        }

        return new CoberturaParseResult
        {
            Files = rawFiles
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .ToDictionary(
                    pair => pair.Key,
                    pair => new CoberturaFile(pair.Key, pair.Value),
                    StringComparer.Ordinal),
            UnmappedFiles = unmappedFiles.Order(StringComparer.Ordinal).ToArray(),
            Errors = errors,
            ExecutableLineCount = executableLineCount
        };
    }

    private static CoberturaParseResult EmptyResult(List<string> errors, HashSet<string> unmappedFiles) =>
        new()
        {
            UnmappedFiles = unmappedFiles.Order(StringComparer.Ordinal).ToArray(),
            Errors = errors
        };
}
