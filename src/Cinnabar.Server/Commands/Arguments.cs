using System.Globalization;
using Cinnabar.Storage;

namespace Cinnabar.Server.Commands;

/// <summary>
/// Argument parsing helpers. Failures throw <see cref="StorageException"/>, which the
/// dispatcher turns into the matching Redis error reply.
/// </summary>
internal static class Arguments
{
    public const string NotAnInteger = "ERR value is not an integer or out of range";
    public const string SyntaxError = "ERR syntax error";

    /// <summary>Case-insensitive comparison for option keywords such as <c>EX</c> or <c>COUNT</c>.</summary>
    public static bool Is(string argument, string keyword) =>
        string.Equals(argument, keyword, StringComparison.OrdinalIgnoreCase);

    /// <summary>Parses an integer as strictly as Redis (no <c>+</c>, leading zeros or <c>-0</c>).</summary>
    public static long ParseLong(string text) =>
        IntegerText.TryParse(text, out long value) ? value : throw new StorageException(NotAnInteger);

    public static int ParseInt(string text)
    {
        long value = ParseLong(text);
        return value is >= int.MinValue and <= int.MaxValue ? (int)value : throw new StorageException(NotAnInteger);
    }

    /// <summary>
    /// Parses a stream read COUNT (XREAD, XREADGROUP): like Redis, zero or a negative count
    /// means no limit.
    /// </summary>
    public static int? ParseReadCount(string text)
    {
        long value = ParseLong(text);
        return value <= 0 ? null : (int)Math.Min(value, int.MaxValue);
    }

    /// <summary>
    /// The longest wait a timer supports (about 49.7 days). Longer timeouts block forever, which
    /// is indistinguishable in practice and avoids CancelAfter throwing.
    /// </summary>
    private const double MaxTimeoutMilliseconds = uint.MaxValue - 1;

    /// <summary>Parses a non-negative count (LPOP count, XRANGE COUNT, ...).</summary>
    public static int ParseCount(string text)
    {
        int value = ParseInt(text);
        return value >= 0 ? value : throw new StorageException("ERR value is out of range, must be positive");
    }

    /// <summary>Parses a blocking timeout in seconds; decimals are allowed (BLPOP).</summary>
    public static TimeSpan? ParseTimeoutSeconds(string text)
    {
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) ||
            double.IsNaN(seconds) || double.IsInfinity(seconds))
        {
            throw new StorageException("ERR timeout is not a float or out of range");
        }

        if (seconds < 0)
        {
            throw new StorageException("ERR timeout is negative");
        }

        // Like Redis, a timeout whose milliseconds don't fit a 64-bit integer is an error rather
        // than "forever".
        if (seconds * 1000 >= long.MaxValue)
        {
            throw new StorageException("ERR timeout is out of range");
        }

        // 0 means "block forever". Like Redis, the timeout is whole milliseconds, so a positive
        // timeout under 1 ms also means forever.
        double ms = Math.Floor(seconds * 1000);
        return ms == 0 || ms > MaxTimeoutMilliseconds ? null : TimeSpan.FromMilliseconds(ms);
    }

    /// <summary>Parses a blocking timeout in milliseconds (XREAD BLOCK, WAIT).</summary>
    public static TimeSpan? ParseTimeoutMilliseconds(string text)
    {
        if (!IntegerText.TryParse(text, out long ms))
        {
            throw new StorageException("ERR timeout is not an integer or out of range");
        }

        if (ms < 0)
        {
            throw new StorageException("ERR timeout is negative");
        }

        return ms == 0 || ms > MaxTimeoutMilliseconds ? null : TimeSpan.FromMilliseconds(ms);
    }

    /// <summary>Formats a number for the wire.</summary>
    public static string Format(long value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>Formats a floating-point number (a score) for the wire.</summary>
    public static string Format(double value) => DoubleText.Format(value);

    public const string NotAFloat = "ERR value is not a valid float";

    /// <summary>Parses a float such as a score or an increment; <c>inf</c> is allowed, NaN is not.</summary>
    public static double ParseDouble(string text) =>
        DoubleText.TryParse(text, out double value) ? value : throw new StorageException(NotAFloat);

    /// <summary>Parses a score-range end: <c>1.5</c>, <c>(1.5</c>, <c>-inf</c>, <c>+inf</c>.</summary>
    public static ScoreBound ParseScoreBound(string text) =>
        ScoreBound.TryParse(text, out ScoreBound bound) ? bound : throw new StorageException("ERR min or max is not a float");

    /// <summary>Parses a lexicographic range end: <c>[a</c>, <c>(a</c>, <c>-</c>, <c>+</c>.</summary>
    public static LexBound ParseLexBound(string text) =>
        LexBound.TryParse(text, out LexBound bound) ? bound : throw new StorageException("ERR min or max not valid string range item");

    /// <summary>Parses a SCAN cursor (an unsigned 64-bit integer).</summary>
    public static ulong ParseCursor(string text) =>
        ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out ulong cursor)
            ? cursor
            : throw new StorageException("ERR invalid cursor");

    /// <summary>
    /// Reads <c>name value</c> pairs from <paramref name="start"/> to the end of the arguments.
    /// The caller has checked that the count is even.
    /// </summary>
    public static List<KeyValuePair<string, string>> Pairs(Command command, int start)
    {
        var pairs = new List<KeyValuePair<string, string>>((command.Count - start) / 2);
        for (int i = start; i + 1 < command.Count; i += 2)
        {
            pairs.Add(new KeyValuePair<string, string>(command[i], command[i + 1]));
        }

        return pairs;
    }

    /// <summary>The error for a command whose argument count has the wrong shape.</summary>
    public static StorageException WrongArity(Command command) =>
        new($"ERR wrong number of arguments for '{command.Name.ToLowerInvariant()}' command");
}
