namespace WSR.Core.Storage;

public static class FileNameSanitizer
{
    private static readonly char[] InvalidChars = Path.GetInvalidFileNameChars();

    public static string SanitizedBaseName(string requested)
    {
        var value = string.IsNullOrWhiteSpace(requested) ? "Recording" : requested.Trim();
        foreach (var invalid in InvalidChars)
        {
            value = value.Replace(invalid, '-');
        }

        value = string.Join(" ", value.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        value = value.Trim('.', ' ');
        return string.IsNullOrWhiteSpace(value) ? "Recording" : value;
    }
}

