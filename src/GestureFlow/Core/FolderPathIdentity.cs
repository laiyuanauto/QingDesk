namespace GestureFlow.Core;

/// <summary>Compare filesystem locations, never Explorer captions (different folders can share a name).</summary>
public static class FolderPathIdentity
{
    public static bool Matches(string folder, string? shellLocation)
    {
        var expected = Normalize(folder);
        var actual = Normalize(shellLocation);
        return expected is not null && actual is not null && string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase);
    }

    private static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        try
        {
            // Shell LocationURL escapes Chinese characters, spaces, # and %.
            // Do not unescape a plain filesystem path: literal %20 is a valid folder name.
            if (value.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            {
                if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || !uri.IsFile) return null;
                value = uri.LocalPath;
            }
            if (!Path.IsPathFullyQualified(value)) return null;
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or UriFormatException)
        {
            return null;
        }
    }
}
