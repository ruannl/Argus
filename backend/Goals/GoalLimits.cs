namespace argus.Server.Goals;

/// <summary>
/// Frozen transport and storage bounds for customer-confirmed savings goals.
/// They are shared by validation, tests and documentation; changing one here
/// changes every consumer together.
/// </summary>
public static class GoalLimits
{
    /// <summary>Fixed active/archived page size; the cursor is a validated locator.</summary>
    public const int ListPageSize = 25;

    /// <summary>Actual-read cap for every goal request body.</summary>
    public const int BodyBytes = 16 * 1024;

    /// <summary>Same display-name policy as the rest of the finance workspace.</summary>
    public const int MaxNameRunes = 80;

    /// <summary>
    /// R9,999,999,999,999,999.99 in cents, exactly the numeric(18,2) field
    /// maximum. Derived planned progress may exceed this per-field bound.
    /// </summary>
    public const long MaxAmountCents = 999_999_999_999_999_999;
}
