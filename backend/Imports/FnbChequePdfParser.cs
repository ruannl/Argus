using System.Globalization;
using System.Text.RegularExpressions;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Exceptions;

namespace argus.Server.Imports;

/// <summary>
/// Positional parser for the supplied FNB Fusion Private Wealth cheque-account
/// PDF layout, with or without an FNB verification stamp. It reads the posted
/// transaction rows only, never interprets images, ignores balances, accrued
/// charge columns, summaries, turnover footers and legal text as transactions,
/// and never returns statement-level personal, account or verification data.
/// </summary>
public static class FnbChequePdfParser
{
    private const double PageWidth = 595.2;
    private const double PageHeight = 841.92;
    private const double PageTolerance = 1.0;
    private const double PageEdgeTolerance = 0.5;
    private const double GlyphAscentTolerance = 6.0;
    private const double LineGroupingTolerance = 2.0;
    private const double HeaderRegionGap = 2.0;

    private const double DateColumnRight = 35.0;
    private const double PrimaryDescriptionRight = 300.0;
    private const double DescriptionRight = 420.0;
    private const double BalanceColumnLeft = 490.0;
    private const double RightColumnLeft = 545.0;
    private const double FooterTop = 70.0;

    private const string ProductTitle = "FNB Fusion Private Wealth Acc";

    private static readonly Regex _pageMarker = new(
        @"\bPage\s*(\d+)\s+of\s+(\d+)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex _statementPeriod = new(
        @"\bStatement\s+Period\s*:\s*(\d{1,2})\s+([A-Za-z]{3,9})\s+(\d{4})\s+to\s+(\d{1,2})\s+([A-Za-z]{3,9})\s+(\d{4})\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex _statementDate = new(
        @"\bStatement\s+Date\s*:\s*(\d{1,2})\s+([A-Za-z]{3,9})\s+(\d{4})\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex _rowDate = new(
        @"^(\d{1,2})\s+([A-Za-z]{3,9})$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex _turnoverCredit = new(
        @"^No\.\s+Credit\s+Transactions\s+(\d[\d,]*)\s+(\d[\d,]*\.\d{2})\s*Cr$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex _turnoverDebit = new(
        @"^No\.\s+Debit\s+Transactions\s+(\d[\d,]*)\s+(\d[\d,]*\.\d{2})\s*Dr$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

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
        if (pageCount == 0)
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
                ParseTransactionPage(lines, page.Number, pageCount, summary, start, end, state);
                continue;
            }

            if (summary is null)
            {
                throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
            }

            bool hasTable = HasTransactionHeading(lines) || HasTableHeaderLine(lines);
            if (state.ClosingSeen && state.TurnoverComplete)
            {
                if (hasTable)
                {
                    throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
                }
                continue;
            }
            if (!hasTable)
            {
                // A statement can put Closing Balance and the turnover summary
                // on a continuation page without repeating the table heading.
                // Reject any other headerless page, and reject transaction rows
                // on it below, rather than accepting arbitrary content.
                if (!lines.Any(IsClosingBalanceLine))
                {
                    throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
                }
            }

            ParseTransactionPage(lines, page.Number, pageCount, summary, start, end, state, headerExpected: hasTable);
        }

        if (summary is null ||
            !state.ClosingSeen ||
            !state.TurnoverComplete ||
            state.Rows.Count == 0)
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }
        if (state.Rows.Count > ImportLimits.MaxDataRows)
        {
            throw new StatementRejectedException(ParserReasons.ProcessingLimit);
        }

        if (state.CreditCount != state.PrintedCreditCount ||
            state.DebitCount != state.PrintedDebitCount ||
            state.CreditCents != state.PrintedCreditCents ||
            state.DebitCents != state.PrintedDebitCents)
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }

        return new ParsedStatement(
            StatementFormat.FnbChequePdf,
            state.Rows,
            summary!.PeriodStart,
            summary.PeriodEnd,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["format"] = "fnb_cheque",
                ["source_kind"] = "fnb_cheque_pdf",
                ["dates_source"] = "printed",
            },
            ["mapping", "zar", "start_date", "end_date"],
            ["balance_ignored"]);
    }

    private static StatementSummary ParseSummaryPage(IReadOnlyList<PdfLine> lines)
    {
        DateOnly? periodStart = null;
        DateOnly? periodEnd = null;
        foreach (PdfLine line in lines)
        {
            string text = StatementText.CollapseWhitespace(line.Text);
            foreach (Match match in _statementPeriod.Matches(text))
            {
                if (periodStart is not null ||
                    !TryParsePrintedDate(match.Groups[1].Value, match.Groups[2].Value, match.Groups[3].Value, out DateOnly parsedStart) ||
                    !TryParsePrintedDate(match.Groups[4].Value, match.Groups[5].Value, match.Groups[6].Value, out DateOnly parsedEnd) ||
                    parsedEnd < parsedStart)
                {
                    throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
                }
                periodStart = parsedStart;
                periodEnd = parsedEnd;
            }
        }
        if (periodStart is null || periodEnd is null)
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }

        DateOnly? statementDate = null;
        foreach (PdfLine line in lines)
        {
            string text = StatementText.CollapseWhitespace(line.Text);
            foreach (Match match in _statementDate.Matches(text))
            {
                if (statementDate is not null ||
                    !TryParsePrintedDate(match.Groups[1].Value, match.Groups[2].Value, match.Groups[3].Value, out DateOnly parsed))
                {
                    throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
                }
                statementDate = parsed;
            }
        }
        if (statementDate is null)
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }

        if (!HasCompactPhrase(lines, "statementbalances") ||
            !HasCompactPhrase(lines, "openingbalance") ||
            !HasCompactPhrase(lines, "closingbalance"))
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }

        return new StatementSummary(periodStart.Value, periodEnd.Value, statementDate.Value);
    }

    private static void ParseTransactionPage(IReadOnlyList<PdfLine> lines,
                                             int pageNumber,
                                             int pageCount,
                                             StatementSummary summary,
                                             DateOnly? start,
                                             DateOnly? end,
                                             TransactionState state,
                                             bool headerExpected = true)
    {
        double bodyTop = headerExpected ? ValidateTransactionHeader(lines) : double.PositiveInfinity;

        foreach (PdfLine line in lines)
        {
            if (line.CenterY >= bodyTop)
            {
                continue;
            }
            if (state.ClosingSeen && state.TurnoverComplete)
            {
                continue;
            }
            if (line.CenterY <= FooterTop)
            {
                continue;
            }
            if (line.Words.All(word => word.CenterX >= RightColumnLeft))
            {
                continue;
            }

            List<PdfWord> tokens = line.Words.OrderBy(word => word.Left).ToList();
            List<PdfWord> dateTokens = tokens.Where(word => word.CenterX < DateColumnRight).ToList();
            bool hasLeftDate = dateTokens.Count > 0;

            if (!state.ClosingSeen)
            {
                if (hasLeftDate)
                {
                    if (!headerExpected)
                    {
                        throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
                    }
                    ProcessTransactionRow(tokens, dateTokens, line, pageNumber, summary, start, end, state);
                    continue;
                }

                if (IsClosingBalanceLine(line))
                {
                    state.ClosingSeen = true;
                    continue;
                }

                throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
            }

            if (!state.TurnoverHeadingSeen)
            {
                if (string.Equals(StatementText.CollapseWhitespace(line.Text), "Turnover for Statement Period", StringComparison.OrdinalIgnoreCase))
                {
                    state.TurnoverHeadingSeen = true;
                    continue;
                }

                throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
            }

            if (TryParseTurnoverLine(line, state))
            {
                continue;
            }

            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }

        if (pageNumber == pageCount &&
            (!state.ClosingSeen || !state.TurnoverComplete))
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }
    }

    private static void ProcessTransactionRow(IReadOnlyList<PdfWord> tokens,
                                              IReadOnlyList<PdfWord> dateTokens,
                                              PdfLine line,
                                              int pageNumber,
                                              StatementSummary summary,
                                              DateOnly? start,
                                              DateOnly? end,
                                              TransactionState state)
    {
        if (dateTokens.Count != 2)
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }
        string rawDate = StatementText.CollapseWhitespace(
            string.Join(" ", dateTokens.OrderBy(word => word.Left).Select(word => word.Text)));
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
        DateOnly transactionDate = ResolveTransactionDate(day, month.Value, summary);
        if (transactionDate < summary.PeriodStart || transactionDate > summary.PeriodEnd)
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }

        List<PdfWord> descriptionTokens = tokens
            .Where(word => word.CenterX >= DateColumnRight && word.CenterX < DescriptionRight)
            .OrderBy(word => word.Left)
            .ToList();
        List<PdfWord> amountTokens = tokens
            .Where(word => word.CenterX >= DescriptionRight && word.CenterX < BalanceColumnLeft)
            .OrderBy(word => word.Left)
            .ToList();
        List<PdfWord> balanceTokens = tokens
            .Where(word => word.CenterX >= BalanceColumnLeft && word.CenterX < RightColumnLeft)
            .OrderBy(word => word.Left)
            .ToList();
        if (amountTokens.Count == 0 || balanceTokens.Count == 0)
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }

        string rawAmount = string.Concat(amountTokens.Select(word => word.Text));
        if (!TryParseRowAmount(rawAmount, out long cents))
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }

        List<PdfWord> primaryTokens = descriptionTokens
            .Where(word => word.CenterX < PrimaryDescriptionRight)
            .ToList();
        string rawDescription = string.Join(" ", descriptionTokens.Select(word => word.Text));
        (string display, string normalized, _, bool tooLong) = StatementText.NormalizeDescription(rawDescription);
        if (tooLong)
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }

        List<string> validation = [];
        List<string> warnings = [];
        if (primaryTokens.Count == 0)
        {
            warnings.Add(ValidationCodes.DescriptionUnavailable);
        }
        if ((start is not null && transactionDate < start.Value) ||
            (end is not null && transactionDate > end.Value))
        {
            validation.Add(ValidationCodes.DateOutsidePeriod);
        }
        if (StatementDates.IsFuture(transactionDate))
        {
            warnings.Add(ValidationCodes.FutureDate);
        }

        var raw = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["date"] = rawDate,
            ["description"] = rawDescription,
            ["amount"] = rawAmount,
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
        if (cents > 0)
        {
            state.CreditCount = checked(state.CreditCount + 1);
            state.CreditCents = checked(state.CreditCents + cents);
        }
        else if (cents < 0)
        {
            state.DebitCount = checked(state.DebitCount + 1);
            state.DebitCents = checked(state.DebitCents + -cents);
        }
        if (state.Rows.Count > ImportLimits.MaxDataRows)
        {
            throw new StatementRejectedException(ParserReasons.ProcessingLimit);
        }
    }

    private static bool IsClosingBalanceLine(PdfLine line) =>
        StatementText.CollapseWhitespace(line.Text).StartsWith("Closing Balance", StringComparison.OrdinalIgnoreCase) &&
        ValidateClosingBalanceLine(line.Words);

    private static bool ValidateClosingBalanceLine(IReadOnlyList<PdfWord> tokens)
    {
        bool hasLabel = tokens.Any(word => word.CenterX < DescriptionRight &&
                                           string.Equals(word.Text, "Closing", StringComparison.OrdinalIgnoreCase));
        bool hasValue = tokens.Any(word =>
        {
            int center = (int)Math.Round(word.CenterX);
            return center >= BalanceColumnLeft &&
                   center < RightColumnLeft &&
                   (word.Text.EndsWith("Dr", StringComparison.Ordinal) || word.Text.EndsWith("Cr", StringComparison.Ordinal));
        });

        return hasLabel && hasValue;
    }

    private static bool TryParseTurnoverLine(PdfLine line, TransactionState state)
    {
        string text = StatementText.CollapseWhitespace(line.Text);
        Match credit = _turnoverCredit.Match(text);
        if (credit.Success)
        {
            if (state.PrintedCreditCount is not null ||
                !TryParseCount(credit.Groups[1].Value, out int count) ||
                !TryParseUnsignedCents(credit.Groups[2].Value, out long cents))
            {
                throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
            }
            state.PrintedCreditCount = count;
            state.PrintedCreditCents = cents;
            state.TurnoverComplete = state.PrintedCreditCount is not null && state.PrintedDebitCount is not null;

            return true;
        }

        Match debit = _turnoverDebit.Match(text);
        if (debit.Success)
        {
            if (state.PrintedDebitCount is not null ||
                !TryParseCount(debit.Groups[1].Value, out int count) ||
                !TryParseUnsignedCents(debit.Groups[2].Value, out long cents))
            {
                throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
            }
            state.PrintedDebitCount = count;
            state.PrintedDebitCents = cents;
            state.TurnoverComplete = state.PrintedCreditCount is not null && state.PrintedDebitCount is not null;

            return true;
        }

        return false;
    }

    private static bool TryParseCount(string value, out int count)
    {
        count = 0;
        string normalized = value.Replace(",", string.Empty, StringComparison.Ordinal);

        return normalized.Length > 0 &&
               normalized.All(char.IsAsciiDigit) &&
               int.TryParse(normalized, NumberStyles.None, CultureInfo.InvariantCulture, out count) &&
               count >= 0;
    }

    private static bool TryParseRowAmount(string raw, out long cents)
    {
        cents = 0;
        string value = raw.Trim();
        bool credit = value.EndsWith("Cr", StringComparison.Ordinal);
        if (credit)
        {
            value = value[..^2];
        }
        if (!TryParseUnsignedCents(value, out long magnitude))
        {
            return false;
        }
        if (magnitude == 0)
        {
            cents = 0;

            return true;
        }
        cents = credit ? magnitude : -magnitude;

        return true;
    }

    private static bool TryParseUnsignedCents(string raw, out long cents)
    {
        cents = 0;
        string value = raw.Trim();
        if (value.Length < 4 || value[^3] != '.')
        {
            return false;
        }
        string integerPart = value[..^3];
        string fractionPart = value[^2..];
        if (integerPart.Length == 0 || fractionPart.Length != 2 || !fractionPart.All(char.IsAsciiDigit))
        {
            return false;
        }

        string digits;
        if (integerPart.Contains(',', StringComparison.Ordinal))
        {
            string[] groups = integerPart.Split(',');
            if (groups.Length < 2 ||
                groups[0].Length is < 1 or > 3 ||
                !groups[0].All(char.IsAsciiDigit) ||
                groups.Skip(1).Any(group => group.Length != 3 || !group.All(char.IsAsciiDigit)))
            {
                return false;
            }
            digits = string.Concat(groups);
        }
        else
        {
            if (!integerPart.All(char.IsAsciiDigit))
            {
                return false;
            }
            digits = integerPart;
        }
        if (digits.Length > 16 ||
            !long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out long whole) ||
            whole > StatementAmounts.MaxAbsoluteCents / 100)
        {
            return false;
        }
        int fraction = (fractionPart[0] - '0') * 10 + (fractionPart[1] - '0');
        cents = checked(whole * 100 + fraction);

        return cents <= StatementAmounts.MaxAbsoluteCents;
    }

    private static double ValidateTransactionHeader(IReadOnlyList<PdfLine> lines)
    {
        PdfLine? headingLine = null;
        PdfLine? accruedLine = null;
        PdfLine? primaryLine = null;
        PdfLine? chargesLine = null;
        foreach (PdfLine line in lines)
        {
            string compact = CompactHeader(line);
            if (compact.StartsWith("transactionsinrand(zar)", StringComparison.Ordinal))
            {
                if (headingLine is not null)
                {
                    throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
                }
                headingLine = line;
            }
            else if (compact == "accrued")
            {
                if (accruedLine is not null)
                {
                    throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
                }
                accruedLine = line;
            }
            else if (compact == "datedescriptionamountbalancebank")
            {
                if (primaryLine is not null)
                {
                    throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
                }
                primaryLine = line;
            }
            else if (compact == "charges")
            {
                if (chargesLine is not null)
                {
                    throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
                }
                chargesLine = line;
            }
        }

        if (headingLine is null || accruedLine is null || primaryLine is null || chargesLine is null)
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }
        if (!(headingLine.CenterY > accruedLine.CenterY + HeaderRegionGap &&
              accruedLine.CenterY > primaryLine.CenterY &&
              primaryLine.CenterY > chargesLine.CenterY))
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }

        PdfWord? date = FindHeaderWord(primaryLine, "Date");
        PdfWord? description = FindHeaderWord(primaryLine, "Description");
        PdfWord? amount = FindHeaderWord(primaryLine, "Amount");
        PdfWord? balance = FindHeaderWord(primaryLine, "Balance");
        PdfWord? bank = FindHeaderWord(primaryLine, "Bank");
        PdfWord? accrued = FindHeaderWord(accruedLine, "Accrued");
        PdfWord? charges = FindHeaderWord(chargesLine, "Charges");
        if (date is null || description is null || amount is null || balance is null || bank is null ||
            accrued is null || charges is null)
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }

        if (date.CenterX >= DateColumnRight ||
            description.CenterX < 100 ||
            description.CenterX >= PrimaryDescriptionRight ||
            amount.CenterX < DescriptionRight ||
            amount.CenterX >= BalanceColumnLeft ||
            balance.CenterX < BalanceColumnLeft ||
            balance.CenterX >= RightColumnLeft ||
            bank.CenterX < RightColumnLeft ||
            accrued.CenterX < RightColumnLeft ||
            charges.CenterX < RightColumnLeft ||
            Math.Abs(accrued.CenterX - bank.CenterX) > 20 ||
            Math.Abs(charges.CenterX - bank.CenterX) > 20)
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }

        return chargesLine.CenterY - HeaderRegionGap;
    }

    private static PdfWord? FindHeaderWord(PdfLine line, string text) =>
        line.Words.FirstOrDefault(word => string.Equals(word.Text, text, StringComparison.OrdinalIgnoreCase));

    private static bool HasTransactionHeading(IReadOnlyList<PdfLine> lines) =>
        lines.Any(line => CompactHeader(line).StartsWith("transactionsinrand(zar)", StringComparison.Ordinal));

    private static bool HasTableHeaderLine(IReadOnlyList<PdfLine> lines) =>
        lines.Any(line =>
        {
            string compact = CompactHeader(line);
            return compact is "accrued" or "charges" or "datedescriptionamountbalancebank";
        });

    private static void ValidatePageIdentity(IReadOnlyList<PdfLine> lines, int pageNumber, int pageCount)
    {
        bool hasTitle = lines.Any(line =>
            StatementText.CollapseWhitespace(line.Text).Contains(ProductTitle, StringComparison.OrdinalIgnoreCase));
        if (!hasTitle)
        {
            throw new StatementRejectedException(ParserReasons.UnsupportedLayout);
        }

        (int Page, int Total)? marker = null;
        foreach (PdfLine line in lines)
        {
            string text = StatementText.CollapseWhitespace(line.Text);
            foreach (Match match in _pageMarker.Matches(text))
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

    private static bool HasCompactPhrase(IReadOnlyList<PdfLine> lines, string compactPhrase) =>
        lines.Any(line => CompactHeader(line).Contains(compactPhrase, StringComparison.Ordinal));

    private static string CompactHeader(PdfLine line) =>
        string.Concat(line.Words
            .OrderBy(word => word.Left)
            .Select(word => StatementText.CollapseWhitespace(word.Text)))
            .Replace(" ", string.Empty, StringComparison.Ordinal)
            .ToLowerInvariant();

    private static bool TryParsePrintedDate(string dayText,
                                            string monthText,
                                            string yearText,
                                            out DateOnly date)
    {
        date = default;
        int? month = ParseMonth(monthText);
        if (month is null ||
            !int.TryParse(dayText, NumberStyles.None, CultureInfo.InvariantCulture, out int day) ||
            !int.TryParse(yearText, NumberStyles.None, CultureInfo.InvariantCulture, out int year) ||
            year is < 1900 or > 2099 ||
            day < 1)
        {
            return false;
        }
        try
        {
            date = new DateOnly(year, month.Value, day);

            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    private static DateOnly ResolveTransactionDate(int day, int month, StatementSummary summary)
    {
        int year = summary.StatementDate.Year;
        if (month > summary.StatementDate.Month ||
            (month == summary.StatementDate.Month && day > summary.StatementDate.Day))
        {
            year--;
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

    private sealed record StatementSummary(DateOnly PeriodStart, DateOnly PeriodEnd, DateOnly StatementDate);

    private sealed class TransactionState
    {
        public bool ClosingSeen { get; set; }
        public bool TurnoverHeadingSeen { get; set; }
        public bool TurnoverComplete { get; set; }
        public int? PrintedCreditCount { get; set; }
        public long PrintedCreditCents { get; set; }
        public int? PrintedDebitCount { get; set; }
        public long PrintedDebitCents { get; set; }
        public int CreditCount { get; set; }
        public long CreditCents { get; set; }
        public int DebitCount { get; set; }
        public long DebitCents { get; set; }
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
