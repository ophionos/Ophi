namespace Ophi.Infrastructure.Formatting;

/// <summary>Cuts text to a column's or an API's length limit without splitting a surrogate pair.</summary>
public static class TextTruncator
{
    public const string Ellipsis = "\u2026";

    /// <param name="suffix">Appended when the value is cut, and counted within <paramref name="maxLength"/>.</param>
    public static string Truncate(string value, int maxLength, string suffix = Ellipsis)
    {
        if (value.Length <= maxLength)
            return value;

        var end = maxLength - suffix.Length;
        if (char.IsHighSurrogate(value[end - 1]))
            end--;
        return value[..end] + suffix;
    }
}
