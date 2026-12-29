namespace Coverage.Sidecar;

internal static class LogText
{
    public static string? SingleLine(string? value, int limit = 512)
    {
        if (value is null) return null;
        if (value.Length > limit) value = value[..limit] + "...";
        return value.Replace('\r', ' ').Replace('\n', ' ');
    }
}
