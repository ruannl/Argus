using System.Text.RegularExpressions;

namespace argus.Server.Finance;

/// <summary>
/// Builds the generic merchant key used for history-based suggestions. It is
/// deliberately bank-agnostic: split on non-alphanumerics, drop numeric
/// fragments, month names and common transaction-framing words, then keep the
/// first two significant words. Keep this in lockstep with
/// <c>argus_merchant_key</c> in the latest migration and the frontend
/// same-review helper.
/// </summary>
public static partial class MerchantKey
{
    private static readonly HashSet<string> _months =
    [
        "jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec",
    ];

    /// <summary>
    /// Common statement framing words that do not identify a merchant. Customer
    /// specific or bank-specific terms are added separately as excluded
    /// keywords in Settings.
    /// </summary>
    public static readonly IReadOnlySet<string> GenericTokens = new HashSet<string>(StringComparer.Ordinal)
    {
        "account", "adjustment", "adjustments", "app", "atm", "balance", "bank",
        "card", "cash", "charge", "charges", "cheque", "cr", "credit", "credits",
        "debit", "debits", "deposit", "deposits", "dr", "eft", "electronic",
        "fee", "fees", "fixed", "for", "from", "fuel", "immediate", "instalment",
        "instalments", "instant", "interest", "internal", "into", "int",
        "merchant", "mobile", "monthly", "on", "online", "order", "overdraft",
        "payment", "payments", "pos", "purchase", "purchases", "rebate", "ref",
        "reference", "retail", "reversal", "savings", "scheduled", "service",
        "services", "shop", "statement", "store", "the", "to", "transfer",
        "transfers", "unpaid", "vat", "via", "with", "withdrawal", "withdrawals",
    };

    public static string? FromDescription(string? normalizedDescription, IReadOnlySet<string>? excludedTokens = null)
    {
        if (string.IsNullOrWhiteSpace(normalizedDescription))
        {
            return null;
        }

        var tokens = new List<string>(2);
        foreach (string token in Separator().Split(normalizedDescription.ToLowerInvariant()))
        {
            if (token.Length <= 1 ||
                token.All(IsAsciiDigit) ||
                _months.Contains(token) ||
                GenericTokens.Contains(token))
            {
                continue;
            }

            tokens.Add(token);
            if (tokens.Count == 2)
            {
                break;
            }
        }

        if (excludedTokens is not null && excludedTokens.Count > 0)
        {
            tokens.RemoveAll(token => excludedTokens.Contains(token));
        }

        return tokens.Count == 0 ? null : string.Join(' ', tokens);
    }

    /// <summary>
    /// Applies customer-configured excluded keywords to an already persisted
    /// two-token merchant key without changing its historical meaning.
    /// </summary>
    public static string? FilterStoredKey(string? merchantKey, IReadOnlySet<string>? excludedTokens)
    {
        if (string.IsNullOrWhiteSpace(merchantKey))
        {
            return null;
        }

        if (excludedTokens is null || excludedTokens.Count == 0)
        {
            return merchantKey;
        }

        string[] tokens = merchantKey.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(token => !excludedTokens.Contains(token))
            .ToArray();

        return tokens.Length == 0 ? null : string.Join(' ', tokens);
    }

    /// <summary>
    /// First token from a merchant key, used for the similar-merchant family
    /// fallback. Callers still apply their minimum length rule.
    /// </summary>
    public static string? PrimaryToken(string? normalizedDescription, IReadOnlySet<string>? excludedTokens = null)
    {
        string? key = FromDescription(normalizedDescription, excludedTokens);

        return FirstToken(key);
    }

    public static string? FirstToken(string? key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return null;
        }

        int separator = key.IndexOf(' ');
        return separator < 0 ? key : key[..separator];
    }

    private static bool IsAsciiDigit(char value) => value is >= '0' and <= '9';

    [GeneratedRegex("[^a-z0-9]+", RegexOptions.CultureInvariant)]
    private static partial Regex Separator();
}
