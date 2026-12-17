namespace ModHostingMcp.Adapters.ModDb;

/// <summary>A line diff of two texts, shaped like the Nexus Mods description diff.</summary>
public static class TextDiff
{
    /// <summary>The result: whether the texts match, how many lines each side has alone, and the changed lines.</summary>
    public sealed record Result(bool Equivalent, int LinesRemoved, int LinesAdded, IReadOnlyList<string> Lines, bool Truncated);

    /// <summary>
    /// Compares two lists of lines with a longest common subsequence and lists the changes as "- " and "+ " lines,
    /// in order, at most <paramref name="maxLines"/> of them.
    /// </summary>
    public static Result Lines(IReadOnlyList<string> before, IReadOnlyList<string> after, int maxLines = 200)
    {
        var n = before.Count;
        var m = after.Count;
        var lcs = new int[n + 1, m + 1];
        for (var i = n - 1; i >= 0; i--)
        {
            for (var j = m - 1; j >= 0; j--)
            {
                lcs[i, j] = string.Equals(before[i], after[j], StringComparison.Ordinal)
                    ? lcs[i + 1, j + 1] + 1
                    : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
            }
        }

        var lines = new List<string>();
        int removed = 0, added = 0, x = 0, y = 0;
        while (x < n || y < m)
        {
            if (x < n && y < m && string.Equals(before[x], after[y], StringComparison.Ordinal))
            {
                x++;
                y++;
            }
            else if (y < m && (x == n || lcs[x, y + 1] >= lcs[x + 1, y]))
            {
                lines.Add("+ " + after[y++]);
                added++;
            }
            else
            {
                lines.Add("- " + before[x++]);
                removed++;
            }
        }

        var truncated = lines.Count > maxLines;
        return new Result(removed == 0 && added == 0, removed, added, truncated ? lines.Take(maxLines).ToList() : lines, truncated);
    }
}
