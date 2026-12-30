using argus.Server.Finance;

namespace argus.Server.Tests;

public sealed class MerchantKeyTests
{
    [Fact]
    public void FromDescriptionSkipsBankFramingNumbersMonthsAndBudgetTokens()
    {
        Assert.Null(MerchantKey.FromDescription(null));
        Assert.Null(MerchantKey.FromDescription("   "));
        Assert.Null(MerchantKey.FromDescription("POS Purchase 10.00 2026 22 AUG"));
        Assert.Null(MerchantKey.FromDescription("CARD PAYMENT"));
        Assert.Equal("opencode", MerchantKey.FromDescription("POS Purchase 10.00 Opencode Monthly"));
        Assert.Equal("woolworths", MerchantKey.FromDescription("WOOLWORTHS 410586*6466 22 AUG"));
        Assert.Equal("woolworths sandton", MerchantKey.FromDescription("POS Purchase WOOLWORTHS SANDTON 12 MAR"));
        // Bank-specific prefixes are not built in; customers exclude them in Settings.
        Assert.Equal("magtape woolworths", MerchantKey.FromDescription("MAGTAPE WOOLWORTHS SANDTON"));
    }

    [Fact]
    public void FromDescriptionAppliesCustomerExclusionsToTheBuiltKey()
    {
        HashSet<string> magtape = new(StringComparer.Ordinal) { "magtape" };
        Assert.Equal("woolworths", MerchantKey.FromDescription("MAGTAPE WOOLWORTHS SANDTON", magtape));
        Assert.Null(MerchantKey.FromDescription("MAGTAPE 123", magtape));
        Assert.Equal("opencode", MerchantKey.FromDescription("POS Purchase 10.00 Opencode", magtape));

        HashSet<string> both = new(StringComparer.Ordinal) { "magtape", "woolworths" };
        Assert.Null(MerchantKey.FromDescription("MAGTAPE WOOLWORTHS SANDTON", both));
    }

    [Fact]
    public void FilterStoredKeyRemovesExcludedTokensWithoutChangingOrder()
    {
        HashSet<string> excluded = new(StringComparer.Ordinal) { "magtape" };
        Assert.Equal("magtape woolworths", MerchantKey.FilterStoredKey("magtape woolworths", null));
        Assert.Equal("magtape woolworths", MerchantKey.FilterStoredKey("magtape woolworths", new HashSet<string>()));
        Assert.Equal("woolworths", MerchantKey.FilterStoredKey("magtape woolworths", excluded));
        Assert.Equal("woolworths", MerchantKey.FilterStoredKey("woolworths magtape", excluded));
        Assert.Null(MerchantKey.FilterStoredKey("magtape", excluded));
        Assert.Null(MerchantKey.FilterStoredKey(null, excluded));
        Assert.Null(MerchantKey.FilterStoredKey("  ", excluded));
    }

    [Fact]
    public void PrimaryTokenReturnsFirstRemainingSubstantiveToken()
    {
        Assert.Equal("opencode", MerchantKey.PrimaryToken("POS Purchase 10.00 Opencode Monthly"));
        Assert.Null(MerchantKey.PrimaryToken("POS Purchase 10.00"));
        Assert.Equal("woolworths", MerchantKey.PrimaryToken("MAGTAPE WOOLWORTHS SANDTON", new HashSet<string> { "magtape" }));
        Assert.Null(MerchantKey.PrimaryToken("MAGTAPE WOOLWORTHS", new HashSet<string> { "magtape", "woolworths" }));
        Assert.Equal("woolworths", MerchantKey.FirstToken("woolworths sandton"));
        Assert.Equal("woolworths", MerchantKey.FirstToken("woolworths"));
        Assert.Null(MerchantKey.FirstToken(null));
        Assert.Null(MerchantKey.FirstToken(""));
    }

    [Fact]
    public void BuiltInTokensStayExactAndTrimmed()
    {
        Assert.Contains("pos", MerchantKey.GenericTokens);
        Assert.Contains("purchase", MerchantKey.GenericTokens);
        Assert.DoesNotContain("magtape", MerchantKey.GenericTokens);
        Assert.DoesNotContain("debicheck", MerchantKey.GenericTokens);
        Assert.DoesNotContain("woolworths", MerchantKey.GenericTokens);
    }
}
