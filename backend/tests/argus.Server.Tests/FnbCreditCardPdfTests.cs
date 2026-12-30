using System.Text;
using argus.Server.Imports;
using Xunit.Abstractions;

namespace argus.Server.Tests;

public sealed class FnbCreditCardPdfTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    [Fact]
    public void AprilLikeStatementParsesThirteenRowsAndPreservesSyntheticDetail()
    {
        ParsedStatement result = FnbCreditCardPdfParser.Parse(FnbCreditCardPdfFixture.BuildAprilLike(), null, null);

        Assert.Equal(StatementFormat.FnbCreditCardPdf, result.Format);
        Assert.Equal("fnb_credit_card_pdf", result.SourceType);
        Assert.Equal(13, result.Rows.Count);
        Assert.Equal(9, result.Rows.Count(row => row.AmountCents < 0));
        Assert.Equal(4, result.Rows.Count(row => row.AmountCents > 0));
        Assert.All(result.Rows, row =>
        {
            Assert.NotNull(row.TransactionDate);
            Assert.NotNull(row.AmountCents);
            Assert.Empty(row.ValidationCodes);
        });
        Assert.Null(result.ProposedStartDate);
        Assert.Null(result.ProposedEndDate);

        // The explicitly listed debit/credit cancellation pair stays as two
        // separate signed rows.
        var pair = result.Rows.Where(row => row.TransactionDate == new DateOnly(2026, 4, 7) &&
                                            row.Description.StartsWith("Synthetic Loan", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, pair.Count);
        Assert.Contains(pair, row => row.AmountCents == 500_000);
        Assert.Contains(pair, row => row.AmountCents == -500_000);

        // The supplementary foreign amount is not an extra or altered row.
        Assert.DoesNotContain(result.Rows, row => row.AmountCents == 585);
        Assert.Single(result.Rows, row => row.AmountCents == -10_089);
        Assert.DoesNotContain(result.Rows, row => row.Description.Contains("Foreign", StringComparison.OrdinalIgnoreCase));

        // Card totals, opening/closing balance and scheduled debit rows are
        // not transactions.
        Assert.DoesNotContain(result.Rows, row => row.Description.Contains("Card Total", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(result.Rows, row => row.Description.Contains("Balance", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(result.Rows, row => row.Description.Contains("Debited", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(5, result.Rows.Count(row => row.Warnings.Contains(ValidationCodes.DescriptionUnavailable)));
    }

    [Fact]
    public void AprilLikeStatementDoesNotExposeCardOrAccountMetadata()
    {
        ParsedStatement result = FnbCreditCardPdfParser.Parse(FnbCreditCardPdfFixture.BuildAprilLike(), null, null);
        StringBuilder visible = new();
        foreach (ParsedStatementRow row in result.Rows)
        {
            visible.Append(row.Description).Append('|');
            foreach (KeyValuePair<string, string?> value in row.RawValues)
            {
                visible.Append(value.Key).Append('=').Append(value.Value).Append('|');
            }
        }

        string text = visible.ToString();
        Assert.DoesNotContain("4000 0000", text, StringComparison.Ordinal);
        Assert.DoesNotContain("00**", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Synthetic Holder", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Statement No", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Opening Balance 50", text, StringComparison.Ordinal);
        foreach (ParsedStatementRow row in result.Rows)
        {
            Assert.Equal(["date", "description", "amount", "flow_column"], row.RawValues.Keys.ToArray());
        }
    }

    [Fact]
    public void MayLikeStatementIncludesAprilSixthRowAndFlagsOnlyTheEarlierDate()
    {
        ParsedStatement result = FnbCreditCardPdfParser.Parse(
            FnbCreditCardPdfFixture.BuildMayLike(),
            new DateOnly(2026, 4, 7),
            new DateOnly(2026, 5, 7));

        Assert.Equal(29, result.Rows.Count);
        Assert.Equal(28, result.Rows.Count(row => row.AmountCents < 0));
        Assert.Equal(1, result.Rows.Count(row => row.AmountCents > 0));

        var earlier = Assert.Single(result.Rows, row => row.TransactionDate == new DateOnly(2026, 4, 6));
        Assert.Equal(-1_990, earlier.AmountCents);
        Assert.Contains(ValidationCodes.DateBeforeCoverage, earlier.Warnings);
        Assert.Empty(earlier.ValidationCodes);
        Assert.Equal(1, result.Rows.Count(row => row.Warnings.Contains(ValidationCodes.DateBeforeCoverage)));
        Assert.Single(result.Rows, row => row.Warnings.Contains(ValidationCodes.DescriptionUnavailable));
        Assert.All(result.Rows, row => Assert.Empty(row.ValidationCodes));

        ParsedStatement normalized = FnbCreditCardPdfParser.Parse(FnbCreditCardPdfFixture.BuildMayLike(), null, null);
        Assert.Equal(new DateOnly(2026, 4, 6), normalized.Rows.Single(row => row.AmountCents == -1_990).TransactionDate);
        Assert.DoesNotContain(normalized.Rows, row => row.Warnings.Contains(ValidationCodes.DateBeforeCoverage));
    }

    [Fact]
    public void DateAfterConfirmedCoverageEndRemainsValidationError()
    {
        ParsedStatement result = FnbCreditCardPdfParser.Parse(
            FnbCreditCardPdfFixture.BuildMayLike(),
            new DateOnly(2026, 4, 7),
            new DateOnly(2026, 5, 6));

        var late = Assert.Single(result.Rows, row => row.TransactionDate == new DateOnly(2026, 5, 7));
        Assert.Contains(ValidationCodes.DateOutsidePeriod, late.ValidationCodes);
        Assert.Equal(1, result.Rows.Count(row => row.ValidationCodes.Contains(ValidationCodes.DateOutsidePeriod)));
    }

    [Fact]
    public void TransactionYearResolvesFromThePrintedStatementDate()
    {
        var spec = new FnbCreditCardPdfFixture.FnbCardStatementSpec(
            new DateOnly(2027, 1, 7),
            new DateOnly(2027, 2, 1),
            100_000,
            [new FnbCreditCardPdfFixture.FnbCardGroupSpec("4000 00** **** 0001",
            [
                new FnbCreditCardPdfFixture.FnbCardRowSpec("15 Dec", "Synthetic Old", null, -1_000),
                new FnbCreditCardPdfFixture.FnbCardRowSpec("02 Jan", "Synthetic New", null, -2_000),
            ])],
            [new FnbCreditCardPdfFixture.FnbCardRowSpec("05 Jan", "Synthetic Account", null, -500)]);

        ParsedStatement result = FnbCreditCardPdfParser.Parse(FnbCreditCardPdfFixture.Build(spec), null, null);

        Assert.Equal(new DateOnly(2026, 12, 15), result.Rows.Single(row => row.AmountCents == -1_000).TransactionDate);
        Assert.Equal(new DateOnly(2027, 1, 2), result.Rows.Single(row => row.AmountCents == -2_000).TransactionDate);
        Assert.Equal(new DateOnly(2027, 1, 5), result.Rows.Single(row => row.AmountCents == -500).TransactionDate);
    }

    [Fact]
    public void SameMonthLaterDayIsRefusedRatherThanGuessingTheYear()
    {
        var spec = new FnbCreditCardPdfFixture.FnbCardStatementSpec(
            new DateOnly(2026, 5, 7),
            new DateOnly(2026, 6, 1),
            100_000,
            [new FnbCreditCardPdfFixture.FnbCardGroupSpec("4000 00** **** 0001",
            [
                new FnbCreditCardPdfFixture.FnbCardRowSpec("08 May", "Synthetic Same Month", null, -1_000),
            ])],
            []);

        var exception = Assert.Throws<StatementRejectedException>(() =>
            FnbCreditCardPdfParser.Parse(FnbCreditCardPdfFixture.Build(spec), null, null));

        Assert.Equal(ParserReasons.UnsupportedLayout, exception.Reason);
    }

    [Fact]
    public void MonthAfterStatementMonthStillResolvesToPreviousYearCrossYear()
    {
        var spec = new FnbCreditCardPdfFixture.FnbCardStatementSpec(
            new DateOnly(2026, 1, 7),
            new DateOnly(2026, 2, 1),
            100_000,
            [new FnbCreditCardPdfFixture.FnbCardGroupSpec("4000 00** **** 0001",
            [
                new FnbCreditCardPdfFixture.FnbCardRowSpec("15 Dec", "Synthetic Old", null, -1_000),
                new FnbCreditCardPdfFixture.FnbCardRowSpec("02 Jan", "Synthetic New", null, -2_000),
            ])],
            []);

        ParsedStatement result = FnbCreditCardPdfParser.Parse(FnbCreditCardPdfFixture.Build(spec), null, null);

        Assert.Equal(new DateOnly(2025, 12, 15), result.Rows.Single(row => row.AmountCents == -1_000).TransactionDate);
        Assert.Equal(new DateOnly(2026, 1, 2), result.Rows.Single(row => row.AmountCents == -2_000).TransactionDate);
    }

    [Theory]
    [InlineData("budget-summary", ParserReasons.BudgetFacilityUnsupported)]
    [InlineData("budget-row", ParserReasons.BudgetFacilityUnsupported)]
    [InlineData("missing-page", ParserReasons.UnsupportedLayout)]
    [InlineData("missing-transactions", ParserReasons.UnsupportedLayout)]
    [InlineData("bad-card-total", ParserReasons.UnsupportedLayout)]
    [InlineData("bad-closing", ParserReasons.UnsupportedLayout)]
    [InlineData("bad-date", ParserReasons.UnsupportedLayout)]
    [InlineData("bad-amount", ParserReasons.UnsupportedLayout)]
    [InlineData("bad-page-marker", ParserReasons.UnsupportedLayout)]
    public void InvalidOrUnsupportedCardLayoutsAreRefused(string variant, string expectedReason)
    {
        var exception = Assert.Throws<StatementRejectedException>(() =>
            FnbCreditCardPdfParser.Parse(FnbCreditCardPdfFixture.BuildAprilLike(variant), null, null));

        Assert.Equal(expectedReason, exception.Reason);
    }

    [Fact]
    public void RightMarginReferenceGlyphsAndCompactPageMarkerKeepAllRows()
    {
        ParsedStatement result = FnbCreditCardPdfParser.Parse(FnbCreditCardPdfFixture.BuildAprilLike("right-margin"), null, null);

        Assert.Equal(StatementFormat.FnbCreditCardPdf, result.Format);
        Assert.Equal(13, result.Rows.Count);
        Assert.Equal(9, result.Rows.Count(row => row.AmountCents < 0));
        Assert.Equal(4, result.Rows.Count(row => row.AmountCents > 0));
        Assert.Empty(result.Rows.SelectMany(row => row.ValidationCodes));
        Assert.DoesNotContain(result.Rows, row => row.Description.Contains('C') || row.Description.Contains("FS"));
    }

    [Fact]
    public void OtherStatementLayoutsAreRefused()
    {
        var exception = Assert.Throws<StatementRejectedException>(() =>
            FnbCreditCardPdfParser.Parse(StatementFixtureBuilder.BuildHandAuthoredSmallPdf(), null, null));

        Assert.Equal(ParserReasons.UnsupportedLayout, exception.Reason);
    }

    [Fact]
    public void NonEmptyUserPasswordDocumentIsRejectedAsEncrypted()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Statements", "encrypted-user-password.pdf");
        Assert.True(File.Exists(path), $"missing fixture {path}");

        var exception = Assert.Throws<StatementRejectedException>(() =>
            FnbCreditCardPdfParser.Parse(File.ReadAllBytes(path), null, null));

        Assert.Equal(ParserReasons.EncryptedPdf, exception.Reason);
    }

    [Fact]
    public void ImageOnlyTwoPageDocumentRequiresTextPdf()
    {
        MinimalPdfBuilder pdf = new();
        pdf.AddPage([], 1, 100, 100);
        pdf.AddPage([], 1, 100, 100);

        var exception = Assert.Throws<StatementRejectedException>(() =>
            FnbCreditCardPdfParser.Parse(pdf.Build(), null, null));

        Assert.Equal(ParserReasons.TextPdfRequired, exception.Reason);
    }

    [Fact]
    public async Task AprilLikeStatementParsesThroughPublishedChild()
    {
        using PdfParserRunner runner = new(timeout: TimeSpan.FromSeconds(30));

        ParsedStatement result = await runner.ParseAsync(
            FnbCreditCardPdfFixture.BuildAprilLike(),
            new PdfChildRequestOptions(null, null, null, 30_000, "fnb_credit_card_pdf"));

        Assert.Equal(13, result.Rows.Count);
        Assert.Equal(StatementFormat.FnbCreditCardPdf, result.Format);
    }

    // Opt-in private evidence. The folder is never part of CI; only aggregate
    // counts and invariants are checked and nothing private is printed.
    [Fact]
    public void PrivateSamplesParseWhenFolderIsProvided()
    {
        string? folder = Environment.GetEnvironmentVariable("ARGUS_PRIVATE_FNB_CARD_PDF_DIR");
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            _output.WriteLine("NOT RUN: private credit-card specimens folder is not available (ARGUS_PRIVATE_FNB_CARD_PDF_DIR).");
            return;
        }

        int parsed = 0;
        bool sawAprilLike = false;
        bool sawMayLike = false;
        foreach (string path in Directory.GetFiles(folder, "*.pdf"))
        {
            try
            {
                ParsedStatement result = FnbCreditCardPdfParser.Parse(File.ReadAllBytes(path), null, null);
                parsed++;
                Assert.All(result.Rows, row =>
                {
                    Assert.NotNull(row.TransactionDate);
                    Assert.NotNull(row.AmountCents);
                    Assert.Empty(row.ValidationCodes);
                });
                if (result.Rows.Count == 13)
                {
                    sawAprilLike = true;
                    Assert.Equal(9, result.Rows.Count(row => row.AmountCents < 0));
                    Assert.Equal(4, result.Rows.Count(row => row.AmountCents > 0));
                }
                else if (result.Rows.Count == 29)
                {
                    sawMayLike = true;
                    Assert.Equal(28, result.Rows.Count(row => row.AmountCents < 0));
                    Assert.Equal(1, result.Rows.Count(row => row.AmountCents > 0));
                }
                else
                {
                    Assert.Fail("a private credit-card statement produced an unexpected row count");
                }
            }
            catch (StatementRejectedException)
            {
                // The folder may include other statement layouts.
            }
        }

        Assert.True(sawAprilLike, "expected the 13-row private credit-card specimen");
        Assert.True(sawMayLike, "expected the 29-row private credit-card specimen");
        Assert.True(parsed >= 2, "expected at least the two supported private credit-card statements");
        _output.WriteLine("PASS: private credit-card aggregate checks passed for the 13-row and 29-row specimens; per-specimen date/amount sequence comparison NOT RUN (no authorized expected sequences supplied).");
    }
}
