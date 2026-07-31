using System.Text;

namespace BinlogMcp.Indexing;

/// <summary>
/// A message row that matched a search, carrying only what a caller needs to render it.
/// </summary>
/// <param name="Index">Row index of the message.</param>
/// <param name="Text">The formatted message text.</param>
/// <param name="Scope">Packed scope handle of the owning scope.</param>
/// <param name="Ticks">Timestamp of the message.</param>
public readonly record struct MessageMatch(long Index, string Text, int Scope, long Ticks);

/// <summary>
/// Full-text search over the index's string table and message columns.
/// </summary>
/// <remarks>
/// <para>
/// Search runs in two passes. The first marks, for every interned string, whether it matches the
/// query - a parallel scan over the string table that never allocates. The second scans the message
/// format-id and argument columns testing that bit vector, which is pure integer work.
/// </para>
/// <para>
/// This matters because the alternative - formatting all 67 million messages and running
/// <c>string.Contains</c> on each - is what made the tree-based implementation unusable. Here the
/// expensive text work is proportional to the ~3 million <em>distinct</em> strings rather than to the
/// number of message rows, and only matched rows are ever formatted.
/// </para>
/// </remarks>
public static class BinlogSearch
{
    /// <summary>Builds a bit vector marking which interned strings contain <paramref name="query"/>.</summary>
    /// <remarks>
    /// Comparison happens on the packed UTF-8 bytes so no string objects are created during the scan.
    /// ASCII queries - which covers essentially all real searches - use a case-folded byte compare;
    /// anything else falls back to decoding only the candidate strings.
    /// </remarks>
    public static bool[] MatchStrings(BinlogIndex index, string query, bool ignoreCase = true)
    {
        var count = (int)index.StringCount;
        var matches = new bool[count];
        if (count == 0 || string.IsNullOrEmpty(query))
            return matches;

        var isAscii = Ascii.IsValid(query);
        var needle = Encoding.UTF8.GetBytes(query);

        if (isAscii && ignoreCase)
            AsciiFold(needle);

        Parallel.For(0, count, i =>
        {
            var haystack = index.GetUtf8(i);
            if (haystack.Length < needle.Length)
                return;

            matches[i] = isAscii
                ? ContainsAscii(haystack, needle, ignoreCase)
                : Decode(index, i).Contains(query, ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        });

        return matches;
    }

    /// <summary>
    /// Enumerates messages whose format string or any argument matches <paramref name="stringMatches"/>,
    /// stopping once <paramref name="limit"/> rows have been produced.
    /// </summary>
    /// <param name="index">Index to search.</param>
    /// <param name="stringMatches">Bit vector produced by <see cref="MatchStrings"/>.</param>
    /// <param name="limit">Maximum number of rows to return.</param>
    /// <param name="totalMatches">Receives the total number of matching rows, which may exceed the limit.</param>
    /// <param name="countAll">
    /// When true the scan continues past the limit to produce an exact total; when false it stops early
    /// and <paramref name="totalMatches"/> is a lower bound.
    /// </param>
    public static List<MessageMatch> FindMessages(
        BinlogIndex index,
        bool[] stringMatches,
        int limit,
        out long totalMatches,
        bool countAll = true)
    {
        var results = new List<MessageMatch>(Math.Min(limit, 1024));
        var total = 0L;
        var messageCount = index.MessageCount;

        for (long i = 0; i < messageCount; i++)
        {
            if (!IsMatch(index, stringMatches, i))
                continue;

            total++;
            if (results.Count < limit)
            {
                results.Add(new MessageMatch(
                    i,
                    index.FormatMessage(i) ?? string.Empty,
                    index.MessageScopes[i],
                    index.MessageTimestamps[i]));
            }
            else if (!countAll)
            {
                break;
            }
        }

        totalMatches = total;
        return results;
    }

    /// <summary>Tests whether a single message row matches the given string bit vector.</summary>
    public static bool IsMatch(BinlogIndex index, bool[] stringMatches, long messageIndex)
    {
        var formatId = index.MessageFormatIds[messageIndex];
        if ((uint)formatId < (uint)stringMatches.Length && stringMatches[formatId])
            return true;

        var start = index.MessageArgOffsets[messageIndex];
        var end = index.MessageArgOffsets[messageIndex + 1];

        for (var argument = start; argument < end; argument++)
        {
            var id = index.MessageArgs[argument];
            if ((uint)id < (uint)stringMatches.Length && stringMatches[id])
                return true;
        }

        return false;
    }

    private static string Decode(BinlogIndex index, int stringId) => index.GetString(stringId) ?? string.Empty;

    private static void AsciiFold(Span<byte> value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] is >= (byte)'A' and <= (byte)'Z')
                value[i] += 32;
        }
    }

    private static bool ContainsAscii(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle, bool ignoreCase)
    {
        if (needle.IsEmpty)
            return true;

        if (!ignoreCase)
            return haystack.IndexOf(needle) >= 0;

        var first = needle[0];
        var limit = haystack.Length - needle.Length;

        for (var i = 0; i <= limit; i++)
        {
            if (Fold(haystack[i]) != first)
                continue;

            var matched = true;
            for (var j = 1; j < needle.Length; j++)
            {
                if (Fold(haystack[i + j]) != needle[j])
                {
                    matched = false;
                    break;
                }
            }

            if (matched)
                return true;
        }

        return false;
    }

    private static byte Fold(byte value) => value is >= (byte)'A' and <= (byte)'Z' ? (byte)(value + 32) : value;
}
