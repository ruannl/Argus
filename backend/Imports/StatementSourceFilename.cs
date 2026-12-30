using System.Text;

namespace argus.Server.Imports;

/// <summary>
/// Keeps only a bounded basename for optional display in import history. The
/// browser never exposes the on-disk folder, and any path supplied by another
/// client is stripped before the value can be stored.
/// </summary>
public static class StatementSourceFilename
{
    public static bool TryNormalize(string? input, out string? filename)
    {
        filename = null;
        if (string.IsNullOrWhiteSpace(input))
        {
            return true;
        }

        string trimmed = input.Trim();
        int separator = Math.Max(trimmed.LastIndexOf('/'), trimmed.LastIndexOf('\\'));
        string candidate = (separator >= 0 ? trimmed[(separator + 1)..] : trimmed).Trim();
        if (candidate.Length == 0 || candidate is "." or "..")
        {
            return false;
        }

        int runes = 0;
        foreach (Rune rune in candidate.EnumerateRunes())
        {
            if (Rune.IsControl(rune))
            {
                return false;
            }
            runes++;
            if (runes > ImportLimits.MaxSourceFilenameScalars)
            {
                return false;
            }
        }

        filename = candidate;
        return true;
    }
}
