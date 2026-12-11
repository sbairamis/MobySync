using System.Text.RegularExpressions;

namespace MobySync.Helpers;

/// <summary>
/// Cleans values that come from a request before they are written to the log.
/// </summary>
public static class LogSanitizer
{
    // Control characters (line breaks included), invisible format characters such as text-direction overrides,
    // and the Unicode line and paragraph separators
    private const string UnsafeCharacters = @"[\p{Cc}\p{Cf}\p{Zl}\p{Zp}]";

    /// <summary>
    /// Removes characters that could start a fake log entry or disguise the one the value is written into.
    /// </summary>
    public static string Clean(string? value) =>
        string.IsNullOrEmpty(value) ? string.Empty : Regex.Replace(value, UnsafeCharacters, string.Empty);
}
