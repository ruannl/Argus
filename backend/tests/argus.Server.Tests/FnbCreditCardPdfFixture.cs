using System.Globalization;

namespace argus.Server.Tests;

/// <summary>
/// Synthetic FNB Private Wealth credit-card PDF fixtures. Every value is
/// generated for tests; no real statement, card, merchant or amount is used.
/// </summary>
public static class FnbCreditCardPdfFixture
{
    private const double PageWidth = 595.2;
    private const double PageHeight = 841.92;

    public sealed record FnbCardRowSpec(
        string DayMonth,
        string? PrimaryDescription,
        string? SecondaryDescription,
        long AmountCents,
        bool BudgetActivity = false,
        string? ForeignAmount = null);

    public sealed record FnbCardGroupSpec(
        string MaskedCard,
        IReadOnlyList<FnbCardRowSpec> Rows);

    public sealed record FnbCardStatementSpec(
        DateOnly StatementDate,
        DateOnly PaymentDueDate,
        long OpeningCents,
        IReadOnlyList<FnbCardGroupSpec> Groups,
        IReadOnlyList<FnbCardRowSpec> AccountRows,
        string Variant = "valid");

    public static byte[] BuildAprilLike(string variant = "valid")
    {
        var groups = new List<FnbCardGroupSpec>
        {
            new("4000 00** **** 0001", [
                new("09 Mar", "Synthetic Market", "Synthetic Place", -1_234),
                new("09 Mar", "Synthetic Grocer", "Synthetic Place", -4_567),
                new("09 Mar", "Synthetic Grocer", "Synthetic Place", 890),
                new("07 Apr", "Synthetic Loan", "Ref Alpha", 500_000),
                new("07 Apr", "Synthetic Loan", "Ref Alpha", -500_000),
                new("07 Apr", "Synthetic Utility", "Ref Beta", -123_456),
            ]),
            new("4000 00** **** 0002", [
                new("09 Mar", null, "Synthetic Bill", -10_089, ForeignAmount: "5.85"),
                new("09 Mar", null, "Synthetic Province", -10_700),
            ]),
        };
        var accountRows = new List<FnbCardRowSpec>
        {
            new("26 Mar", null, null, -4_000),
            new("07 Apr", null, null, 420),
            new("07 Apr", null, null, -950),
            new("07 Apr", "Synthetic Interest", null, -30_000),
            new("01 Apr", "Payment - Thank You", null, 1_000_000),
        };

        return Build(new FnbCardStatementSpec(
            new DateOnly(2026, 4, 7),
            new DateOnly(2026, 4, 30),
            5_000_000,
            groups,
            accountRows,
            variant));
    }

    public static byte[] BuildMayLike(string variant = "valid")
    {
        var cardOneRows = new List<FnbCardRowSpec>();
        string[] dates =
        [
            "17 Apr", "18 Apr", "18 Apr", "19 Apr", "19 Apr", "19 Apr", "20 Apr", "21 Apr", "21 Apr",
            "22 Apr", "22 Apr", "25 Apr", "02 May", "04 May", "05 May", "05 May", "06 May",
        ];
        for (int index = 0; index < dates.Length; index++)
        {
            cardOneRows.Add(new FnbCardRowSpec(
                dates[index],
                $"Synthetic Merchant {index + 1:D2}",
                $"Synthetic Place {index + 1:D2}",
                -(1_000 + index * 137)));
        }

        var cardTwoRows = new List<FnbCardRowSpec>
        {
            new("06 Apr", "Synthetic Earlier", "Synthetic Place", -1_990),
            new("09 Apr", "Synthetic Service", "Synthetic Place", -2_750),
            new("09 Apr", null, "Synthetic Bill", -1_106, ForeignAmount: "6.43"),
            new("14 Apr", "Synthetic Shop", "Synthetic Place", -1_040),
            new("16 Apr", "Synthetic Cafe", "Synthetic Place", -360),
            new("17 Apr", "Synthetic Market", "Synthetic Place", -1_062),
            new("18 Apr", "Synthetic Grocer", "Synthetic Place", -2_009),
            new("19 Apr", "Synthetic Bakery", "Synthetic Place", -600),
            new("19 Apr", "Synthetic Coffee", "Synthetic Place", -1_530),
            new("02 May", "Synthetic Braai", "Synthetic Place", -500),
        };

        var groups = new List<FnbCardGroupSpec>
        {
            new("4000 00** **** 0001", cardOneRows),
            new("4000 00** **** 0002", cardTwoRows),
        };
        var accountRows = new List<FnbCardRowSpec>
        {
            new("07 May", "Synthetic Interest", null, -33_322),
            new("30 Apr", "Payment - Thank You", null, 5_432_100),
        };

        return Build(new FnbCardStatementSpec(
            new DateOnly(2026, 5, 7),
            new DateOnly(2026, 6, 1),
            8_000_000,
            groups,
            accountRows,
            variant));
    }

    public static byte[] Build(FnbCardStatementSpec spec)
    {
        bool budgetSummary = spec.Variant == "budget-summary";
        bool budgetRow = spec.Variant == "budget-row";
        bool badCardTotal = spec.Variant == "bad-card-total";
        bool badClosing = spec.Variant == "bad-closing";
        bool badDate = spec.Variant == "bad-date";
        bool badAmount = spec.Variant == "bad-amount";
        bool missingPage = spec.Variant == "missing-page";
        bool missingTransactions = spec.Variant == "missing-transactions";
        bool badPageMarker = spec.Variant == "bad-page-marker";
        bool rightMarginCode = spec.Variant == "right-margin";

        var allRows = spec.Groups.SelectMany(group => group.Rows).Concat(spec.AccountRows).ToList();
        long signed = allRows.Sum(row => row.AmountCents);
        long used = spec.Groups.Sum(group => -group.Rows.Sum(row => row.AmountCents));
        long closing = spec.OpeningCents - signed;
        long payments = spec.AccountRows.Where(row => row.AmountCents > 0).Sum(row => row.AmountCents);

        List<PdfText> pageOne = [];
        AddLine(pageOne, 62, 710, "SYNTHETIC CANARY HOLDER");
        AddLine(pageOne, 62, 698, "1 CANARY STREET");
        AddLine(pageOne, 142, 603, "FNB PRIVATE WEALTH CREDIT CARD 4000 0000 0000 0000");
        AddLine(pageOne, 432, 660, "Statement No.: CANARY-0099");
        AddLine(pageOne, 432, 633, $"Statement Date {spec.StatementDate.ToString("dd MMM yyyy", CultureInfo.InvariantCulture)}");
        AddLine(pageOne, 432, 622, $"Payment Due Date {spec.PaymentDueDate.ToString("dd MMM yyyy", CultureInfo.InvariantCulture)}");
        AddLine(pageOne, 517, 667, "Page 1 of 2");
        AddLine(pageOne, 289, 582, "Account Summary");
        AddLine(pageOne, 403, 586, "Straight");
        AddLine(pageOne, 499, 586, "Budget");
        AddLine(pageOne, 405, 574, "Facility");
        AddLine(pageOne, 499, 574, "Facility");

        AddSummaryLine(pageOne, 563, "Limit", (100_000_00, false), (0, false));
        AddSummaryLine(pageOne, 552, "Opening Balance", (spec.OpeningCents, false), budgetSummary ? (10_00, false) : (0, false));
        AddSummaryLine(pageOne, 539, "Used", (used, false), (0, false));
        AddSummaryLine(pageOne, 527, "Goods & Services", (used, false), (0, false));
        AddSummaryLine(pageOne, 516, "Cash / Transfers Out", (0, false), (0, false));
        AddSummaryLine(pageOne, 505, "Account Payments", (0, false), null);
        AddSummaryLine(pageOne, 494, "Fuel", (0, false), null);
        AddSummaryLine(pageOne, 484, "Spares & Repairs", (0, false), (0, false));
        AddSummaryLine(pageOne, 468, "Interest / Fees", (345_30, false), (0, false));
        AddSummaryLine(pageOne, 457, "Adjustments", (0, false), (0, false));
        AddSummaryLine(pageOne, 446, "Budget Instalments", (0, false), (0, false));
        AddSummaryLine(pageOne, 435, "Payments Received", (payments, true), (0, false));
        AddSummaryLine(pageOne, 419, "Closing Balance", (closing, false), (0, false));
        AddSummaryLine(pageOne, 403, "Available Balance", (0, false), (0, false));
        AddSummaryLine(pageOne, 393, "Overdue Amount", (0, false), null);
        AddLine(pageOne, 281, 365, "To Be Debited To Your Account");
        AddAmountTokens(pageOne, 365, (payments, false), 455, 470, 470);
        if (rightMarginCode)
        {
            AddLine(pageOne, 140, 419, "Travel & Accom.");
            AddLine(pageOne, 140, 403, "1 Other 112");
            AddLine(pageOne, 140, 393, "61 Retail 456");
        }

        if (missingPage)
        {
            MinimalPdfBuilder missingBuilder = new();
            missingBuilder.AddPage(pageOne, PageWidth, PageHeight);
            return missingBuilder.Build();
        }

        List<PdfText> pageTwo = [];
        AddLine(pageTwo, 20, 744, "FNB PRIVATE WEALTH CREDIT CARD 4000 0000 0000 0000");
        AddLine(pageTwo, 427, 744, badPageMarker ? "Page 3 of 2" : rightMarginCode ? "Page2 of 2" : "Page 2 of 2");
        if (!missingTransactions)
        {
            AddLine(pageTwo, 28, 698, "Tran");
            AddLine(pageTwo, 329, 698, "Straight");
            AddLine(pageTwo, 410, 698, "Budget");
            AddLine(pageTwo, 139, 693, "Transaction Details");
            AddLine(pageTwo, 28, 687, "Date");
            AddLine(pageTwo, 330, 687, "Facility");
            AddLine(pageTwo, 410, 687, "Facility");

            double y = 669;
            AddLine(pageTwo, 59, y, "Opening Balance");
            AddAmountTokens(pageTwo, y, (spec.OpeningCents, false), 329, 344, 329);
            y -= 12;

            bool injectedBadDate = false;
            bool injectedBadAmount = false;
            bool injectedBudgetRow = false;
            foreach (FnbCardGroupSpec group in spec.Groups)
            {
                AddLine(pageTwo, 59, y, $"Card No. {group.MaskedCard}");
                y -= 10.5;
                foreach (FnbCardRowSpec row in group.Rows)
                {
                    AddCardRow(pageTwo, y, row, budgetRow && !injectedBudgetRow, badDate && !injectedBadDate, badAmount && !injectedBadAmount);
                    injectedBudgetRow |= budgetRow;
                    injectedBadDate |= badDate;
                    injectedBadAmount |= badAmount;
                    y -= 10.5;
                    if (row.ForeignAmount is not null)
                    {
                        AddLine(pageTwo, 77, y, $"Foreign Amount: {row.ForeignAmount}");
                        y -= 10.5;
                    }
                }

                long groupTotal = -group.Rows.Sum(row => row.AmountCents);
                if (badCardTotal)
                {
                    groupTotal += 1;
                }
                AddLine(pageTwo, 59, y, "Card Total");
                AddAmountTokens(pageTwo, y, (groupTotal, false), 329, 344, 329);
                y -= 10.5;
            }

            foreach (FnbCardRowSpec row in spec.AccountRows)
            {
                AddCardRow(pageTwo, y, row, budgetRow && !injectedBudgetRow, false, false);
                injectedBudgetRow |= budgetRow;
                y -= 10.5;
                if (row.ForeignAmount is not null)
                {
                    AddLine(pageTwo, 77, y, $"Foreign Amount: {row.ForeignAmount}");
                    y -= 10.5;
                }
            }

            long printedClosing = badClosing ? closing + 1 : closing;
            AddLine(pageTwo, 59, y, "Closing Balance");
            AddAmountTokens(pageTwo, y, (printedClosing, false), 329, 344, 329);
            AddLine(pageTwo, 436, y, "0.00");
            if (rightMarginCode)
            {
                // Right-margin control glyphs outside the transaction table:
                // one group above Closing Balance and one on the same line.
                AddLine(pageTwo, 560, y + 4.2, "C");
                AddLine(pageTwo, 560, y, "FS");
                AddLine(pageTwo, 560, y - 5.0, "Z");
            }
            y -= 25;
            AddLine(pageTwo, 76, y, "First National Bank, a division of FirstRand Bank Limited.");
            AddLine(pageTwo, 112, y - 10, "An Authorised Financial Services and Credit Provider (NCRCP20).");
        }

        MinimalPdfBuilder builder = new();
        builder.AddPage(pageOne, PageWidth, PageHeight);
        builder.AddPage(pageTwo, PageWidth, PageHeight);
        return builder.Build();
    }

    private const string BudgetRowMarker = "25.00";

    private static void AddCardRow(List<PdfText> page,
                                   double y,
                                   FnbCardRowSpec row,
                                   bool budgetActivity,
                                   bool badDate,
                                   bool badAmount)
    {
        string[] parts = row.DayMonth.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string day = badDate ? "31" : parts[0];
        string month = badDate ? "Feb" : parts[1];
        AddLine(page, 22, y, day);
        AddLine(page, 35, y, month);
        if (row.PrimaryDescription is not null)
        {
            AddLine(page, 59, y, row.PrimaryDescription);
        }
        if (row.SecondaryDescription is not null)
        {
            AddLine(page, 227, y, row.SecondaryDescription);
        }
        bool isCredit = row.AmountCents > 0;
        long magnitude = Math.Abs(row.AmountCents);
        if (badAmount)
        {
            AddLine(page, 347, y, "12.3x");
        }
        else
        {
            AddAmountTokens(page, y, (magnitude, isCredit), 329, 344, 329);
        }
        if (budgetActivity)
        {
            AddLine(page, 436, y, BudgetRowMarker);
        }
    }

    private static void AddSummaryLine(List<PdfText> page,
                                       double y,
                                       string label,
                                       (long Cents, bool Credit) straight,
                                       (long Cents, bool Credit)? budget)
    {
        AddLine(page, 283, y, label);
        AddAmountTokens(page, y, straight, 415, 433, 433);
        if (budget is not null)
        {
            AddAmountTokens(page, y, budget.Value, 534, 534, 534);
        }
    }

    private static void AddAmountTokens(List<PdfText> page,
                                        double y,
                                        (long Cents, bool Credit) amount,
                                        double firstX,
                                        double secondX,
                                        double singleX)
    {
        string display = FormatAmount(amount.Cents, amount.Credit);
        if (display.Contains(' ', StringComparison.Ordinal))
        {
            string[] groups = display.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            AddLine(page, firstX, y, groups[0]);
            AddLine(page, secondX, y, string.Join(string.Empty, groups.Skip(1)));
        }
        else
        {
            AddLine(page, singleX, y, display);
        }
    }

    private static string FormatAmount(long cents, bool credit)
    {
        long magnitude = Math.Abs(cents);
        string integerPart = (magnitude / 100).ToString(CultureInfo.InvariantCulture);
        string fraction = (magnitude % 100).ToString("00", CultureInfo.InvariantCulture);
        var grouped = new List<string>();
        for (int end = integerPart.Length; end > 0; end -= 3)
        {
            int start = Math.Max(0, end - 3);
            grouped.Insert(0, integerPart[start..end]);
        }
        string result = string.Join(" ", grouped) + "." + fraction;
        return credit ? result + "Cr" : result;
    }

    private static void AddLine(List<PdfText> page, double x, double y, string text)
    {
        if (text.Length > 0)
        {
            page.Add(new PdfText(x, y, text));
        }
    }
}
