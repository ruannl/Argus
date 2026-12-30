using System.Text;
using argus.Server.Imports;
using Xunit.Abstractions;

namespace argus.Server.Tests;

public sealed class FnbChequePdfTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    [Fact]
    public void DecemberLikeStatementParsesSeventySevenRowsAndPreservesSyntheticDetail()
    {
        ParsedStatement result = FnbChequePdfParser.Parse(FnbChequePdfFixture.BuildDecemberLike(), null, null);

        Assert.Equal(StatementFormat.FnbChequePdf, result.Format);
        Assert.Equal("fnb_cheque_pdf", result.SourceType);
        Assert.Equal(new DateOnly(2025, 12, 11), result.ProposedStartDate);
        Assert.Equal(new DateOnly(2026, 1, 10), result.ProposedEndDate);
        Assert.Equal(77, result.Rows.Count);
        Assert.Equal(5, result.Rows.Count(row => row.AmountCents > 0));
        Assert.Equal(72, result.Rows.Count(row => row.AmountCents < 0));
        Assert.All(result.Rows, row =>
        {
            Assert.NotNull(row.TransactionDate);
            Assert.NotNull(row.AmountCents);
            Assert.Empty(row.ValidationCodes);
            Assert.Equal(["date", "description", "amount"], row.RawValues.Keys.ToArray());
        });
        Assert.Contains(result.Rows, row => row.TransactionDate == new DateOnly(2025, 12, 12));
        Assert.Contains(result.Rows, row => row.TransactionDate == new DateOnly(2026, 1, 10));
        Assert.Equal(4, result.Rows.Count(row => row.Warnings.Contains(ValidationCodes.DescriptionUnavailable)));

        var cancellationPair = result.Rows
            .Where(row => row.AmountCents is 6_900 or -6_900)
            .ToList();
        Assert.Equal(2, cancellationPair.Count);
        Assert.Contains(cancellationPair, row => row.AmountCents == 6_900);
        Assert.Contains(cancellationPair, row => row.AmountCents == -6_900);

        var cardPurchase = Assert.Single(
            result.Rows,
            row => row.Warnings.Contains(ValidationCodes.DescriptionUnavailable) &&
                   row.Description.StartsWith("SYNTHCARD", StringComparison.Ordinal));
        Assert.Equal("SYNTHCARD 19 Dec", cardPurchase.Description);
        Assert.Equal(new DateOnly(2025, 12, 21), cardPurchase.TransactionDate);

        Assert.Equal(3, result.Rows.Count(row => row.Description == "No description"));
        Assert.DoesNotContain(result.Rows, row => row.Description.Contains("Closing Balance", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(result.Rows, row => row.Description.Contains("Turnover", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(result.Rows, row => row.Description.Contains("No. Credit", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(result.Rows, row => row.Description.Contains("No. Debit", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(result.Rows, row => row.AmountCents == 123_456_78);
    }

    [Fact]
    public void MayLikeStampedStatementParsesSeventyFiveRowsAndDoesNotExposeStamp()
    {
        ParsedStatement result = FnbChequePdfParser.Parse(FnbChequePdfFixture.BuildMayLike(), null, null);

        Assert.Equal(new DateOnly(2026, 4, 11), result.ProposedStartDate);
        Assert.Equal(new DateOnly(2026, 5, 11), result.ProposedEndDate);
        Assert.Equal(75, result.Rows.Count);
        Assert.Equal(12, result.Rows.Count(row => row.AmountCents > 0));
        Assert.Equal(63, result.Rows.Count(row => row.AmountCents < 0));
        Assert.Equal(4, result.Rows.Count(row => row.Warnings.Contains(ValidationCodes.DescriptionUnavailable)));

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
        Assert.DoesNotContain(FnbChequePdfFixture.AccountCanary, text, StringComparison.Ordinal);
        Assert.DoesNotContain(FnbChequePdfFixture.HolderCanary, text, StringComparison.Ordinal);
        Assert.DoesNotContain(FnbChequePdfFixture.AddressCanary, text, StringComparison.Ordinal);
        Assert.DoesNotContain(FnbChequePdfFixture.ReferenceCanary, text, StringComparison.Ordinal);
        Assert.DoesNotContain(FnbChequePdfFixture.FooterCanary, text, StringComparison.Ordinal);
        Assert.DoesNotContain("R999", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Verification Date", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("VODS", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void StampedAndUnstampedCopiesProduceTheSameTransactions()
    {
        ParsedStatement unstamped = FnbChequePdfParser.Parse(FnbChequePdfFixture.Build(FnbChequePdfFixture.MaySpec(stamped: false)), null, null);
        ParsedStatement stamped = FnbChequePdfParser.Parse(FnbChequePdfFixture.Build(FnbChequePdfFixture.MaySpec(stamped: true)), null, null);

        Assert.Equal(unstamped.ProposedStartDate, stamped.ProposedStartDate);
        Assert.Equal(unstamped.ProposedEndDate, stamped.ProposedEndDate);
        Assert.Equal(
            unstamped.Rows.Select(row => (row.TransactionDate, row.AmountCents, row.Description, row.NormalizedDescription, string.Join(',', row.ValidationCodes), string.Join(',', row.Warnings))),
            stamped.Rows.Select(row => (row.TransactionDate, row.AmountCents, row.Description, row.NormalizedDescription, string.Join(',', row.ValidationCodes), string.Join(',', row.Warnings))));
    }

    [Fact]
    public void JuneLikeStatementParsesThreeTransactionPagesAndIgnoresLegalText()
    {
        ParsedStatement result = FnbChequePdfParser.Parse(FnbChequePdfFixture.BuildJuneLike(), null, null);

        Assert.Equal(111, result.Rows.Count);
        Assert.Equal(4, result.Rows.Count(row => row.AmountCents > 0));
        Assert.Equal(107, result.Rows.Count(row => row.AmountCents < 0));
        Assert.Equal(4, result.Rows.Count(row => row.Warnings.Contains(ValidationCodes.DescriptionUnavailable)));
        Assert.Contains(result.Rows, row => row.SourcePage == 1);
        Assert.Contains(result.Rows, row => row.SourcePage == 2);
        Assert.Contains(result.Rows, row => row.SourcePage == 3);
        Assert.DoesNotContain(result.Rows, row => row.Description.Contains("Prime Lending Rate", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(result.Rows, row => row.Description.Contains("contact us", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ClosingAndTurnoverOnHeaderlessContinuationPageParses()
    {
        ParsedStatement result = FnbChequePdfParser.Parse(FnbChequePdfFixture.BuildAugustLike(), null, null);

        Assert.Equal(StatementFormat.FnbChequePdf, result.Format);
        Assert.Equal(new DateOnly(2026, 7, 11), result.ProposedStartDate);
        Assert.Equal(new DateOnly(2026, 8, 11), result.ProposedEndDate);
        Assert.Equal(135, result.Rows.Count);
        Assert.Equal(16, result.Rows.Count(row => row.AmountCents > 0));
        Assert.Equal(119, result.Rows.Count(row => row.AmountCents < 0));
        Assert.Contains(result.Rows, row => row.SourcePage == 1);
        Assert.Contains(result.Rows, row => row.SourcePage == 2);
        Assert.Contains(result.Rows, row => row.SourcePage == 3);
        Assert.DoesNotContain(result.Rows, row => row.SourcePage == 4);
        Assert.DoesNotContain(result.Rows, row => row.Description.Contains("Prime Lending Rate", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(result.Rows, row => row.Description.Contains("contact us", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(result.Rows, row => row.Description.Contains("Closing Balance", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(result.Rows, row => row.Description.Contains("Turnover", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void HeaderlessContinuationPageWithoutClosingBalanceIsRefused()
    {
        var exception = Assert.Throws<StatementRejectedException>(() =>
            FnbChequePdfParser.Parse(FnbChequePdfFixture.BuildAugustLike("missing-closing"), null, null));

        Assert.Equal(ParserReasons.UnsupportedLayout, exception.Reason);
    }

    [Fact]
    public void PrintedPeriodIsProposedAndCoverageMismatchesRemainValidationErrors()
    {
        var spec = new FnbChequePdfFixture.FnbChequeStatementSpec(
            new DateOnly(2026, 4, 11),
            new DateOnly(2026, 5, 11),
            new DateOnly(2026, 5, 11),
            [
                new FnbChequePdfFixture.FnbChequeRowSpec("11 Apr", "Synthetic First", null, -1_000),
                new FnbChequePdfFixture.FnbChequeRowSpec("30 Apr", "Synthetic Middle", null, -2_000),
                new FnbChequePdfFixture.FnbChequeRowSpec("11 May", "Synthetic Last", null, -3_000),
            ]);

        ParsedStatement result = FnbChequePdfParser.Parse(
            FnbChequePdfFixture.Build(spec),
            new DateOnly(2026, 4, 12),
            new DateOnly(2026, 5, 10));

        Assert.Equal(new DateOnly(2026, 4, 11), result.ProposedStartDate);
        Assert.Equal(new DateOnly(2026, 5, 11), result.ProposedEndDate);
        var first = result.Rows.Single(row => row.TransactionDate == new DateOnly(2026, 4, 11));
        var middle = result.Rows.Single(row => row.TransactionDate == new DateOnly(2026, 4, 30));
        var last = result.Rows.Single(row => row.TransactionDate == new DateOnly(2026, 5, 11));
        Assert.Equal([ValidationCodes.DateOutsidePeriod], first.ValidationCodes);
        Assert.Empty(middle.ValidationCodes);
        Assert.Equal([ValidationCodes.DateOutsidePeriod], last.ValidationCodes);
        Assert.DoesNotContain(first.Warnings, warning => warning == ValidationCodes.DateBeforeCoverage);
    }

    [Fact]
    public void TransactionYearResolvesFromThePrintedPeriodAndStatementDate()
    {
        var spec = new FnbChequePdfFixture.FnbChequeStatementSpec(
            new DateOnly(2026, 12, 11),
            new DateOnly(2027, 1, 10),
            new DateOnly(2027, 1, 10),
            [
                new FnbChequePdfFixture.FnbChequeRowSpec("15 Dec", "Synthetic Old", null, -1_000),
                new FnbChequePdfFixture.FnbChequeRowSpec("02 Jan", "Synthetic New", null, -2_000),
            ]);

        ParsedStatement result = FnbChequePdfParser.Parse(FnbChequePdfFixture.Build(spec), null, null);

        Assert.Equal(new DateOnly(2026, 12, 15), result.Rows.Single(row => row.AmountCents == -1_000).TransactionDate);
        Assert.Equal(new DateOnly(2027, 1, 2), result.Rows.Single(row => row.AmountCents == -2_000).TransactionDate);
    }

    [Theory]
    [InlineData("bad-date", ParserReasons.UnsupportedLayout)]
    [InlineData("bad-amount", ParserReasons.UnsupportedLayout)]
    [InlineData("bad-page-marker", ParserReasons.UnsupportedLayout)]
    [InlineData("bad-totals", ParserReasons.UnsupportedLayout)]
    [InlineData("dropped-row", ParserReasons.UnsupportedLayout)]
    [InlineData("missing-closing", ParserReasons.UnsupportedLayout)]
    [InlineData("missing-page", ParserReasons.UnsupportedLayout)]
    [InlineData("missing-period", ParserReasons.UnsupportedLayout)]
    [InlineData("missing-transactions", ParserReasons.UnsupportedLayout)]
    [InlineData("unknown-line", ParserReasons.UnsupportedLayout)]
    [InlineData("wrong-product", ParserReasons.UnsupportedLayout)]
    [InlineData("out-of-period-date", ParserReasons.UnsupportedLayout)]
    public void InvalidOrUnsupportedChequeLayoutsAreRefused(string variant, string expectedReason)
    {
        var exception = Assert.Throws<StatementRejectedException>(() =>
            FnbChequePdfParser.Parse(FnbChequePdfFixture.BuildDecemberLike(variant), null, null));

        Assert.Equal(expectedReason, exception.Reason);
    }

    [Fact]
    public void OtherStatementLayoutsAreRefused()
    {
        var exception = Assert.Throws<StatementRejectedException>(() =>
            FnbChequePdfParser.Parse(StatementFixtureBuilder.BuildHandAuthoredSmallPdf(), null, null));

        Assert.Equal(ParserReasons.UnsupportedLayout, exception.Reason);
    }

    [Fact]
    public void NonEmptyUserPasswordDocumentIsRejectedAsEncrypted()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Statements", "encrypted-user-password.pdf");
        Assert.True(File.Exists(path), $"missing fixture {path}");

        var exception = Assert.Throws<StatementRejectedException>(() =>
            FnbChequePdfParser.Parse(File.ReadAllBytes(path), null, null));

        Assert.Equal(ParserReasons.EncryptedPdf, exception.Reason);
    }

    [Fact]
    public void ImageOnlyTwoPageDocumentRequiresTextPdf()
    {
        MinimalPdfBuilder pdf = new();
        pdf.AddPage([], 1, 100, 100);
        pdf.AddPage([], 1, 100, 100);

        var exception = Assert.Throws<StatementRejectedException>(() =>
            FnbChequePdfParser.Parse(pdf.Build(), null, null));

        Assert.Equal(ParserReasons.TextPdfRequired, exception.Reason);
    }

    [Fact]
    public async Task DecemberLikeStatementParsesThroughPublishedChild()
    {
        using PdfParserRunner runner = new(timeout: TimeSpan.FromSeconds(30));

        ParsedStatement result = await runner.ParseAsync(
            FnbChequePdfFixture.BuildDecemberLike(),
            new PdfChildRequestOptions(null, null, null, 30_000, "fnb_cheque_pdf"));

        Assert.Equal(77, result.Rows.Count);
        Assert.Equal(StatementFormat.FnbChequePdf, result.Format);
        Assert.Equal(new DateOnly(2025, 12, 11), result.ProposedStartDate);
        Assert.Equal(new DateOnly(2026, 1, 10), result.ProposedEndDate);
    }

    // Opt-in private evidence. The folder is never part of CI; only aggregate
    // counts and invariants are checked and nothing private is printed.
    [Fact]
    public void PrivateSamplesParseWhenFolderIsProvided()
    {
        string? folder = Environment.GetEnvironmentVariable("ARGUS_PRIVATE_FNB_CHEQUE_PDF_DIR");
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            _output.WriteLine("NOT RUN: private cheque specimens folder is not available (ARGUS_PRIVATE_FNB_CHEQUE_PDF_DIR).");
            return;
        }

        int parsed = 0;
        bool saw75 = false;
        bool saw77 = false;
        bool saw111 = false;
        bool saw135 = false;
        foreach (string path in Directory.GetFiles(folder, "*.pdf"))
        {
            try
            {
                ParsedStatement result = FnbChequePdfParser.Parse(File.ReadAllBytes(path), null, null);
                parsed++;
                Assert.All(result.Rows, row =>
                {
                    Assert.NotNull(row.TransactionDate);
                    Assert.NotNull(row.AmountCents);
                    Assert.Empty(row.ValidationCodes);
                    Assert.Equal(["date", "description", "amount"], row.RawValues.Keys.ToArray());
                });
                if (result.Rows.Count == 75)
                {
                    saw75 = true;
                    Assert.Equal(12, result.Rows.Count(row => row.AmountCents > 0));
                    Assert.Equal(63, result.Rows.Count(row => row.AmountCents < 0));
                }
                else if (result.Rows.Count == 77)
                {
                    saw77 = true;
                    Assert.Equal(5, result.Rows.Count(row => row.AmountCents > 0));
                    Assert.Equal(72, result.Rows.Count(row => row.AmountCents < 0));
                    Assert.Contains(result.Rows, row => row.TransactionDate?.Year == 2025);
                    Assert.Contains(result.Rows, row => row.TransactionDate?.Year == 2026);
                    Assert.Contains(result.Rows, row => row.SourcePage == 1);
                    Assert.Contains(result.Rows, row => row.SourcePage == 2);
                }
                else if (result.Rows.Count == 111)
                {
                    saw111 = true;
                    Assert.Equal(4, result.Rows.Count(row => row.AmountCents > 0));
                    Assert.Equal(107, result.Rows.Count(row => row.AmountCents < 0));
                    Assert.Contains(result.Rows, row => row.SourcePage == 1);
                    Assert.Contains(result.Rows, row => row.SourcePage == 2);
                    Assert.Contains(result.Rows, row => row.SourcePage == 3);
                }
                else if (result.Rows.Count == 135)
                {
                    saw135 = true;
                    Assert.Equal(16, result.Rows.Count(row => row.AmountCents > 0));
                    Assert.Equal(119, result.Rows.Count(row => row.AmountCents < 0));
                    Assert.Contains(result.Rows, row => row.SourcePage == 1);
                    Assert.Contains(result.Rows, row => row.SourcePage == 2);
                    Assert.Contains(result.Rows, row => row.SourcePage == 3);
                    Assert.DoesNotContain(result.Rows, row => row.SourcePage == 4);
                }
                else
                {
                    Assert.Fail("a private cheque-account statement produced an unexpected row count");
                }
                Assert.Contains(result.Rows, row => row.Warnings.Contains(ValidationCodes.DescriptionUnavailable));
            }
            catch (StatementRejectedException)
            {
                // The folder may include other statement layouts.
            }
        }

        Assert.True(saw75, "expected the 11 April-11 May 2026 75-row private cheque-account specimen");
        Assert.True(saw77, "expected the 77-row private cheque-account specimen");
        Assert.True(saw111, "expected the 111-row private cheque-account specimen");
        Assert.True(parsed >= 3, "expected all three supported private cheque-account statements");
        _output.WriteLine(
            $"PASS: private cheque aggregate checks passed for the 75-row, 77-row and 111-row specimens{(saw135 ? " plus the 135-row continuation-page specimen" : string.Empty)}; per-specimen date/amount sequence comparison NOT RUN (no authorized expected sequences supplied).");
    }
}
