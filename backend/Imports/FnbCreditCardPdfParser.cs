using System.Globalization;
using System.Text.RegularExpressions;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Exceptions;

namespace argus.Server.Imports;

/// <summary>
/// Positional parser for the supplied FNB Private Wealth Credit Card PDF
/// layout with Straight Facility activity. The parser never returns account,
/// address or card identifiers, ignores supplementary foreign amounts, and
/// refuses a document when its pages, rows, dates, amounts or reconciliation
/// cannot be established completely.
/// </summary>
public static class FnbCreditCardPdfParser
{
    private const double PageWidth = 595.2;
    private const double PageHeight = 841.92;
    private const double PageTolerance = 1.0;
    private const double PageEdgeTolerance = 0.5;
    private const double GlyphAscentTolerance = 6.0;
    private const double LineGroupingTolerance = 2.0;
    private const double HeaderRegionGap = 2.0;

    private const double DateColumnRight = 56.0;
    private const double PrimaryDescriptionRight = 210.0;
    private const double DescriptionRight = 315.0;
    private const double BudgetColumnLeft = 395.0;
    // The transaction table ends at the Budget amount column. Some statements
    // carry a tiny vertical control/reference glyph column in the right page
    // margin; those glyphs are not table content.
    private const double TableRight = 555.0;

    private const double SummaryLabelLeft = 280.0;
    private const double SummaryStraightRight = 505.0;

    private const string CardTitle = "FNB PRIVATE WEALTH CREDIT CARD";
    private const string AccountSummaryHeading = "Account Summary";

    private static readonly string[] _summaryLabels =
    [
        "limit",
        "opening balance",
        "used",
        "goods & services",
        "cash / transfers out",
        "account payments",
        "fuel",
        "spares & repairs",
        "interest / fees",
        "adjustments",
        "budget instalments",
        "payments received",
        "closing balance",
        "available balance",
        "overdue amount",
        "to be debited to your account",
    ];

    private static readonly HashSet<string> _summaryLabelSet = new(_summaryLabels, StringComparer.Ordinal);

    private static readonly Regex _pageMarker = new(
        @"\bPage\s*(\d+)\s+of\s+(\d+)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex _statementDate = new(
        @"\bStatement\s+Date\s+(\d{1,2})\s+([A-Za-z]{3,9})\s+(\d{4})\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex _paymentDueDate = new(
        @"\bPayment\s+Due\s+Date\s+\d{1,2}\s+[A-Za-z]{3,9}\s+\d{4}\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex _rowDate = new(
        @"^(\d{1,2})\s+([A-Za-z]{3,9})$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex _foreignAmount = new(
        @"^Foreign\s+Amount:\s+\d+\.\d{2}$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex _amountToken = new(
        @"^\d[\d,]*(?:\.\d{2})?(?:Cr)?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static ParsedStatement Parse(byte[] bytes, DateOnly? start, DateOnly? end)
    {
        if (bytes.Length > ImportLimits.MaxFileBytes)
        {
            throw new StatementRejectedException(ParserReasons.FileTooLarge);
        }

        byte[] openBytes = NormalizePdfHeader(bytes);
        PdfDocument? document = null;
        try
        {
            try
            {
                document = PdfDocument.Open(openBytes, new ParsingOptions { UseLenientParsing = true, SkipMissingFonts = false });
            }
            catch (PdfDocumentEncryptedException)
            {
                throw new StatementRejectedException(ParserReasons.EncryptedPdf);
            }
            catch (Exception)
            {
                throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
            }

            return ParseDocument(document, start, end);
        }
        catch (StatementRejectedException)
        {
            throw;
        }
        catch (PdfDocumentEncryptedException)
        {
            throw new StatementRejectedException(ParserReasons.EncryptedPdf);
        }
        catch (Exception)
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }
        finally
        {
            document?.Dispose();
        }
    }

    private static byte[] NormalizePdfHeader(byte[] bytes)
    {
        ReadOnlySpan<byte> pdf20 = "%PDF-2.0"u8;
        if (bytes.Length < pdf20.Length || !bytes.AsSpan(0, pdf20.Length).SequenceEqual(pdf20))
        {
            return bytes;
        }

        byte[] normalized = (byte[])bytes.Clone();
        normalized[5] = (byte)'1';
        normalized[7] = (byte)'7';

        return normalized;
    }

    private static ParsedStatement ParseDocument(PdfDocument document, DateOnly? start, DateOnly? end)
    {
        int pageCount = document.NumberOfPages;
        if (pageCount > ImportLimits.MaxPdfPages)
        {
            throw new StatementRejectedException(ParserReasons.ProcessingLimit);
        }
        if (pageCount < 2)
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }

        int totalCharacters = 0;
        int documentLine = 0;
        StatementSummary? summary = null;
        TransactionState state = new();
        foreach (Page page in document.GetPages())
        {
            if (Math.Abs(page.Width - PageWidth) > PageTolerance ||
                Math.Abs(page.Height - PageHeight) > PageTolerance)
            {
                throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
            }

            PageFrame frame = GetPageFrame(page);
            List<IPdfImage> images = page.GetImages().ToList();
            foreach (IPdfImage image in images)
            {
                ValidateImageFrame(image.BoundingBox, frame);
            }

            List<PdfWord> words = page.GetWords()
                .Where(word => !string.IsNullOrWhiteSpace(word.Text))
                .Select(word => new PdfWord(word.Text, word.BoundingBox.Left, word.BoundingBox.Right, word.BoundingBox.Bottom, word.BoundingBox.Top))
                .ToList();
            if (words.Count == 0)
            {
                throw new StatementRejectedException(images.Count > 0 ? ParserReasons.TextPdfRequired : ParserReasons.UnsupportedLayout);
            }

            totalCharacters += words.Sum(word => word.Text.Length);
            if (totalCharacters > ImportLimits.MaxExtractedCharacters)
            {
                throw new StatementRejectedException(ParserReasons.ProcessingLimit);
            }
            foreach (PdfWord word in words)
            {
                ValidateWordFrame(word, frame);
            }

            List<PdfLine> lines = GroupLines(words);
            foreach (PdfLine line in lines)
            {
                line.SourceLine = ++documentLine;
            }

            ValidatePageIdentity(lines, page.Number, pageCount);
            if (page.Number == 1)
            {
                summary = ParseSummaryPage(lines);
                continue;
            }

            if (summary is null)
            {
                throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
            }

            ParseTransactionPage(lines, page.Number, pageCount, summary, start, end, state);
        }

        if (summary is null || !state.SawOpening || !state.SawClosing || state.CurrentGroup is not null)
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }
        if (state.GroupTotals.Count == 0 || state.Rows.Count == 0)
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }
        if (state.Rows.Count > ImportLimits.MaxDataRows)
        {
            throw new StatementRejectedException(ParserReasons.ProcessingLimit);
        }

        ValidateReconciliation(summary, state);

        return new ParsedStatement(
            StatementFormat.FnbCreditCardPdf,
            state.Rows,
            null,
            null,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["format"] = "fnb_credit_card",
                ["source_kind"] = "fnb_credit_card_pdf",
                ["dates_source"] = "not_printed",
            },
            ["mapping", "zar", "start_date", "end_date"],
            []);
    }

    private static StatementSummary ParseSummaryPage(IReadOnlyList<PdfLine> lines)
    {
        if (!lines.Any(line => HasTitle(line)))
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }
        if (!lines.Any(line => string.Equals(StatementText.CollapseWhitespace(line.Text), AccountSummaryHeading, StringComparison.OrdinalIgnoreCase)))
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }
        if (!lines.Any(line => _paymentDueDate.IsMatch(StatementText.CollapseWhitespace(line.Text))))
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }

        DateOnly? statementDate = null;
        foreach (PdfLine line in lines)
        {
            Match match = _statementDate.Match(StatementText.CollapseWhitespace(line.Text));
            if (!match.Success)
            {
                continue;
            }
            if (statementDate is not null)
            {
                throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
            }
            string text = $"{match.Groups[1].Value} {match.Groups[2].Value} {match.Groups[3].Value}";
            if (!StatementDates.TryParseFullYear(text, out DateOnly parsed) || parsed.Year is < 1900 or > 2099)
            {
                throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
            }
            statementDate = parsed;
        }
        if (statementDate is null)
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }

        Dictionary<string, SummaryAmount> amounts = new(StringComparer.Ordinal);
        foreach (PdfLine line in lines)
        {
            List<PdfWord> right = line.Words
                .Where(word => word.CenterX >= SummaryLabelLeft)
                .OrderBy(word => word.Left)
                .ToList();
            if (right.Count < 2)
            {
                continue;
            }
            int firstAmount = right.FindIndex(word => _amountToken.IsMatch(StatementText.CollapseWhitespace(word.Text)));
            if (firstAmount <= 0)
            {
                continue;
            }
            string label = StatementText.CollapseWhitespace(
                string.Join(" ", right.Take(firstAmount).Select(word => word.Text))).ToLowerInvariant();
            if (!_summaryLabelSet.Contains(label))
            {
                continue;
            }
            if (amounts.ContainsKey(label))
            {
                throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
            }

            List<PdfWord> straightTokens = right.Skip(firstAmount).Where(word => word.CenterX < SummaryStraightRight).ToList();
            List<PdfWord> budgetTokens = right.Skip(firstAmount).Where(word => word.CenterX >= SummaryStraightRight).ToList();
            if (straightTokens.Count == 0 || !TryParseAmount(string.Concat(straightTokens.Select(word => word.Text)), out long straightCents, out bool straightCredit))
            {
                throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
            }
            if (budgetTokens.Count > 0)
            {
                if (!TryParseAmount(string.Concat(budgetTokens.Select(word => word.Text)), out long budgetCents, out _))
                {
                    throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
                }
                if (budgetCents != 0)
                {
                    throw new StatementRejectedException(ParserReasons.BudgetFacilityUnsupported);
                }
            }
            amounts[label] = new SummaryAmount(straightCents, straightCredit);
        }

        foreach (string label in _summaryLabels)
        {
            if (!amounts.ContainsKey(label))
            {
                throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
            }
        }

        static long RequiredDebitAmount(Dictionary<string, SummaryAmount> values, string label)
        {
            SummaryAmount value = values[label];
            if (value.Credit && value.Cents != 0)
            {
                throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
            }

            return value.Cents;
        }

        _ = RequiredDebitAmount(amounts, "limit");
        long opening = RequiredDebitAmount(amounts, "opening balance");
        long used = RequiredDebitAmount(amounts, "used");
        _ = RequiredDebitAmount(amounts, "interest / fees");
        long closing = RequiredDebitAmount(amounts, "closing balance");
        SummaryAmount payments = amounts["payments received"];
        if (payments.Cents != 0 && !payments.Credit)
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }

        return new StatementSummary(statementDate.Value, opening, used, closing);
    }

    private static void ParseTransactionPage(IReadOnlyList<PdfLine> lines,
                                             int pageNumber,
                                             int pageCount,
                                             StatementSummary summary,
                                             DateOnly? start,
                                             DateOnly? end,
                                             TransactionState state)
    {
        int lowestHeaderCenter = ValidateTransactionHeader(lines, pageNumber);

        foreach (PdfLine line in lines)
        {
            if (line.CenterY >= lowestHeaderCenter - HeaderRegionGap)
            {
                continue;
            }

            if (state.SawClosing)
            {
                continue;
            }

            List<PdfWord> tokens = line.Words
                .Where(word => word.CenterX <= TableRight)
                .OrderBy(word => word.Left)
                .ToList();
            if (tokens.Count == 0)
            {
                continue;
            }
            List<PdfWord> dateTokens = tokens.Where(word => word.CenterX < DateColumnRight).ToList();
            if (dateTokens.Count > 0)
            {
                ProcessTransactionRow(tokens, dateTokens, line, pageNumber, summary.StatementDate, start, end, state);
                continue;
            }

            List<PdfWord> straightTokens = tokens
                .Where(word => word.CenterX >= DescriptionRight && word.CenterX < BudgetColumnLeft)
                .ToList();
            List<PdfWord> budgetTokens = tokens
                .Where(word => word.CenterX >= BudgetColumnLeft)
                .ToList();
            List<PdfWord> contentTokens = tokens
                .Where(word => word.CenterX >= DateColumnRight && word.CenterX < DescriptionRight)
                .ToList();
            string label = StatementText.CollapseWhitespace(string.Join(" ", contentTokens.Select(word => word.Text)));

            if (string.Equals(label, "Opening Balance", StringComparison.OrdinalIgnoreCase))
            {
                if (state.SawOpening || state.Groups.Count > 0 || state.Rows.Count > 0 || pageNumber != 2)
                {
                    throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
                }
                long opening = RequireStraightAmount(straightTokens, budgetTokens, allowCredit: false);
                if (opening != summary.OpeningCents)
                {
                    throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
                }
                state.SawOpening = true;
                state.OpeningCents = opening;
                continue;
            }

            if (label.StartsWith("Card No.", StringComparison.OrdinalIgnoreCase))
            {
                if (!state.SawOpening || state.CurrentGroup is not null || state.SawAccountLevel || straightTokens.Count > 0 || budgetTokens.Count > 0)
                {
                    throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
                }
                if (!contentTokens.Any(word => word.Text.Contains('*', StringComparison.Ordinal)))
                {
                    throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
                }
                state.CurrentGroup = new CardGroup();
                state.Groups.Add(state.CurrentGroup);
                continue;
            }

            if (string.Equals(label, "Card Total", StringComparison.OrdinalIgnoreCase))
            {
                if (state.CurrentGroup is null)
                {
                    throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
                }
                long total = RequireStraightAmount(straightTokens, budgetTokens, allowCredit: false);
                long expected;
                try
                {
                    expected = checked(-state.CurrentGroup.SignedCents);
                }
                catch (OverflowException)
                {
                    throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
                }
                if (total != expected)
                {
                    throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
                }
                state.GroupTotals.Add(total);
                state.CurrentGroup = null;
                continue;
            }

            if (string.Equals(label, "Closing Balance", StringComparison.OrdinalIgnoreCase))
            {
                if (state.SawClosing || state.CurrentGroup is not null || pageNumber != pageCount || state.Groups.Count == 0 || !state.SawOpening)
                {
                    throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
                }
                long closing = RequireStraightAmount(straightTokens, budgetTokens, allowCredit: false);
                if (closing != summary.ClosingCents)
                {
                    throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
                }
                long expected;
                try
                {
                    expected = checked(state.OpeningCents!.Value - state.SignedCents);
                }
                catch (OverflowException)
                {
                    throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
                }
                if (closing != expected)
                {
                    throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
                }
                state.SawClosing = true;
                state.ClosingCents = closing;
                continue;
            }

            if (_foreignAmount.IsMatch(label) && straightTokens.Count == 0 && budgetTokens.Count == 0)
            {
                if (state.Rows.Count == 0)
                {
                    throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
                }
                continue;
            }

            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }

        if (pageNumber == 2 && !state.SawOpening)
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }
        if (pageNumber == pageCount && !state.SawClosing)
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }
        if (pageNumber < pageCount && state.SawClosing)
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }
    }

    private static void ProcessTransactionRow(IReadOnlyList<PdfWord> tokens,
                                              IReadOnlyList<PdfWord> dateTokens,
                                              PdfLine line,
                                              int pageNumber,
                                              DateOnly statementDate,
                                              DateOnly? start,
                                              DateOnly? end,
                                              TransactionState state)
    {
        if (!state.SawOpening || state.SawClosing)
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }
        if (dateTokens.Count != 2)
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }
        string rawDate = StatementText.CollapseWhitespace(string.Join(" ", dateTokens.OrderBy(word => word.Left).Select(word => word.Text)));
        Match dateMatch = _rowDate.Match(rawDate);
        if (!dateMatch.Success ||
            !int.TryParse(dateMatch.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int day))
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }
        int? month = ParseMonth(dateMatch.Groups[2].Value);
        if (month is null || day < 1)
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }
        DateOnly transactionDate = ResolveTransactionDate(day, month.Value, statementDate);

        List<PdfWord> straightTokens = tokens
            .Where(word => word.CenterX >= DescriptionRight && word.CenterX < BudgetColumnLeft)
            .ToList();
        List<PdfWord> budgetTokens = tokens
            .Where(word => word.CenterX >= BudgetColumnLeft)
            .ToList();
        List<PdfWord> descriptionTokens = tokens
            .Where(word => word.CenterX >= DateColumnRight && word.CenterX < DescriptionRight)
            .OrderBy(word => word.Left)
            .ToList();
        List<PdfWord> primaryTokens = descriptionTokens
            .Where(word => word.CenterX < PrimaryDescriptionRight)
            .ToList();
        List<PdfWord> secondaryTokens = descriptionTokens
            .Where(word => word.CenterX >= PrimaryDescriptionRight)
            .ToList();

        long budgetCents = 0;
        bool budgetCredit = false;
        if (budgetTokens.Count > 0 &&
            !TryParseAmount(string.Concat(budgetTokens.Select(word => word.Text)), out budgetCents, out budgetCredit))
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }
        if (budgetCents != 0)
        {
            throw new StatementRejectedException(ParserReasons.BudgetFacilityUnsupported);
        }
        if (straightTokens.Count == 0 ||
            !TryParseAmount(string.Concat(straightTokens.Select(word => word.Text)), out long magnitude, out bool credit))
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }
        long cents = magnitude == 0 ? 0 : credit ? magnitude : -magnitude;
        string rawAmount = string.Concat(straightTokens.Select(word => word.Text));

        string rawDescription = string.Join(
            " ",
            primaryTokens.Concat(secondaryTokens).OrderBy(word => word.Left).Select(word => word.Text));
        (string display, string normalized, _, bool tooLong) = StatementText.NormalizeDescription(rawDescription);
        if (tooLong)
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }

        List<string> validation = [];
        List<string> warnings = [];
        bool primaryDescriptionMissing = primaryTokens.Count == 0;
        if (primaryDescriptionMissing)
        {
            warnings.Add(ValidationCodes.DescriptionUnavailable);
        }
        if (start is not null && transactionDate < start.Value)
        {
            warnings.Add(ValidationCodes.DateBeforeCoverage);
        }
        if (end is not null && transactionDate > end.Value)
        {
            validation.Add(ValidationCodes.DateOutsidePeriod);
        }
        if (StatementDates.IsFuture(transactionDate))
        {
            warnings.Add(ValidationCodes.FutureDate);
        }
        if (state.CurrentGroup is null && state.Groups.Count == 0)
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }
        if (state.CurrentGroup is null)
        {
            // Account-level rows are permitted only after at least one card
            // group has been closed.
            state.SawAccountLevel = true;
        }

        var raw = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["date"] = rawDate,
            ["description"] = rawDescription,
            ["amount"] = rawAmount,
            ["flow_column"] = "Straight Facility",
        };
        var row = new ParsedStatementRow(
            Guid.NewGuid(),
            line.SourceLine,
            pageNumber,
            state.Rows.Count + 1,
            raw,
            transactionDate,
            display,
            normalized,
            cents,
            validation.Distinct(StringComparer.Ordinal).ToArray(),
            warnings.Distinct(StringComparer.Ordinal).ToArray(),
            null,
            null);
        state.Rows.Add(row);
        state.SignedCents = checked(state.SignedCents + cents);
        if (state.CurrentGroup is not null)
        {
            state.CurrentGroup.SignedCents = checked(state.CurrentGroup.SignedCents + cents);
        }
        if (state.Rows.Count > ImportLimits.MaxDataRows)
        {
            throw new StatementRejectedException(ParserReasons.ProcessingLimit);
        }
    }

    private static long RequireStraightAmount(IReadOnlyList<PdfWord> straightTokens,
                                              IReadOnlyList<PdfWord> budgetTokens,
                                              bool allowCredit)
    {
        if (straightTokens.Count == 0 ||
            !TryParseAmount(string.Concat(straightTokens.Select(word => word.Text)), out long cents, out bool credit))
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }
        if (budgetTokens.Count > 0)
        {
            if (!TryParseAmount(string.Concat(budgetTokens.Select(word => word.Text)), out long budgetCents, out _))
            {
                throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
            }
            if (budgetCents != 0)
            {
                throw new StatementRejectedException(ParserReasons.BudgetFacilityUnsupported);
            }
        }
        if (!allowCredit && credit && cents != 0)
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }

        return cents;
    }

    private static void ValidateReconciliation(StatementSummary summary, TransactionState state)
    {
        if (state.OpeningCents is null || state.ClosingCents is null)
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }
        long expectedUsed = 0;
        try
        {
            foreach (long total in state.GroupTotals)
            {
                expectedUsed = checked(expectedUsed + total);
            }
            _ = checked(state.OpeningCents.Value - state.SignedCents);
        }
        catch (OverflowException)
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }
        if (summary.UsedCents != expectedUsed ||
            summary.OpeningCents != state.OpeningCents.Value ||
            summary.ClosingCents != state.ClosingCents.Value)
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }
    }

    private static int ValidateTransactionHeader(IReadOnlyList<PdfLine> lines, int pageNumber)
    {
        PdfLine? tranLine = null;
        PdfLine? detailsLine = null;
        PdfLine? dateLine = null;
        foreach (PdfLine line in lines)
        {
            string compact = CompactHeader(line);
            if (compact == "transtraightbudget")
            {
                if (tranLine is not null)
                {
                    throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
                }
                tranLine = line;
            }
            else if (compact == "transactiondetails")
            {
                if (detailsLine is not null)
                {
                    throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
                }
                detailsLine = line;
            }
            else if (compact == "datefacilityfacility")
            {
                if (dateLine is not null)
                {
                    throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
                }
                dateLine = line;
            }
        }
        if (tranLine is null || detailsLine is null || dateLine is null)
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }
        if (!ValidateHeaderPositions(tranLine, detailsLine, dateLine))
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }

        int lowestHeaderCenter = (int)Math.Floor(Math.Min(tranLine.CenterY, Math.Min(detailsLine.CenterY, dateLine.CenterY)));
        bool sawTitleInHeader = false;
        foreach (PdfLine line in lines)
        {
            if (line.CenterY < lowestHeaderCenter - HeaderRegionGap)
            {
                continue;
            }
            if (ReferenceEquals(line, tranLine) || ReferenceEquals(line, detailsLine) || ReferenceEquals(line, dateLine))
            {
                continue;
            }
            if (HasTitle(line))
            {
                sawTitleInHeader = true;
                continue;
            }
            if (line.Words.Any(word => _pageMarker.IsMatch(StatementText.CollapseWhitespace(word.Text))) ||
                _pageMarker.IsMatch(StatementText.CollapseWhitespace(line.Text)))
            {
                continue;
            }

            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }
        if (!sawTitleInHeader)
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }

        return lowestHeaderCenter;
    }

    private static bool ValidateHeaderPositions(PdfLine tranLine, PdfLine detailsLine, PdfLine dateLine)
    {
        PdfWord? straight = tranLine.Words.FirstOrDefault(word => string.Equals(word.Text, "Straight", StringComparison.OrdinalIgnoreCase));
        PdfWord? budget = tranLine.Words.FirstOrDefault(word => string.Equals(word.Text, "Budget", StringComparison.OrdinalIgnoreCase));
        PdfWord? tran = tranLine.Words.FirstOrDefault(word => string.Equals(word.Text, "Tran", StringComparison.OrdinalIgnoreCase));
        if (straight is null || budget is null || tran is null ||
            tran.CenterX >= DateColumnRight ||
            straight.CenterX < DescriptionRight || straight.CenterX >= BudgetColumnLeft ||
            budget.CenterX < BudgetColumnLeft || budget.CenterX >= 480)
        {
            return false;
        }

        PdfWord? transaction = detailsLine.Words.FirstOrDefault(word => string.Equals(word.Text, "Transaction", StringComparison.OrdinalIgnoreCase));
        if (transaction is null || transaction.CenterX < 100 || transaction.CenterX > 280)
        {
            return false;
        }

        List<PdfWord> facilities = dateLine.Words
            .Where(word => string.Equals(word.Text, "Facility", StringComparison.OrdinalIgnoreCase))
            .OrderBy(word => word.Left)
            .ToList();
        PdfWord? date = dateLine.Words.FirstOrDefault(word => string.Equals(word.Text, "Date", StringComparison.OrdinalIgnoreCase));
        if (date is null || date.CenterX >= DateColumnRight || facilities.Count != 2)
        {
            return false;
        }

        return facilities[0].CenterX >= DescriptionRight && facilities[0].CenterX < BudgetColumnLeft &&
               facilities[1].CenterX >= BudgetColumnLeft && facilities[1].CenterX < 480;
    }

    private static string CompactHeader(PdfLine line) =>
        string.Concat(line.Words
            .OrderBy(word => word.Left)
            .Select(word => StatementText.CollapseWhitespace(word.Text)))
            .Replace(" ", string.Empty, StringComparison.Ordinal)
            .ToLowerInvariant();

    private static void ValidatePageIdentity(IReadOnlyList<PdfLine> lines, int pageNumber, int pageCount)
    {
        if (!lines.Any(line => HasTitle(line)))
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }

        (int Page, int Total)? marker = null;
        foreach (PdfLine line in lines)
        {
            foreach (Match match in _pageMarker.Matches(StatementText.CollapseWhitespace(line.Text)))
            {
                if (!int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int parsedPage) ||
                    !int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int parsedTotal))
                {
                    throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
                }
                var pair = (parsedPage, parsedTotal);
                if (marker is not null && marker.Value != pair)
                {
                    throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
                }
                marker = pair;
            }
        }
        if (marker is null || marker.Value.Page != pageNumber || marker.Value.Total != pageCount)
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }
    }

    private static bool HasTitle(PdfLine line) =>
        StatementText.CollapseWhitespace(line.Text).Contains(CardTitle, StringComparison.OrdinalIgnoreCase);

    private static bool TryParseAmount(string raw, out long cents, out bool credit)
    {
        cents = 0;
        credit = false;
        string value = raw.Trim();
        if (value.EndsWith("Cr", StringComparison.Ordinal))
        {
            credit = true;
            value = value[..^2];
        }
        if (value.Length < 4 || value[^3] != '.')
        {
            return false;
        }
        string integerPart = value[..^3];
        string fractionPart = value[^2..];
        if (integerPart.Length == 0 ||
            integerPart.Length > 16 ||
            !integerPart.All(char.IsAsciiDigit) ||
            !fractionPart.All(char.IsAsciiDigit))
        {
            return false;
        }
        if (!long.TryParse(integerPart, NumberStyles.None, CultureInfo.InvariantCulture, out long whole))
        {
            return false;
        }
        int fraction = (fractionPart[0] - '0') * 10 + (fractionPart[1] - '0');
        if (whole > StatementAmounts.MaxAbsoluteCents / 100)
        {
            return false;
        }
        cents = checked(whole * 100 + fraction);

        return cents <= StatementAmounts.MaxAbsoluteCents;
    }

    private static DateOnly ResolveTransactionDate(int day, int month, DateOnly statementDate)
    {
        int year = statementDate.Year;
        if (month > statementDate.Month)
        {
            year--;
        }
        else if (month == statementDate.Month && day > statementDate.Day)
        {
            // The row prints no year and the same-month later day could be
            // either a future date or almost a year old; refuse instead of
            // guessing a reporting year.
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }
        if (year is < 1900 or > 2099)
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }
        try
        {
            return new DateOnly(year, month, day);
        }
        catch (ArgumentOutOfRangeException)
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }
    }

    private static int? ParseMonth(string value) => value.ToLowerInvariant() switch
    {
        "jan" or "january" => 1,
        "feb" or "february" => 2,
        "mar" or "march" => 3,
        "apr" or "april" => 4,
        "may" => 5,
        "jun" or "june" => 6,
        "jul" or "july" => 7,
        "aug" or "august" => 8,
        "sep" or "sept" or "september" => 9,
        "oct" or "october" => 10,
        "nov" or "november" => 11,
        "dec" or "december" => 12,
        _ => null,
    };

    private static PageFrame GetPageFrame(Page page)
    {
        PdfRectangle media = page.MediaBox.Bounds;
        PdfRectangle crop = page.CropBox.Bounds;
        double left = Math.Max(media.Left, crop.Left);
        double bottom = Math.Max(media.Bottom, crop.Bottom);
        double right = Math.Min(media.Right, crop.Right);
        double top = Math.Min(media.Top, crop.Top);
        if (!double.IsFinite(left) ||
            !double.IsFinite(bottom) ||
            !double.IsFinite(right) ||
            !double.IsFinite(top) ||
            right <= left ||
            top <= bottom)
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }

        return new PageFrame(left, bottom, right, top);
    }

    private static void ValidateWordFrame(PdfWord word, PageFrame frame)
    {
        double left = Math.Min(word.Left, word.Right);
        double right = Math.Max(word.Left, word.Right);
        double bottom = Math.Min(word.Bottom, word.Top);
        double top = Math.Max(word.Bottom, word.Top);
        if (!double.IsFinite(left) ||
            !double.IsFinite(right) ||
            !double.IsFinite(bottom) ||
            !double.IsFinite(top) ||
            left < frame.Left - PageEdgeTolerance ||
            right > frame.Right + PageEdgeTolerance ||
            bottom < frame.Bottom - PageEdgeTolerance ||
            top > frame.Top + GlyphAscentTolerance)
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }
    }

    private static void ValidateImageFrame(PdfRectangle bounds, PageFrame frame)
    {
        if (!double.IsFinite(bounds.Left) ||
            !double.IsFinite(bounds.Right) ||
            !double.IsFinite(bounds.Bottom) ||
            !double.IsFinite(bounds.Top) ||
            bounds.Right < bounds.Left ||
            bounds.Top < bounds.Bottom ||
            bounds.Left < frame.Left - PageEdgeTolerance ||
            bounds.Right > frame.Right + PageEdgeTolerance ||
            bounds.Bottom < frame.Bottom - PageEdgeTolerance ||
            bounds.Top > frame.Top + PageEdgeTolerance)
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }
    }

    private static List<PdfLine> GroupLines(IReadOnlyList<PdfWord> words)
    {
        var lines = new List<PdfLine>();
        foreach (PdfWord word in words.OrderByDescending(word => word.CenterY).ThenBy(word => word.Left))
        {
            PdfLine? line = lines.LastOrDefault();
            if (line is not null && Math.Abs(line.CenterY - word.CenterY) <= LineGroupingTolerance)
            {
                line.Add(word);
            }
            else
            {
                lines.Add(new PdfLine(word));
            }
        }

        foreach (PdfLine line in lines)
        {
            line.Sort();
        }

        return lines.OrderByDescending(line => line.CenterY).ToList();
    }

    private sealed record StatementSummary(DateOnly StatementDate, long OpeningCents, long UsedCents, long ClosingCents);

    private sealed record SummaryAmount(long Cents, bool Credit);

    private sealed class CardGroup
    {
        public long SignedCents { get; set; }
    }

    private sealed class TransactionState
    {
        public bool SawOpening { get; set; }
        public bool SawClosing { get; set; }
        public bool SawAccountLevel { get; set; }
        public long? OpeningCents { get; set; }
        public long? ClosingCents { get; set; }
        public long SignedCents { get; set; }
        public CardGroup? CurrentGroup { get; set; }
        public List<CardGroup> Groups { get; } = [];
        public List<long> GroupTotals { get; } = [];
        public List<ParsedStatementRow> Rows { get; } = [];
    }

    private sealed record PdfWord(string Text,
                                  double Left,
                                  double Right,
                                  double Bottom,
                                  double Top)
    {
        public double CenterY => (Bottom + Top) / 2.0;

        public double CenterX => (Left + Right) / 2.0;
    }

    private readonly record struct PageFrame(double Left, double Bottom, double Right, double Top);

    private sealed class PdfLine(PdfWord first)
    {
        private readonly List<PdfWord> _words = [first];

        public IReadOnlyList<PdfWord> Words => _words;

        public int SourceLine { get; set; }

        public double CenterY => _words.Average(word => word.CenterY);

        public string Text => string.Join(" ", _words.OrderBy(word => word.Left).Select(word => word.Text));

        public void Add(PdfWord word) => _words.Add(word);

        public void Sort() => _words.Sort((left, right) => left.Left.CompareTo(right.Left));
    }
}
