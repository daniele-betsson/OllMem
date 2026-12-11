using System.Text;

namespace OllMem.Core.Skills;

/// <summary>
/// A small line diff (longest common subsequence) for showing a person what a
/// compiled skill would change before they accept it. Skills are a few hundred
/// lines at most, so the quadratic table is cheap.
/// </summary>
public static class LineDiff
{
    /// <summary>
    /// Unified-style lines: "+ " added, "- " removed, "  " unchanged context,
    /// with runs of unchanged lines beyond <paramref name="context"/> folded
    /// into "  ..." lines. Empty when the texts are the same.
    /// </summary>
    public static string Render(string? before, string after, int context = 2)
    {
        var a = Lines(before);
        var b = Lines(after);

        var lcs = new int[a.Length + 1, b.Length + 1];
        for (var i = a.Length - 1; i >= 0; i--)
        {
            for (var j = b.Length - 1; j >= 0; j--)
                lcs[i, j] = a[i] == b[j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
        }

        var ops = new List<(char Op, string Line)>();
        int x = 0, y = 0;
        while (x < a.Length || y < b.Length)
        {
            if (x < a.Length && y < b.Length && a[x] == b[y])
            {
                ops.Add((' ', a[x]));
                x++;
                y++;
            }
            else if (x < a.Length && (y == b.Length || lcs[x + 1, y] >= lcs[x, y + 1]))
            {
                // Removals before additions, so a changed line reads old then new.
                ops.Add(('-', a[x++]));
            }
            else
            {
                ops.Add(('+', b[y++]));
            }
        }

        if (ops.All(o => o.Op == ' '))
            return "";

        // Keep unchanged lines only near a change.
        var keep = new bool[ops.Count];
        for (var i = 0; i < ops.Count; i++)
        {
            if (ops[i].Op == ' ')
                continue;
            for (var k = Math.Max(0, i - context); k <= Math.Min(ops.Count - 1, i + context); k++)
                keep[k] = true;
        }

        var sb = new StringBuilder();
        var folded = false;
        for (var i = 0; i < ops.Count; i++)
        {
            if (!keep[i])
            {
                if (!folded)
                    sb.Append("  ...\n");
                folded = true;
                continue;
            }

            folded = false;
            sb.Append(ops[i].Op).Append(' ').Append(ops[i].Line).Append('\n');
        }

        return sb.ToString();
    }

    private static string[] Lines(string? text) =>
        string.IsNullOrEmpty(text) ? [] : text.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');
}
