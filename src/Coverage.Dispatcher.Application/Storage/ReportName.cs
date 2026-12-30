using System.Text;

namespace Coverage.Dispatcher.Application;

public static class ReportName
{
    public static string Create(string? serviceUk, string? env, string? issueKey)
    {
        var name = $"{serviceUk?.Trim()}~{env?.Trim()}~{issueKey?.Trim()}";
        if (!IsValid(name))
        {
            throw new IngestValidationException(
                "serviceUk, env and issueKey are required. Use letters, digits, dots, underscores or hyphens " +
                "and keep the joined name within 200 UTF-8 bytes.");
        }

        return name;
    }

    public static bool IsValid(string name) =>
        Encoding.UTF8.GetByteCount(name) <= 200 &&
        name.Split('~') is { Length: 3 } parts &&
        parts.All(part => part is not ("" or "." or "..") &&
            part.EnumerateRunes().All(rune => Rune.IsLetterOrDigit(rune) || rune.Value is '.' or '_' or '-'));
}
