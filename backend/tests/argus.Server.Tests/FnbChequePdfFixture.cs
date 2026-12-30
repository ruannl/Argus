using System.Globalization;

namespace argus.Server.Tests;

/// <summary>
/// Synthetic FNB Fusion Private Wealth cheque-account PDF fixtures. Every
/// person, account, reference, merchant and amount is generated for tests; no
/// private statement data is present.
/// </summary>
public static class FnbChequePdfFixture
{
    private const double PageWidth = 595.2;
    private const double PageHeight = 841.92;

    public const string AccountCanary = "00000000000";
    public const string HolderCanary = "SYNTHETIC CANARY HOLDER";
    public const string AddressCanary = "1 SYNTHETIC ROAD";
    public const string ReferenceCanary = "SYNTHETIC-VODS-0001";
    public const string FooterCanary = "SYNTHETIC-FOOTER-CANARY";

    public sealed record FnbChequeRowSpec(
        string DayMonth,
        string? PrimaryDescription,
        string? SecondaryDescription,
        long AmountCents);

    public sealed record FnbChequeStatementSpec(
        DateOnly PeriodStart,
        DateOnly PeriodEnd,
        DateOnly StatementDate,
        IReadOnlyList<FnbChequeRowSpec> Rows,
        bool Stamped = false,
        string Variant = "valid",
        bool SeparateClosingPage = false);

    public static FnbChequeStatementSpec DecemberSpec(bool stamped = false) =>
        BuildSpec(
            new DateOnly(2025, 12, 11),
            new DateOnly(2026, 1, 10),
            new DateOnly(2026, 1, 10),
            creditCount: 5,
            debitCount: 72,
            stamped);

    public static FnbChequeStatementSpec MaySpec(bool stamped = true) =>
        BuildSpec(
            new DateOnly(2026, 4, 11),
            new DateOnly(2026, 5, 11),
            new DateOnly(2026, 5, 11),
            creditCount: 12,
            debitCount: 63,
            stamped);

    public static FnbChequeStatementSpec JuneSpec(bool stamped = false) =>
        BuildSpec(
            new DateOnly(2026, 6, 11),
            new DateOnly(2026, 7, 11),
            new DateOnly(2026, 7, 11),
            creditCount: 4,
            debitCount: 107,
            stamped);

    public static FnbChequeStatementSpec AugustSpec(bool stamped = false)
    {
        FnbChequeStatementSpec spec = BuildSpec(
            new DateOnly(2026, 7, 11),
            new DateOnly(2026, 8, 11),
            new DateOnly(2026, 8, 11),
            creditCount: 16,
            debitCount: 119,
            stamped);

        return spec with { SeparateClosingPage = true };
    }

    public static byte[] BuildDecemberLike(string variant = "valid") =>
        Build(DecemberSpec() with { Variant = variant });

    public static byte[] BuildMayLike(string variant = "valid") =>
        Build(MaySpec() with { Variant = variant });

    public static byte[] BuildJuneLike(string variant = "valid") =>
        Build(JuneSpec() with { Variant = variant });

    public static byte[] BuildAugustLike(string variant = "valid") =>
        Build(AugustSpec() with { Variant = variant });

    private static FnbChequeStatementSpec BuildSpec(DateOnly periodStart,
                                                    DateOnly periodEnd,
                                                    DateOnly statementDate,
                                                    int creditCount,
                                                    int debitCount,
                                                    bool stamped)
    {
        int totalRows = creditCount + debitCount;
        int spanDays = periodEnd.DayNumber - periodStart.DayNumber + 1;
        FnbChequeRowSpec?[] rows = new FnbChequeRowSpec?[totalRows];

        DateOnly DateAt(int index)
        {
            int maxOffset = spanDays - 1;
            int offset = index == 0
                ? Math.Min(1, maxOffset)
                : Math.Min(maxOffset, 1 + (int)Math.Floor(index * (double)(spanDays - 2) / Math.Max(1, totalRows - 1)));

            return periodStart.AddDays(offset);
        }

        static string DayMonth(DateOnly value) => value.ToString("dd MMM", CultureInfo.InvariantCulture);

        // A synthetic fee pair, a fee without a label and a card purchase whose
        // primary description is rendered only as an image in the source shape.
        DateOnly feeDate = DateAt(8);
        rows[8] = new FnbChequeRowSpec(DayMonth(feeDate), null, null, -6_900);
        rows[9] = new FnbChequeRowSpec(DayMonth(feeDate), null, null, 6_900);
        rows[10] = new FnbChequeRowSpec(DayMonth(DateAt(10)), null, null, -62_500);
        DateOnly cardDate = DateAt(25);
        rows[25] = new FnbChequeRowSpec(
            DayMonth(cardDate),
            null,
            $"SYNTHCARD {cardDate.AddDays(-2).ToString("dd MMM", CultureInfo.InvariantCulture)}",
            -22_068);

        int creditsRemaining = creditCount - 1;
        int debitsRemaining = debitCount - 3;
        List<int> openSlots = Enumerable.Range(0, totalRows).Where(index => rows[index] is null).ToList();
        HashSet<int> creditSlots = [];
        for (int creditIndex = 0; creditIndex < creditsRemaining; creditIndex++)
        {
            int slot = openSlots[(int)Math.Round((creditIndex + 0.5) * openSlots.Count / creditsRemaining) % openSlots.Count];
            while (!creditSlots.Add(slot))
            {
                slot = openSlots[(openSlots.IndexOf(slot) + 1) % openSlots.Count];
            }
        }

        int creditNumber = 0;
        int debitNumber = 0;
        for (int index = 0; index < totalRows; index++)
        {
            if (rows[index] is not null)
            {
                continue;
            }
            DateOnly date = DateAt(index);
            string dayMonth = DayMonth(date);
            if (creditSlots.Contains(index))
            {
                creditNumber++;
                long amount = 12_500_00 + creditNumber * 10_000_00;
                rows[index] = new FnbChequeRowSpec(
                    dayMonth,
                    $"Synthetic Credit {creditNumber:D2}",
                    null,
                    amount);
            }
            else
            {
                debitNumber++;
                long amount = -(10_000 + (debitNumber * 3_137 % 9_000_000));
                string? secondary = debitNumber % 4 == 0
                    ? $"SYNTHCARD {date.AddDays(-2).ToString("dd MMM", CultureInfo.InvariantCulture)}"
                    : null;
                rows[index] = new FnbChequeRowSpec(
                    dayMonth,
                    $"Synthetic Purchase {debitNumber:D2}",
                    secondary,
                    amount);
            }
        }
        if (creditsRemaining != creditNumber || debitsRemaining != debitNumber)
        {
            throw new InvalidOperationException("synthetic row allocation mismatch");
        }

        return new FnbChequeStatementSpec(
            periodStart,
            periodEnd,
            statementDate,
            rows.Select(row => row!).ToArray(),
            stamped,
            "valid");
    }

    public static byte[] Build(FnbChequeStatementSpec spec)
    {
        bool badDate = spec.Variant == "bad-date";
        bool badAmount = spec.Variant == "bad-amount";
        bool badPageMarker = spec.Variant == "bad-page-marker";
        bool badTotals = spec.Variant == "bad-totals";
        bool droppedRow = spec.Variant == "dropped-row";
        bool missingClosing = spec.Variant == "missing-closing";
        bool missingPage = spec.Variant == "missing-page";
        bool missingPeriod = spec.Variant == "missing-period";
        bool missingTransactions = spec.Variant == "missing-transactions";
        bool unknownLine = spec.Variant == "unknown-line";
        bool wrongProduct = spec.Variant == "wrong-product";
        bool outOfPeriod = spec.Variant == "out-of-period-date";

        int page1Count = Math.Min(25, spec.Rows.Count);
        int remainingAfterPage1 = spec.Rows.Count - page1Count;
        int page2Count = Math.Min(60, remainingAfterPage1);
        int page3Count = remainingAfterPage1 - page2Count;
        int transactionPages = page3Count > 0 ? 3 : 2;
        bool separateClosingPage = spec.SeparateClosingPage;
        int totalPages = separateClosingPage ? transactionPages + 1 : 3;

        long printedCreditCents = spec.Rows.Where(row => row.AmountCents > 0).Sum(row => row.AmountCents);
        long printedDebitCents = spec.Rows.Where(row => row.AmountCents < 0).Sum(row => -row.AmountCents);
        int printedCreditCount = spec.Rows.Count(row => row.AmountCents > 0);
        int printedDebitCount = spec.Rows.Count(row => row.AmountCents < 0);
        if (badTotals)
        {
            printedCreditCount++;
            printedDebitCents++;
        }

        string productTitle = wrongProduct ? "FNB OTHER ACCOUNT" : "FNB Fusion Private Wealth Acc";
        string footerProduct = wrongProduct ? "FNB OTHER ACCOUNT" : "FNB FUSION PRIVATE WEALTH ACC";

        List<PdfText> legalText =
        [
            new(13.7, 700, "Please contact us within 30 days from your statement date, should you wish to query an entry."),
            new(13.7, 688, "On 29 May 2026, the Prime Lending Rate changed to 10.50%. This may impact the rate on any facilities."),
            new(13.7, 676, "First National Bank, a division of FirstRand Bank Limited. An Authorised Financial Services Provider."),
        ];

        List<PdfText> pageOne = [];
        AddLine(pageOne, 20, 756, $"{productTitle} : {AccountCanary}");
        AddLine(pageOne, 20, 744, HolderCanary);
        AddLine(pageOne, 20, 732, AddressCanary);
        AddLine(pageOne, 20, 720, "Synthetic Bank Address");
        if (spec.Stamped)
        {
            AddLine(pageOne, 420, 700, "FNB VERIFICATION STAMP");
            AddLine(pageOne, 420, 688, $"VODS Reference: {ReferenceCanary}");
            AddLine(pageOne, 420, 676, "Verification Date: 12 January 2026");
        }
        if (!missingPeriod)
        {
            AddLine(pageOne, 330, 600, $"Statement Period : {FormatPeriodDate(spec.PeriodStart)} to {FormatPeriodDate(spec.PeriodEnd)}");
            AddLine(pageOne, 400, 588, $"Statement Date : {FormatPeriodDate(spec.StatementDate)}");
        }
        AddLine(pageOne, 20, 552, "Statement Balances");
        AddLine(pageOne, 20, 540, "Opening Balance 1,000.00Dr Service Fees 0.00");
        AddLine(pageOne, 20, 528, "Closing Balance 1,000.00Dr Cash Deposit Fees 0.00");
        AddLine(pageOne, 20, 516, "Total VAT (ZAR) 0.00Dr Other Fees 0.00");

        int renderedRowCount = droppedRow ? spec.Rows.Count - 1 : spec.Rows.Count;
        if (!missingTransactions)
        {
            AddTableHeading(pageOne, 462);
            AddTableHeader(pageOne, 448, 439, 430);
            double y = 416;
            for (int index = 0; index < page1Count && index < renderedRowCount; index++)
            {
                AddRow(pageOne, y, spec.Rows[index], index == 0 && badDate, index == 0 && badAmount, index == 0 && outOfPeriod);
                y -= 9.8;
            }
        }
        AddFooter(pageOne, 1, totalPages, spec.StatementDate, footerProduct, badPageMarker);
        bool pageOneHasClosing = page1Count == spec.Rows.Count && !missingTransactions;

        List<List<PdfText>> pages = [pageOne];
        if (!missingPage)
        {
            for (int pageNumber = 2; pageNumber <= totalPages; pageNumber++)
            {
                List<PdfText> page = [];
                int startIndex = pageNumber == 2 ? page1Count : page1Count + page2Count;
                int pageRowCount = pageNumber == 2 ? page2Count : (pageNumber == 3 ? page3Count : 0);
                bool hasRows = pageRowCount > 0 && pageNumber <= transactionPages;
                bool closingPage = separateClosingPage && pageNumber == totalPages;
                bool hasClosing = !separateClosingPage && hasRows && pageNumber == transactionPages && !missingTransactions;
                bool legalOnly = !hasRows && !closingPage && !(pageNumber == 2 && pageOneHasClosing);
                if (hasRows)
                {
                    double headingY = pageNumber == 2 ? 821.8 : 732.0;
                    double accruedY = pageNumber == 2 ? 808.2 : 718.5;
                    double primaryY = pageNumber == 2 ? 799.0 : 709.2;
                    double chargesY = pageNumber == 2 ? 790.5 : 700.7;
                    double rowStartY = pageNumber == 2 ? 776.1 : 686.5;
                    AddTableHeading(page, headingY);
                    AddTableHeader(page, accruedY, primaryY, chargesY);
                    double y = rowStartY;
                    for (int local = 0; local < pageRowCount; local++)
                    {
                        int index = startIndex + local;
                        if (index < renderedRowCount)
                        {
                            bool firstRendered = index == 0;
                            AddRow(page, y, spec.Rows[index], firstRendered && badDate, firstRendered && badAmount, firstRendered && outOfPeriod);
                        }
                        if (unknownLine && pageNumber == 2 && local == 0)
                        {
                            AddLine(page, 37.7, y - 5, "Unexpected table line");
                        }
                        y -= 9.8;
                    }
                    if (hasClosing && !missingClosing)
                    {
                        double closingY = y + 9.8 - 14;
                        AddClosingAndTurnover(
                            page,
                            closingY,
                            printedCreditCount,
                            printedCreditCents,
                            printedDebitCount,
                            printedDebitCents);
                        if (pageNumber == 3)
                        {
                            foreach (PdfText legal in legalText)
                            {
                                page.Add(legal with { Y = closingY - 80 - (700 - legal.Y) * 2 });
                            }
                        }
                    }
                }
                else if (closingPage)
                {
                    double closingY = 820.0;
                    if (!missingClosing)
                    {
                        AddClosingAndTurnover(
                            page,
                            closingY,
                            printedCreditCount,
                            printedCreditCents,
                            printedDebitCount,
                            printedDebitCents);
                    }
                    foreach (PdfText legal in legalText)
                    {
                        page.Add(legal with { Y = closingY - 78 - (700 - legal.Y) * 2 });
                    }
                }
                else if (legalOnly)
                {
                    foreach (PdfText legal in legalText)
                    {
                        page.Add(legal);
                    }
                }
                AddFooter(page, pageNumber, totalPages, spec.StatementDate, footerProduct, badPageMarker);
                pages.Add(page);
            }
        }

        if (pageOneHasClosing)
        {
            AddClosingAndTurnover(
                pageOne,
                416 - (page1Count - 1) * 9.8 - 14,
                printedCreditCount,
                printedCreditCents,
                printedDebitCount,
                printedDebitCents);
        }

        MinimalPdfBuilder builder = new();
        for (int index = 0; index < pages.Count; index++)
        {
            if (index == 0 && spec.Stamped)
            {
                builder.AddPage(pages[index], 1, 20, 20);
            }
            else
            {
                builder.AddPage(pages[index], PageWidth, PageHeight);
            }
        }

        return builder.Build();
    }

    private static void AddTableHeading(List<PdfText> page, double y)
    {
        AddLine(page, 11.3, y, "Transactions in RAND (ZAR)");
    }

    private static void AddTableHeader(List<PdfText> page, double accruedY, double primaryY, double chargesY)
    {
        AddLine(page, 548.4, accruedY, "Accrued");
        AddLine(page, 16.1, primaryY, "Date");
        AddLine(page, 208.6, primaryY, "Description");
        AddLine(page, 436.8, primaryY, "Amount");
        AddLine(page, 498.7, primaryY, "Balance");
        AddLine(page, 554.2, primaryY, "Bank");
        AddLine(page, 548.2, chargesY, "Charges");
    }

    private static void AddRow(List<PdfText> page,
                               double y,
                               FnbChequeRowSpec row,
                               bool badDate,
                               bool badAmount,
                               bool outOfPeriod)
    {
        string[] parts = row.DayMonth.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string day = outOfPeriod ? "09" : badDate ? "31" : parts[0];
        string month = outOfPeriod ? "Dec" : badDate ? "Feb" : parts[1];
        AddLine(page, 12.2, y, day, 6.5);
        AddLine(page, 21.4, y, month, 6.5);
        if (row.PrimaryDescription is not null)
        {
            AddLine(page, 37.7, y, row.PrimaryDescription, 6.5);
        }
        if (row.SecondaryDescription is not null)
        {
            AddLine(page, 309.1, y, row.SecondaryDescription, 6.5);
        }
        if (badAmount)
        {
            AddLine(page, 443.5, y, "12.3x", 6.5);
        }
        else
        {
            AddLine(page, 443.5, y, FormatAmount(row.AmountCents), 6.5);
        }
        AddLine(page, 500, y, "123,456.78", 6.5);
    }

    private static void AddClosingAndTurnover(List<PdfText> page,
                                              double y,
                                              int creditCount,
                                              long creditCents,
                                              int debitCount,
                                              long debitCents)
    {
        AddLine(page, 45.4, y, "Closing Balance");
        AddLine(page, 500, y, "123,456.78Dr");
        AddLine(page, 102.5, y - 19, "Turnover for Statement Period");
        AddLine(page, 103.9, y - 29, $"No. Credit Transactions {creditCount} {FormatUnsigned(creditCents)}Cr");
        AddLine(page, 103.9, y - 39, $"No. Debit Transactions {debitCount} {FormatUnsigned(debitCents)}Dr");
    }

    private static void AddFooter(List<PdfText> page,
                                  int pageNumber,
                                  int pageCount,
                                  DateOnly statementDate,
                                  string product,
                                  bool badPageMarker)
    {
        string marker = badPageMarker && pageNumber == 2
            ? $"Page 4 of {pageCount}"
            : $"Page {pageNumber} of {pageCount}";
        AddLine(page, 16.3, 63, marker);
        AddLine(page, 16.3, 53, "Delivery Method F1 R06");
        AddLine(page, 16.3, 43, "Branch Number Account Number Date DDA");
        AddLine(page, 16.3, 33, $"585 {AccountCanary} {statementDate.ToString("yyyy/MM/dd", CultureInfo.InvariantCulture)} {product}");
        AddLine(page, 16.3, 21, FooterCanary);
        AddLine(page, 560, 80, "R999");
    }

    private static string FormatPeriodDate(DateOnly value) =>
        value.ToString("dd MMMM yyyy", CultureInfo.InvariantCulture);

    private static string FormatAmount(long cents)
    {
        string magnitude = FormatUnsigned(Math.Abs(cents));

        return cents > 0 ? magnitude + "Cr" : magnitude;
    }

    private static string FormatUnsigned(long cents)
    {
        long magnitude = Math.Abs(cents);
        string integerPart = (magnitude / 100).ToString(CultureInfo.InvariantCulture);
        string fraction = (magnitude % 100).ToString("00", CultureInfo.InvariantCulture);
        var groups = new List<string>();
        for (int end = integerPart.Length; end > 0; end -= 3)
        {
            int start = Math.Max(0, end - 3);
            groups.Insert(0, integerPart[start..end]);
        }

        return string.Join(",", groups) + "." + fraction;
    }

    private static void AddLine(List<PdfText> page, double x, double y, string text, double? fontSize = null)
    {
        if (text.Length > 0)
        {
            page.Add(new PdfText(x, y, text, fontSize ?? (text.Length > 30 ? 7 : 8)));
        }
    }
}
