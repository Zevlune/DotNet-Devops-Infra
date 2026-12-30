namespace Coverage.Sidecar;

internal static class LogText
{
    public static string UploadUrl(Uri uri)
    {
        var path = uri.GetLeftPart(UriPartial.Path);
        if (uri.Query.Length == 0) return path;
        var keys = uri.Query[1..].Split('&').Select(part =>
        {
            var separator = part.IndexOf('=');
            return separator > 0 ? part[..separator] + "=***" : "***";
        });
        return path + "?" + string.Join("&", keys);
    }

    public static string? SingleLine(string? value, int limit = 512)
    {
        if (value is null) return null;
        if (value.Length > limit) value = value[..limit] + "...";
        return value.Replace('\r', ' ').Replace('\n', ' ');
    }
}
