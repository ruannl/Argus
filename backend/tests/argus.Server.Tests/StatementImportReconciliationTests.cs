using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using argus.Server.Data;
using argus.Server.Imports;
using argus.Server.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;

namespace argus.Server.Tests;

public sealed class StatementImportReconciliationTests(KitFactory factory, ITestOutputHelper output) : TransactionTestBase(factory)
{
    private const string ImportsPath = "/v1/finance/imports";
    private const string ReviewsPath = "/v1/finance/imports/reviews";

    private static int Version(JsonElement review) =>
        (review.TryGetProperty("summary", out JsonElement summary) ? summary : review).GetProperty("version").GetInt32();

    private static string Hash(JsonElement review) =>
        (review.TryGetProperty("summary", out JsonElement summary) ? summary : review).GetProperty("summary_hash").GetString()!;

    private static JsonElement[] Rows(JsonElement review) =>
        review.GetProperty("page").GetProperty("rows").EnumerateArray().ToArray();

    private static ImportDecision Decide(ImportReviewRowRecord row,
                                         bool? skip = null,
                                         bool? overrideValue = null,
                                         string? withinFileState = null,
                                         string? withinFileGroup = null,
                                         string? withinFileAction = null,
                                         Guid? category = null,
                                         bool hasCategory = false,
                                         bool? keepWithoutDescription = null,
                                         string? description = null,
                                         bool? replaceExistingDescription = null,
                                         Guid? replaceTransactionId = null,
                                         string? action = null,
                                         Guid? target = null) =>
        new(row.RowId, skip, overrideValue, withinFileState, withinFileGroup, withinFileAction, null, category, hasCategory, false,
            keepWithoutDescription, description, replaceExistingDescription, replaceTransactionId, action, target);

    // Equal labels denote the same event, independently of text, date and matcher output.
    private sealed record Item(string Label, int Day, long Cents, string Text, bool Missing = false, string? Stable = null)
    {
        public DateOnly Date => new(2026, Day / 100, Day % 100);
        public string Amount => (Cents / 100m).ToString("F2", CultureInfo.InvariantCulture);

        public ParsedStatementRow Parsed(int index)
        {
            Dictionary<string, string?> raw = new() { ["date"] = Date.ToString("dd MMM yyyy", CultureInfo.InvariantCulture), ["description"] = Text, ["amount"] = Amount };
            (string display, string normalized, _, _) = StatementText.NormalizeDescription(Text);

            return new(Guid.NewGuid(), index + 2, 1, index + 1, raw, Date, display, normalized, Cents, [], Missing ? [ValidationCodes.DescriptionUnavailable] : [], Stable == null ? null : "trusted", Stable);
        }
    }

    private static Item[] FileRows(string run, bool pdf)
    {
        Item[] shared =
        [
            new("F1", 331, -1200, "NORTH ORCHARD"),
            new("F2", 331, -2350, pdf ? "MINT MARKET" : "POS KJ17"),
            new("F3", 331, -800, pdf ? "" : "LAMP KIOSK", pdf),
            new("F4", pdf ? 401 : 331, -3900, "ARROW CAFE"),
        ];

        return run switch
        {
            "F" or "D-race" or "E-support" or "E-owner" => shared,
            "P" or "P-default" => pdf ? [.. shared, new("P2", 420, -1700, "P2")] : [new("P1", 310, -1000, "P1"), .. shared],
            "A" or "A-skip" or "D-remove" or "D-keep" or "D-skip" => [new("A1", 402, -500, pdf ? "CAFE CUP REF A" : "CUP CAFE EAST"), new(pdf ? "B2" : "A2", 402, -500, pdf ? "CAFE CUP REF B" : "CUP CAFE WEST")],
            "S" or "C" => pdf ? [new("S1", 505, -900, "TIDE SNACK POS AB"), new("S2", 505, -900, "TIDE SNACK POS CD")] : [new("S1", 505, -900, "TIDE SNACK")],
            "R" or "S-exact" => [new("R1", 402, -500, "CUP"), new("R2", 402, -500, "CUP")],
            "T" => [new("T1", 403, -2100, pdf ? "POS CEDAR SHOP MAIN STREET TERMINAL CARD PURCHASE" : "CEDAR SHOP"), new("T2", 404, -1300, pdf ? "TERMINAL 83" : "GREEN STALL", pdf)],
            "O" => [new("O1", 412, -1100, "PAPER WORKS"), new(pdf ? "O3" : "O2", 414, -600, pdf ? "CORNER CAFE" : "FAIR STALL")],
            "D-retry" or "D-add" or "D-abandon" => [shared[1]],
            _ when run.StartsWith('X') => [new(pdf && run != "X31/03" ? "control" : "X", pdf ? 401 : 331, -3900, pdf ? $"ARROW CAFE {run[1..]}" : "ARROW CAFE")],
            _ => throw new ArgumentOutOfRangeException(nameof(run)),
        };
    }

    private StatementImportStore Store => Factory.Services.GetRequiredService<StatementImportStore>();

    private async Task<ImportReviewDetail> Prepare(string session,
                                                   FinanceAuthority authority,
                                                   Guid account,
                                                   Item[] rows,
                                                   bool pdf,
                                                   string run,
                                                   CorrectionSource? correction = null)
    {
        (DateOnly start, DateOnly end) = run switch
        {
            "P" or "P-default" => pdf ? (new(2026, 3, 31), new(2026, 4, 30)) : (new(2026, 3, 1), new(2026, 4, 1)),
            "O" => (new(2026, 4, 10), new(2026, 4, 20)),
            "S" or "C" => (new(2026, 5, 1), new(2026, 5, 31)),
            _ => (new DateOnly(2026, 3, 1), new DateOnly(2026, 4, 30)),
        };
        if (rows.Any(r => r.Missing || r.Stable != null))
        {
            ParsedStatement parsed = new(pdf ? StatementFormat.FnbChequePdf : StatementFormat.GenericCsv, rows.Select((r, i) => r.Parsed(i)).ToArray(), start, end, new Dictionary<string, string>(), [], []);

            return await Store.CreateReviewAsync(authority, account, pdf ? StatementSourceKind.FnbChequePdf : StatementSourceKind.GenericCsv, new ParserConfig(), start, end, parsed, correction: correction);
        }

        byte[] file;
        if (pdf)
        {
            List<PdfText> words = [new(40, 800, "Date"), new(100, 800, "Description"), new(300, 800, "Payments"), new(400, 800, "Deposits"), new(470, 800, "Bank"), new(500, 800, "fees"), new(530, 800, "Balance")];
            int y = 760;
            foreach (Item item in rows)
            {
                words.Add(new(40, y, item.Date.ToString("dd MMM yyyy", CultureInfo.InvariantCulture)));
                words.Add(new(100, y, item.Text));
                words.Add(new(item.Cents < 0 ? 300 : 400, y, item.Amount.TrimStart('-')));
                y -= 18;
            }
            MinimalPdfBuilder builder = new();
            builder.AddPage(words);
            file = builder.Build();
        }
        else
        {
            file = Encoding.UTF8.GetBytes("Date,Description,Amount\n" + string.Concat(rows.Select(r => $"{r.Date:yyyy-MM-dd},{r.Text},{r.Amount}\n")));
            if (run == "R-crlf")
            {
                file = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(file).Replace("\n", "\r\n", StringComparison.Ordinal));
            }
        }
        string options = Json(new
        {
            correction = correction == null ? null : new { id = correction.Id, version = correction.Version },
            financial_account_id = account,
            source_kind = pdf ? "standard_bank_pdf" : "generic_csv",
            start_date = start,
            end_date = end,
            currency = "ZAR",
            confirm_zar = true,
            parser_config = pdf ? null : new
            {
                format = "generic",
                header_line = 1,
                delimiter = ",",
                date_format = "yyyy-MM-dd",
                decimal_separator = ".",
                thousands_separator = "none",
                amount_mode = "signed",
                date_column = 0,
                description_column = 1,
                amount_column = 2,
                direction = "normal",
            },
        });
        HttpResponseMessage response = await SendAsync(MultipartPost("/v1/finance/imports/reviews", file, options, session: session));
        if (response.StatusCode == HttpStatusCode.Conflict && correction != null)
        {
            Assert.Equal(ImportErrorCodes.ReviewStale, (await BodyAsync(response)).GetProperty("error").GetString());
            throw new ImportStoreException(ImportErrorCodes.ReviewStale);
        }
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        JsonElement body = await BodyAsync(response);
        Guid id = body.GetProperty("summary").GetProperty("id").GetGuid();
        ImportReviewDetail review = await Store.GetReviewAsync(authority, id, 1, 50);
        Assert.Equal(review.Summary.Reconciliation!.Pairs, body.GetProperty("summary").GetProperty("reconciliation").GetProperty("pairs").GetInt32());
        Assert.Equal(rows.Select(r => (r.Date, r.Cents, r.Text)), review.Page.Rows.Select(r => (r.TransactionDate!.Value, r.AmountCents!.Value, r.Description)));

        return review;
    }

    private async Task<ImportReviewSummaryRecord> Classify(FinanceAuthority authority,
                                                          ImportReviewDetail review,
                                                          Guid expense,
                                                          bool skipLast = false,
                                                          Guid? tag = null)
    {
        ImportReviewSummaryRecord summary = review.Summary;
        if (summary.WithinFilePendingCount > 0)
        {
            ImportReviewRowRecord row = review.Page.Rows[0];
            summary = await Store.PatchReviewAsync(authority, summary.Id, summary.Version, [new(row.RowId, null, null, null, row.WithinFileGroup, "keep_all", null, null, false, false)], null);
            review = await Store.GetReviewAsync(authority, summary.Id, 1, 50);
        }
        ImportDecision[] decisions = review.Page.Rows.Where(r => !r.Skip).Select(r => new ImportDecision(
            r.RowId, skipLast && r == review.Page.Rows[^1] ? true : null, null, null, null, null, tag is Guid id ? [id] : null, expense, true, false,
            r.Warnings.Contains(ValidationCodes.DescriptionUnavailable) ? true : null)).ToArray();

        return decisions.Length == 0 ? summary : await Store.PatchReviewAsync(authority, summary.Id, summary.Version, decisions, null);
    }

    private Task<ImportCommitResult> Commit(FinanceAuthority authority, ImportReviewSummaryRecord summary) => Store.CommitReviewAsync(authority, summary.Id, summary.Version, summary.SummaryHash);

    private async Task<string> Money(string session, int month)
    {
        DateOnly start = new(2026, month, 1);
        string body = Json(new { view = "overview", period = new { mode = "custom", start_date = start, end_date = start.AddMonths(1).AddDays(-1) } });
        HttpResponseMessage response = await SendAsync(Post("/v1/finance/reports/query", body, session: session));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        JsonElement current = (await BodyAsync(response)).GetProperty("current");
        string query = Json(new { filters = new { start_date = start, end_date = start.AddMonths(1).AddDays(-1), visibility = "visible" }, page_size = 100 });
        HttpResponseMessage list = await SendAsync(Post("/v1/finance/transactions/query", query, session: session));
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        JsonElement money = (await BodyAsync(list)).GetProperty("money_totals");
        if (current.ValueKind == JsonValueKind.Null)
        {
            Assert.Equal(0, money.GetProperty("included_count").GetInt64());
        }
        else
        {
            JsonElement report = current.GetProperty("money");
            Assert.Equal(money.GetProperty("included_count").GetInt64(), report.GetProperty("included_count").GetInt64());
            Assert.Equal(money.GetProperty("money_out").GetString(), report.GetProperty("money_out").GetString());
        }

        return $"{money.GetProperty("included_count")}/{money.GetProperty("money_out").GetString()}";
    }

    public static IEnumerable<object[]> Cases()
    {
        foreach (string run in new[] { "F", "P", "P-default", "A", "A-skip", "T", "O", "X31/03", "X30/02", "X30/03", "X31/03 30/03", "E-owner", "E-support" })
        {
            yield return [run, false];
            yield return [run, true];
        }
        foreach (string run in new[] { "S", "S-exact", "R", "C", "D-retry", "D-remove", "D-add", "D-keep", "D-skip", "D-race", "D-abandon" })
        {
            yield return [run, false];
        }
    }

    private void Measure(string run, ImportReviewDetail review)
    {
        Assert.All(review.Page.Rows, row => Assert.Equal(row.NearCandidateTotal, row.NearCandidates.Length));
        string[] warnings = review.Page.Rows.Select(row => string.Join("+", row.NearCandidates.Select(c => c.Source == "existing" ? c.Description : "incoming"))).ToArray();
        ReconciliationCounts counts = review.Summary.Reconciliation!;
        output.WriteLine($"{run}: warnings [{string.Join("|", warnings)}], offers={counts.Candidates}/{counts.Singles}/{counts.Ambiguous}/{counts.Pairs}, " +
            $"exact={counts.Exact}, confirmed={counts.Confirmed}, pending={counts.Pending}");
    }

    private static byte[] CsvBytes(params Item[] rows) =>
        Encoding.UTF8.GetBytes("Date,Description,Amount\n" + string.Concat(rows.Select(r => $"{r.Date:yyyy-MM-dd},{r.Text},{r.Amount}\n")));

    private static byte[] StandardPdfBytes(params Item[] rows)
    {
        List<PdfText> words = [new(40, 800, "Date"), new(100, 800, "Description"), new(300, 800, "Payments"), new(400, 800, "Deposits"), new(470, 800, "Bank"), new(500, 800, "fees"), new(530, 800, "Balance")];
        int y = 760;
        foreach (Item item in rows)
        {
            words.Add(new(40, y, item.Date.ToString("dd MMM yyyy", CultureInfo.InvariantCulture)));
            words.Add(new(100, y, item.Text));
            words.Add(new(item.Cents < 0 ? 300 : 400, y, item.Amount.TrimStart('-')));
            y -= 18;
        }
        MinimalPdfBuilder builder = new();
        builder.AddPage(words);

        return builder.Build();
    }

    private static Dictionary<string, object?> GenericConfig(int? stableColumn = null, string? sourceNamespace = null) => new()
    {
        ["format"] = "generic",
        ["header_line"] = 1,
        ["delimiter"] = ",",
        ["date_format"] = "yyyy-MM-dd",
        ["decimal_separator"] = ".",
        ["thousands_separator"] = "none",
        ["amount_mode"] = "signed",
        ["date_column"] = 0,
        ["description_column"] = 1,
        ["amount_column"] = 2,
        ["direction"] = "normal",
        ["stable_id_column"] = stableColumn,
        ["source_namespace"] = sourceNamespace,
    };

    private static string Options(Guid account,
                                  string sourceKind,
                                  DateOnly start,
                                  DateOnly end,
                                  object? parserConfig = null,
                                  CorrectionSource? correction = null,
                                  string? sourceFilename = null) =>
        Json(new
        {
            correction = correction == null ? null : new { id = correction.Id, version = correction.Version },
            financial_account_id = account,
            source_kind = sourceKind,
            source_filename = sourceFilename,
            parser_config = parserConfig,
            start_date = start,
            end_date = end,
            currency = "ZAR",
            confirm_zar = true,
        });

    private async Task<HttpResponseMessage> PostReviewAsync(string session, byte[] file, string options) =>
        await SendAsync(MultipartPost("/v1/finance/imports/reviews", file, options, session: session));

    [Theory]
    [InlineData("account")]
    [InlineData("foreign")]
    [InlineData("credit")]
    [InlineData("ids")]
    [InlineData("amount")]
    [InlineData("week")]
    public async Task HardNegatives(string run)
    {
        (string session, Guid customer) = await NewCustomerAsync();
        FinanceAuthority authority = new(customer, Tokens.HashToken(session));
        Guid account = await CreateAccountAsync(session);
        Item debit = new("N1", 405, -2000, "KIOSK", Stable: run is "ids" or "amount" ? "one" : null);
        ImportReviewDetail original = await Prepare(session, authority, account, [debit], false, run);
        await Commit(authority, await Classify(authority, original, (await DefaultCategoriesAsync(session)).ExpenseCategoryId));
        if (run == "foreign")
        {
            (session, customer) = await NewCustomerAsync();
            authority = new(customer, Tokens.HashToken(session));
        }
        if (run is "foreign" or "account")
        {
            account = await CreateAccountAsync(session, "Other");
        }
        Item incoming = debit with
        {
            Label = "N2",
            Cents = run switch { "amount" => -2100, "credit" => 2000, _ => -2000 },
            Day = run == "week" ? 412 : 405,
            Stable = run == "ids" ? "two" : debit.Stable,
        };
        ImportReviewDetail review = await Prepare(session, authority, account, [incoming], true, run);
        Measure(run, review);
        Assert.Equal(0, review.Summary.SuppressedCount);
        Assert.Equal(0, review.Summary.Reconciliation!.Pairs);
        await Commit(authority, await Classify(authority, review, (await DefaultCategoriesAsync(session)).ExpenseCategoryId));
        output.WriteLine($"{run} {await Money(session, 4)}");
    }

    private static ImportDecision Choose(ImportReviewRowRecord row, string action, Guid? target = null) =>
        new(row.RowId, null, null, null, null, null, null, null, false, false, ReconciliationAction: action, MatchTarget: target);

    [Fact]
    public async Task HttpComparisonFilterDoesNotChangeAnyDecisionOrVersion()
    {
        (string session, Guid customer) = await NewCustomerAsync();
        FinanceAuthority authority = new(customer, Tokens.HashToken(session));
        Guid account = await CreateAccountAsync(session);
        Item saved = new("S", 402, -500, "CUP CAFE");
        ImportReviewDetail first = await Prepare(session, authority, account, [saved], false, "F");
        await Commit(authority, await Classify(authority, first, (await DefaultCategoriesAsync(session)).ExpenseCategoryId));

        Item match = new("M", 402, -500, "CUP CAFE WEST");
        Item separate = new("D", 402, -500, "CUP CAFE EAST");
        Item unmatched = new("U", 403, -900, "BOOK STORE");
        ImportReviewDetail second = await Prepare(session, authority, account, [match, separate, unmatched], true, "F");
        Assert.Equal(2, second.Summary.Reconciliation!.Candidates);
        ImportReviewRowRecord matchRow = second.Page.Rows.Single(row => row.Description == match.Text);
        ImportReviewRowRecord separateRow = second.Page.Rows.Single(row => row.Description == separate.Text);
        ImportReviewSummaryRecord ready = await Store.PatchReviewAsync(authority, second.Summary.Id, second.Summary.Version,
            [Choose(matchRow, "match", Assert.Single(matchRow.Reconciliation!.Edges).Id), Choose(separateRow, "separate")], null);

        string reviewPath = $"{ReviewsPath}/{second.Summary.Id}";
        JsonElement filtered = await BodyAsync(await SendAsync(Get($"{reviewPath}?comparison=exclude", session: session)));
        JsonElement[] filteredRows = Rows(filtered);
        Assert.Single(filteredRows);
        Assert.Equal("BOOK STORE", filteredRows[0].GetProperty("description").GetString());
        Assert.Equal(1, filtered.GetProperty("page").GetProperty("total").GetInt32());

        JsonElement queried = await BodyAsync(await SendAsync(Post($"{reviewPath}/query", Json(new { comparison = "exclude" }), session: session)));
        Assert.Single(Rows(queried));
        Assert.Equal(1, queried.GetProperty("page").GetProperty("total").GetInt32());

        JsonElement all = await BodyAsync(await SendAsync(Get(reviewPath, session: session)));
        Assert.Equal(3, Rows(all).Length);
        Assert.Equal(ready.Version, Version(all));
        Assert.Equal(ready.SummaryHash, Hash(all));
        Assert.Equal("match", Rows(all).Single(row => row.GetProperty("description").GetString() == match.Text).GetProperty("reconciliation").GetProperty("action").GetString());
        Assert.Equal("separate", Rows(all).Single(row => row.GetProperty("description").GetString() == separate.Text).GetProperty("reconciliation").GetProperty("action").GetString());

        HttpResponseMessage invalidGet = await SendAsync(Get($"{reviewPath}?comparison=include", session: session));
        Assert.Equal(HttpStatusCode.BadRequest, invalidGet.StatusCode);
        Assert.Equal(ImportErrorCodes.InvalidRequest, await ErrorKindAsync(invalidGet));
        HttpResponseMessage invalidQuery = await SendAsync(Post($"{reviewPath}/query", Json(new { comparison = "include" }), session: session));
        Assert.Equal(HttpStatusCode.BadRequest, invalidQuery.StatusCode);
        Assert.Equal(ImportErrorCodes.InvalidRequest, await ErrorKindAsync(invalidQuery));

        HttpResponseMessage removed = await SendAsync(Patch(reviewPath, Json(new
        {
            expected_review_version = ready.Version,
            exclude_comparison_matches = true,
        }), session: session));
        Assert.Equal(HttpStatusCode.BadRequest, removed.StatusCode);
        Assert.Equal(ImportErrorCodes.InvalidRequest, await ErrorKindAsync(removed));

        HttpResponseMessage mixed = await SendAsync(Patch(reviewPath, Json(new
        {
            expected_review_version = ready.Version,
            decisions = new[] { new { row_id = separateRow.RowId, skip = true } },
            exclude_comparison_matches = true,
        }), session: session));
        Assert.Equal(HttpStatusCode.BadRequest, mixed.StatusCode);
        Assert.Equal(ImportErrorCodes.InvalidRequest, await ErrorKindAsync(mixed));
        JsonElement after = await BodyAsync(await SendAsync(Get(reviewPath, session: session)));
        Assert.Equal(all.GetRawText(), after.GetRawText());
    }

    [Fact]
    public async Task HttpComparisonFilterKeepsOffPageRowsAndRejectsOverLimitDecisions()
    {
        (string session, Guid customer) = await NewCustomerAsync();
        FinanceAuthority authority = new(customer, Tokens.HashToken(session));
        Guid account = await CreateAccountAsync(session);
        Item[] owners = Enumerable.Range(1, 201).Select(i => new Item($"S{i}", 402, -i, $"SAVED {i}", Stable: $"S{i}")).ToArray();
        ImportReviewDetail first = await Prepare(session, authority, account, owners, false, "F");
        await Commit(authority, first.Summary);

        Item[] copies = owners.Select(item => item with { Text = $"INCOMING {item.Label}", Stable = null, Missing = true }).ToArray();
        ImportReviewDetail incoming = await Prepare(session, authority, account, copies, true, "F");
        Assert.Equal(201, incoming.Summary.Reconciliation!.Singles);
        string path = $"{ReviewsPath}/{incoming.Summary.Id}";
        JsonElement hidden = await BodyAsync(await SendAsync(Post($"{path}/query", Json(new { comparison = "exclude" }), session: session)));
        Assert.Empty(Rows(hidden));
        JsonElement firstPage = await BodyAsync(await SendAsync(Get($"{path}?page=1&page_size=200", session: session)));
        JsonElement secondPage = await BodyAsync(await SendAsync(Get($"{path}?page=2&page_size=200", session: session)));
        Assert.Equal(200, Rows(firstPage).Length);
        Assert.Single(Rows(secondPage));
        Assert.False(Rows(secondPage)[0].GetProperty("skip").GetBoolean());

        HttpResponseMessage overLimit = await SendAsync(Patch(path, Json(new
        {
            expected_review_version = incoming.Summary.Version,
            decisions = Rows(firstPage).Concat(Rows(secondPage)).Select(row => new { row_id = row.GetProperty("row_id").GetGuid(), reconciliation_action = "skip" }).ToArray(),
        }), session: session));
        Assert.Equal(HttpStatusCode.BadRequest, overLimit.StatusCode);
        Assert.Equal(ImportErrorCodes.ProcessingLimit, await ErrorKindAsync(overLimit));
        HttpResponseMessage removed = await SendAsync(Patch(path, Json(new { expected_review_version = incoming.Summary.Version, exclude_comparison_matches = true }), session: session));
        Assert.Equal(HttpStatusCode.BadRequest, removed.StatusCode);
        Assert.Equal(ImportErrorCodes.InvalidRequest, await ErrorKindAsync(removed));
        JsonElement after = await BodyAsync(await SendAsync(Get($"{path}?page=2&page_size=200", session: session)));
        Assert.Equal(Version(secondPage), Version(after));
        Assert.Equal(Hash(secondPage), Hash(after));
        Assert.False(Rows(after)[0].GetProperty("skip").GetBoolean());
    }

    [Theory]
    [InlineData("arrow 31/03 cafe", "arrow cafe", "incoming_date_clue")]
    [InlineData("arrow cafe", "31/03/2026 arrow cafe", "existing_date_clue")]
    [InlineData("arrow cafe 31/03/2025", "arrow cafe", null)]
    [InlineData("arrow cafe 0031/03", "arrow cafe", null)]
    [InlineData("arrow cafe 31/03", "other cafe", null)]
    [InlineData("arrow cafe 31/03", "arrow cafe 30/03", null)]
    [InlineData("arrow cafe 31/03 30/03", "arrow cafe", null)]
    [InlineData("arrow cafe 31/03", "arrow cafe 31/03", "adjacent_text")]
    public void TextClueIsSymmetricAndDoesNotRewriteIdentity(string left, string right, string? reason)
    {
        DateOnly march = new(2026, 3, 31);
        DateOnly april = march.AddDays(1);
        Item item = new("test", 401, -3900, left);
        ParsedStatementRow row = item.Parsed(0);
        string key = StatementIdentity.ComputeIdentityKey(april, -3900, row.NormalizedDescription);
        string fingerprint = StatementIdentity.ComputeStatementFingerprint([row], march, april);
        bool existing = reason == "existing_date_clue";
        Assert.Equal(reason, StatementReconciliationPolicy.Reason(existing ? march : april, left, existing ? april : march, right, false));
        Assert.Null(StatementReconciliationPolicy.Reason(april, left, march, right, true));
        Assert.Null(StatementReconciliationPolicy.Reason(april.AddDays(1), left, march, right, false));
        Assert.Equal(key, StatementIdentity.ComputeIdentityKey(april, -3900, row.NormalizedDescription));
        Assert.Equal(fingerprint, StatementIdentity.ComputeStatementFingerprint([row], march, april));
        Assert.Null(StatementReconciliationPolicy.Reason(new(2026, 4, 6), "a 05/04", new(2026, 4, 5), "a", false));
        Assert.Null(StatementReconciliationPolicy.Reason(new(2026, 4, 4), "a 03/04", new(2026, 4, 3), "a", false));
        Assert.Null(StatementReconciliationPolicy.Reason(new(2026, 4, 1), "a 01/04", new(2026, 3, 31), "a", false));
        Assert.Equal("same_day", StatementReconciliationPolicy.Reason(new(2026, 4, 1), "a 31/03", new(2026, 4, 1), "a", false));
        Assert.Null(StatementReconciliationPolicy.Reason(new(2026, 4, 1), "a 31/03/26", new(2026, 3, 31), "a", false));
        Assert.Equal("incoming_date_clue", StatementReconciliationPolicy.Reason(new(2027, 1, 1), "a 31/12", new(2026, 12, 31), "a", false));
        Assert.Equal(2, StatementReconciliationPolicy.Neighbours(DateOnly.MinValue).Count());
        Assert.Equal(2, StatementReconciliationPolicy.Neighbours(DateOnly.MaxValue).Count());
    }

    private sealed class FailAfterEvidence : IImportFaultInjector
    {
        public void OnStep(string step)
        {
            if (step == "reconciliation_saved") throw new InvalidOperationException("synthetic rollback");
        }
    }

    private sealed class CancelAfterReceipt(CancellationTokenSource cancellation) : IImportFaultInjector
    {
        public void OnStep(string step)
        {
            if (step == "receipt_inserted") cancellation.Cancel();
        }
    }

    [Fact]
    public async Task HttpDecisionsAreVersionBoundPrivateAndReplayable()
    {
        (string session, Guid customer) = await NewCustomerAsync();
        FinanceAuthority authority = new(customer, Tokens.HashToken(session));
        Guid account = await CreateAccountAsync(session);
        ImportReviewDetail original = await Prepare(session, authority, account, FileRows("X31/03", false), false, "X31/03");
        await Commit(authority, await Classify(authority, original, (await DefaultCategoriesAsync(session)).ExpenseCategoryId));
        ImportReviewDetail later = await Prepare(session, authority, account, FileRows("X31/03", true), true, "X31/03");
        Guid row = later.Page.Rows[0].RowId;
        string path = $"/v1/finance/imports/reviews/{later.Summary.Id}";
        string query = Json(new { candidate_row_id = row, expected_review_version = 1, page = 1 });
        (string foreign, _) = await NewCustomerAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(Post($"{path}/query", query, session: foreign))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(Post($"{path}/query", query))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(Post($"{path}/query", Json(new { candidate_row_id = row, expected_review_version = 1, pending_only = true }), session: session))).StatusCode);
        HttpResponseMessage page = await SendAsync(Post($"{path}/query", query, session: session));
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        JsonElement candidate = (await BodyAsync(page)).GetProperty("items")[0];
        Assert.Equal("incoming_date_clue", candidate.GetProperty("reason").GetString());
        Assert.Equal("ARROW CAFE", candidate.GetProperty("description").GetString());
        Guid target = candidate.GetProperty("id").GetGuid();
        string body = Json(new { expected_review_version = 1, decisions = new[] { new { row_id = row, reconciliation_action = "match", match_target = target } } });
        HttpResponseMessage chosen = await SendAsync(Patch(path, body, session: session));
        Assert.Equal(HttpStatusCode.OK, chosen.StatusCode);
        JsonElement summary = await BodyAsync(chosen);
        Assert.Equal(1, summary.GetProperty("reconciliation").GetProperty("confirmed").GetInt32());
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(Post($"{path}/query", query, session: session))).StatusCode);
        string commit = Json(new { expected_review_version = 2, confirmed_summary_hash = summary.GetProperty("summary_hash").GetString() });
        foreach (HttpStatusCode status in new[] { HttpStatusCode.Created, HttpStatusCode.OK })
        {
            HttpResponseMessage response = await SendAsync(Post($"{path}/commit", commit, session: session));
            Assert.Equal(status, response.StatusCode);
            JsonElement result = await BodyAsync(response);
            Assert.Equal(status == HttpStatusCode.OK, result.GetProperty("replayed").GetBoolean());
            Assert.Equal(1, result.GetProperty("statement").GetProperty("reconciliation").GetProperty("confirmed").GetInt32());
            Assert.DoesNotContain(target.ToString(), result.GetRawText());
        }
        Assert.Equal("1/39.00", await Money(session, 3));
        Assert.Equal("0/0.00", await Money(session, 4));
    }

    [Fact]
    public async Task SixthTargetCompetesWithDateClueAndRollbackPreservesChoices()
    {
        (string session, Guid customer) = await NewCustomerAsync();
        FinanceAuthority authority = new(customer, Tokens.HashToken(session));
        Guid account = await CreateAccountAsync(session);
        Guid expense = (await DefaultCategoriesAsync(session)).ExpenseCategoryId;
        Item[] first = [.. FileRows("X31/03", false), .. Enumerable.Range(1, 5).Select(n => new Item($"extra{n}", 401, -3900, $"OTHER {n}"))];
        ImportReviewDetail owner = await Prepare(session, authority, account, first, false, "X31/03");
        await Commit(authority, await Classify(authority, owner, expense));
        Item[] second = [.. FileRows("X31/03", true), new("other", 401, -3900, "ARROW CAFE")];
        ImportReviewDetail later = await Prepare(session, authority, account, second, true, "X31/03");
        Guid id = later.Summary.Id;
        ImportReviewRowRecord row = later.Page.Rows[0];
        ImportReviewRowRecord competitor = later.Page.Rows[1];
        Assert.Equal(2, later.Summary.Reconciliation!.Pending);
        Assert.Equal(12, later.Summary.Reconciliation.Pairs);
        Assert.Contains(row.Reconciliation!.Edges, e => e.Reason == "incoming_date_clue");
        CandidatePage page = await Store.CandidatesAsync(authority, id, row.RowId, 1, 2);
        Guid target = Assert.Single(page.Items).Id;
        string queryPath = $"/v1/finance/imports/reviews/{id}/query";
        JsonElement sixth = await BodyAsync(await SendAsync(Post(queryPath, Json(new { candidate_row_id = row.RowId, expected_review_version = 1, page = 2 }), session: session)));
        Assert.Equal(target, sixth.GetProperty("items")[0].GetProperty("id").GetGuid());
        Assert.Equal(6, page.Total);
        await Assert.ThrowsAsync<ImportStoreException>(() => Store.PatchReviewAsync(authority, id, 1, [Choose(row, "match", Guid.NewGuid())], null));
        await Assert.ThrowsAsync<ImportStoreException>(() => Store.PatchReviewAsync(authority, id, 1, [Choose(row, "match", target) with { Skip = true }], null));
        await Assert.ThrowsAsync<ImportStoreException>(() => Store.PatchReviewAsync(authority, id, 1, [Choose(row, "match", target), Choose(competitor, "match", target)], null));
        ImportReviewSummaryRecord chosen = await Store.PatchReviewAsync(authority, id, 1, [Choose(row, "match", target)], null);
        Assert.True(Assert.Single((await Store.CandidatesAsync(authority, id, competitor.RowId, chosen.Version, 2)).Items).Occupied);
        await Assert.ThrowsAsync<ImportStoreException>(() => Store.CandidatesAsync(authority, id, competitor.RowId, 1, 1));
        Assert.Single((await Store.GetReviewAsync(authority, id, 1, 1, pendingOnly: true)).Page.Rows);
        JsonElement pending = await BodyAsync(await SendAsync(Post(queryPath, Json(new { pending_only = true, page_size = 1 }), session: session)));
        Assert.Equal(competitor.RowId, pending.GetProperty("page").GetProperty("rows")[0].GetProperty("row_id").GetGuid());
        ImportReviewSummaryRecord ready = await Store.PatchReviewAsync(authority, id, chosen.Version, [Choose(competitor, "separate")], null);
        ready = await Store.PatchReviewAsync(authority, id, ready.Version, [new(competitor.RowId, null, null, null, null, null, null, expense, true, false)], null);
        Assert.Equal(1, ready.Reconciliation!.Confirmed);
        StatementImportStore broken = new(new FailAfterEvidence(), Factory.Services.GetRequiredService<IDbContextFactory<ArgusDbContext>>(), Factory.Services.GetRequiredService<IImportReviewReadObserver>());
        await Assert.ThrowsAsync<InvalidOperationException>(() => broken.CommitReviewAsync(authority, id, ready.Version, ready.SummaryHash));
        Assert.Equal(0, await CountRowsAsync("statement_reconciliations"));
        Assert.Equal(1, await CountRowsAsync("statement_imports"));
        Assert.Equal(6, await CountRowsAsync("transactions"));
        ImportCommitResult committed = await Commit(authority, ready);
        Assert.True((await Commit(authority, ready)).Replayed);
        Assert.Equal(2, committed.Summary.ActiveDecisions);
        Assert.Contains((await Store.GetStatementAsync(authority, committed.Summary.Id, 1, 50)).Evidence!, d => d.Target == target);
    }

    [Fact]
    public async Task ExactReservationRemainsStableAcrossRefreshAndCommit()
    {
        (string session, Guid customer) = await NewCustomerAsync();
        FinanceAuthority authority = new(customer, Tokens.HashToken(session));
        Guid account = await CreateAccountAsync(session);
        Guid expense = (await DefaultCategoriesAsync(session)).ExpenseCategoryId;
        Item[] first = FileRows("R", false);
        ImportReviewDetail owner = await Prepare(session, authority, account, first, false, "R");
        await Commit(authority, await Classify(authority, owner, expense));
        ImportReviewDetail review = await Prepare(session, authority, account, [first[0], first[1] with { Text = "OTHER" }], true, "R");
        Guid target = Assert.Single(review.Page.Rows[1].Reconciliation!.Edges).Id;
        Assert.NotEqual(Assert.Single(review.Page.Rows[0].MatchingTransactionIds), target);
        ImportReviewSummaryRecord chosen = await Store.PatchReviewAsync(authority, review.Summary.Id, 1, [Choose(review.Page.Rows[1], "match", target)], null);
        await ExecuteSqlAsync("UPDATE transactions SET updated_at = updated_at WHERE occurrence_index = 1");
        ImportReviewSummaryRecord ready = await Store.RefreshReviewAsync(authority, chosen.Id, chosen.Version);
        Assert.Equal(target, (await Store.GetReviewAsync(authority, chosen.Id, 1, 50)).Page.Rows[1].Reconciliation!.Target);
        Assert.Equal(2, (await Commit(authority, ready)).Summary.SuppressedCount);
    }

    [Fact]
    [Trait("Category", "Performance")]
    public async Task LargeReceiptAndEvidenceRemainBoundedAndCancellationDoesNotWrite()
    {
        (string session, Guid customer) = await NewCustomerAsync();
        FinanceAuthority authority = new(customer, Tokens.HashToken(session));
        Guid account = await CreateAccountAsync(session);
        Item[] originals = Enumerable.Range(1, 2_000).Select(i => new Item($"{i}", 331, -i, $"SHOP {i}", Stable: $"{i}")).ToArray();
        ImportReviewDetail owner = await Prepare(session, authority, account, originals, false, "large");
        ImportCommitResult result = await Commit(authority, owner.Summary);
        Assert.Equal(2_000, result.Summary.ImportedCount);
        Assert.True((await Commit(authority, owner.Summary)).Replayed);
        Item[] copies = originals.Select((item, i) => item with { Stable = null, Missing = i < 200, Text = i < 200 ? "" : item.Text }).ToArray();
        ImportReviewDetail review = await Prepare(session, authority, account, copies, true, "large");
        Assert.Equal(200, review.Summary.Reconciliation!.Pairs);
        Assert.Equal(1_800, review.Summary.Reconciliation.Exact);
        ImportReviewDetail firstPage = await Store.GetReviewAsync(authority, review.Summary.Id, 1, 200);
        ImportDecision[] decisions = firstPage.Page.Rows.Select(r => Choose(r, "match", Assert.Single(r.Reconciliation!.Edges).Id) with { KeepWithoutDescription = true }).ToArray();
        ImportReviewSummaryRecord ready = await Store.PatchReviewAsync(authority, review.Summary.Id, 1, decisions, null);
        Assert.InRange(ready.PayloadBytes, 1, ImportLimits.MaxOpenReviewPayloadBytes);
        output.WriteLine($"Review payload: {review.Summary.PayloadBytes} bytes before, {ready.PayloadBytes} bytes after 200 choices.");
        using CancellationTokenSource cancelled = new();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Store.CommitReviewAsync(authority, ready.Id, ready.Version, ready.SummaryHash, cancelled.Token));
        using CancellationTokenSource inFlight = new();
        StatementImportStore interrupted = new(new CancelAfterReceipt(inFlight), Factory.Services.GetRequiredService<IDbContextFactory<ArgusDbContext>>(), Factory.Services.GetRequiredService<IImportReviewReadObserver>());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => interrupted.CommitReviewAsync(authority, ready.Id, ready.Version, ready.SummaryHash, inFlight.Token));
        Assert.True(inFlight.IsCancellationRequested);
        Assert.Equal(1, await CountRowsAsync("statement_imports"));
        Assert.Equal(1, await CountRowsAsync("import_commit_receipts"));
        Assert.Equal(0, await CountRowsAsync("statement_reconciliations"));
        Assert.Equal(2_000, await CountRowsAsync("transactions"));
        Assert.Equal(ready.SummaryHash, (await Store.GetReviewAsync(authority, ready.Id, 1, 1)).Summary.SummaryHash);
        Assert.Equal(200, (await Commit(authority, ready)).Summary.Reconciliation!.Confirmed);
        Assert.True((await Commit(authority, ready)).Replayed);
        Assert.Equal(2_000, await CountRowsAsync("transactions"));
        Assert.Equal(200, await CountRowsAsync("statement_reconciliations"));
    }

    [Fact]
    public async Task DenseComparisonLimitDoesNotPersistPartialReview()
    {
        (string session, Guid customer) = await NewCustomerAsync();
        FinanceAuthority authority = new(customer, Tokens.HashToken(session));
        Guid account = await CreateAccountAsync(session);
        Item[] dense = Enumerable.Range(1, 710).Select(i => new Item($"{i}", 405, -1000, $"ITEM{i}", Stable: $"{i}")).ToArray();
        ImportStoreException failure = await Assert.ThrowsAsync<ImportStoreException>(() => Prepare(session, authority, account, dense, false, "dense"));
        Assert.Equal(ImportErrorCodes.ProcessingLimit, failure.Error);
        Assert.Equal(0, await CountRowsAsync("import_reviews"));
    }

    [Fact]
    public async Task ReorderedFileRequiresReaffirmationAndCannotTransferChoices()
    {
        (string session, Guid customer) = await NewCustomerAsync();
        FinanceAuthority authority = new(customer, Tokens.HashToken(session));
        Guid account = await CreateAccountAsync(session);
        Guid expense = (await DefaultCategoriesAsync(session)).ExpenseCategoryId;
        Item[] second = FileRows("S", true);
        ImportReviewDetail original = await Prepare(session, authority, account, FileRows("S", false), false, "S");
        await Commit(authority, await Classify(authority, original, expense));
        ImportReviewDetail review = await Prepare(session, authority, account, second, true, "S");
        Guid target = Assert.Single(review.Page.Rows[0].Reconciliation!.Edges).Id;
        ImportReviewSummaryRecord ready = await Store.PatchReviewAsync(authority, review.Summary.Id, 1,
            [Choose(review.Page.Rows[0], "match", target), Choose(review.Page.Rows[1], "skip")], null);
        ImportCommitResult saved = await Commit(authority, ready);
        ImportReviewDetail reordered = await Prepare(session, authority, account, [second[1], second[0]], true, "S");
        Assert.Equal(2, reordered.Summary.Reconciliation!.Pending);
        Assert.Equal("skip", reordered.Page.Rows[0].Reconciliation!.Previous);
        Assert.Equal("match", reordered.Page.Rows[1].Reconciliation!.Previous);
        Assert.All(reordered.Page.Rows, r => Assert.Null(r.Reconciliation!.Target));
        ImportReviewDetail third = await Prepare(session, authority, account, [second[0] with { Text = "TIDE SNACK POS EF" }], true, "S");
        Assert.Null(third.Page.Rows[0].Reconciliation!.Previous);
        Assert.Equal(1, third.Summary.ImportedCount);
        ImportReviewDetail correction = await Prepare(session, authority, account, second, true, "S", new(saved.Summary.Id, saved.Summary.Version));
        ImportReviewSummaryRecord replacing = await Store.PatchReviewAsync(authority, correction.Summary.Id, 1,
            [Choose(correction.Page.Rows[0], "skip"), Choose(correction.Page.Rows[1], "skip")], true);
        Assert.Equal(ImportErrorCodes.NoIncludedRows, (await Assert.ThrowsAsync<ImportStoreException>(() => Commit(authority, replacing))).Error);
        Assert.Equal(2, (await Store.GetStatementAsync(authority, saved.Summary.Id, 1, 50)).Summary.ActiveDecisions);
        replacing = await Store.PatchReviewAsync(authority, replacing.Id, replacing.Version, [Choose(correction.Page.Rows[0], "match", target)], null);
        await Store.SetStatementVisibilityAsync(authority, saved.Summary.Id, true, saved.Summary.Version, 0, true);
        Assert.Equal(ImportErrorCodes.ReviewStale, (await Assert.ThrowsAsync<ImportStoreException>(() => Commit(authority, replacing))).Error);
    }

    [Fact]
    public async Task SupportControlsOnlyItsCoverageAndConflictingHistoryNeverSelectsATarget()
    {
        (string session, Guid customer) = await NewCustomerAsync();
        FinanceAuthority authority = new(customer, Tokens.HashToken(session));
        Guid account = await CreateAccountAsync(session);
        Guid expense = (await DefaultCategoriesAsync(session)).ExpenseCategoryId;
        async Task<long> AprilCoverage()
        {
            string body = Json(new { view = "overview", period = new { mode = "custom", start_date = "2026-04-01", end_date = "2026-04-30" } });
            HttpResponseMessage response = await SendAsync(Post("/v1/finance/reports/query", body, session: session));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

            return (await BodyAsync(response)).GetProperty("coverage").GetProperty("current").GetProperty("covered_days").GetInt64();
        }
        Item first = new("original", 331, -3900, "ARROW CAFE");
        Item second = new("copy", 401, -3900, "ARROW CAFE 31/03");
        ImportReviewDetail original = await Prepare(session, authority, account, [first], false, "P");
        await Commit(authority, await Classify(authority, original, expense));
        Assert.Equal(1, await AprilCoverage());
        Item[] file = [second, second with { Text = "ARROW CAFE" }];
        async Task<ImportReviewDetail> Upload() => await Prepare(session, authority, account, file, true, "P");
        ImportReviewDetail later = await Upload();
        Guid target = Assert.Single(later.Page.Rows[0].Reconciliation!.Edges).Id;
        async Task<ImportStatementSummary> Confirm(ImportReviewDetail review, int index)
        {
            ImportReviewSummaryRecord chosen = await Store.PatchReviewAsync(authority, review.Summary.Id, 1,
                [Choose(review.Page.Rows[index], "match", target), Choose(review.Page.Rows[1 - index], "skip")], index == 1);

            return (await Commit(authority, chosen)).Summary;
        }
        ImportStatementSummary support = await Confirm(later, 0);
        Assert.Equal(30, await AprilCoverage());
        support = await Store.SetStatementVisibilityAsync(authority, support.Id, true, support.Version, 0, true);
        Assert.Equal(1, await AprilCoverage());
        Assert.Equal("1/39.00", await Money(session, 3));
        await Store.SetStatementVisibilityAsync(authority, support.Id, false, support.Version, 0, true);
        Assert.Equal(30, await AprilCoverage());
        await Confirm(await Upload(), 1);
        ImportReviewDetail conflicting = await Upload();
        Assert.Equal(2, conflicting.Summary.Reconciliation!.Pending);
        Assert.All(conflicting.Page.Rows, row =>
        {
            Assert.Equal("conflict", row.Reconciliation!.Previous);
            Assert.Null(row.Reconciliation.Target);
        });
    }

    [Fact]
    public async Task ConflictingSkipAndWithinFileKeepLeaveReviewUnchanged()
    {
        (string session, Guid customer) = await NewCustomerAsync();
        FinanceAuthority authority = new(customer, Tokens.HashToken(session));
        Guid account = await CreateAccountAsync(session);
        Guid expense = (await DefaultCategoriesAsync(session)).ExpenseCategoryId;
        ImportReviewDetail first = await Prepare(session, authority, account, FileRows("S", false), false, "S");
        await Commit(authority, await Classify(authority, first, expense));
        Item copy = FileRows("S", true)[0];
        ImportReviewDetail review = await Prepare(session, authority, account, [copy, copy], true, "S");
        ImportReviewRowRecord match = review.Page.Rows[0];
        ImportReviewRowRecord other = review.Page.Rows[1];
        Assert.NotNull(other.WithinFileGroup);
        ImportReviewSummaryRecord classified = await Classify(authority, review, expense);
        ImportReviewSummaryRecord ready = await Store.PatchReviewAsync(authority, classified.Id, classified.Version,
            [Choose(match, "match", Assert.Single(match.Reconciliation!.Edges).Id) with { WithinFileState = "keep" }], null);
        ImportReviewDetail before = await Store.GetReviewAsync(authority, ready.Id, 1, 50);
        HttpResponseMessage refused = await SendAsync(Patch($"{ReviewsPath}/{ready.Id}", Json(new
        {
            expected_review_version = ready.Version,
            decisions = new[] { new { row_id = other.RowId, reconciliation_action = "skip", within_file_state = "keep" } },
        }), session: session));
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal(ImportErrorCodes.InvalidRequest, await ErrorKindAsync(refused));
        ImportReviewDetail after = await Store.GetReviewAsync(authority, ready.Id, 1, 50);
        Assert.Equal(before.Summary.Version, after.Summary.Version);
        Assert.Equal(before.Summary.SummaryHash, after.Summary.SummaryHash);
        Assert.Null(after.Page.Rows.Single(row => row.RowId == other.RowId).Reconciliation!.Action);
        Assert.Equal("1/9.00", await Money(session, 5));
        Assert.Equal(0, await CountRowsAsync("statement_reconciliations"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RefreshRevalidatesLiveHistoryAfterEitherEndpointIsDeleted(bool deleteOwner)
    {
        (string session, Guid customer) = await NewCustomerAsync();
        FinanceAuthority authority = new(customer, Tokens.HashToken(session));
        Guid account = await CreateAccountAsync(session);
        Guid expense = (await DefaultCategoriesAsync(session)).ExpenseCategoryId;
        ImportReviewDetail first = await Prepare(session, authority, account, FileRows("X31/03", false), false, "X31/03");
        ImportStatementSummary owner = (await Commit(authority, await Classify(authority, first, expense))).Summary;
        Item[] pdf = [.. FileRows("X31/03", true), new("Y", 402, -500, "POST CARD")];
        ImportReviewDetail second = await Prepare(session, authority, account, pdf, true, "X31/03");
        ImportReviewRowRecord incoming = second.Page.Rows[0];
        Guid target = Assert.Single(incoming.Reconciliation!.Edges).Id;
        ImportReviewSummaryRecord chosen = await Store.PatchReviewAsync(authority, second.Summary.Id, second.Summary.Version,
            [Choose(incoming, "match", target), Choose(second.Page.Rows[1], "skip")], null);
        ImportStatementSummary support = (await Commit(authority, chosen)).Summary;
        ImportReviewDetail ordinary = await Prepare(session, authority, account, pdf, true, "X31/03");
        ImportReviewDetail correction = await Prepare(session, authority, account, pdf, true, "X31/03", new(support.Id, support.Version));
        ImportReviewRowRecord prior = ordinary.Page.Rows[0];
        Assert.Equal(target, prior.Reconciliation!.PreviousTarget);
        Assert.Equal(support.Id, prior.Reconciliation.PreviousSupport);
        ImportStatementSummary deleted = deleteOwner ? owner : support;
        await Store.DeleteStatementAsync(authority, deleted.Id, deleted.Version, deleted.ImportedCount, true);

        string reviewPath = $"{ReviewsPath}/{ordinary.Summary.Id}";
        HttpResponseMessage refreshedResponse = await SendAsync(Post($"{reviewPath}/refresh", Json(new { expected_review_version = ordinary.Summary.Version }), session: session));
        Assert.Equal(HttpStatusCode.OK, refreshedResponse.StatusCode);
        JsonElement refreshed = await BodyAsync(refreshedResponse);
        JsonElement page = await BodyAsync(await SendAsync(Get(reviewPath, session: session)));
        JsonElement comparison = Rows(page).Single(row => row.GetProperty("row_id").GetGuid() == prior.RowId).GetProperty("reconciliation");
        Assert.Equal(JsonValueKind.Null, comparison.GetProperty("previous_target").ValueKind);
        Assert.Equal(JsonValueKind.Null, comparison.GetProperty("previous_support").ValueKind);
        Assert.Equal("changed", comparison.GetProperty("pending").GetString());
        HttpResponseMessage queried = await SendAsync(Post($"{reviewPath}/query", Json(new
        {
            candidate_row_id = prior.RowId,
            expected_review_version = Version(refreshed),
            page = 1,
        }), session: session));
        Assert.Equal(HttpStatusCode.OK, queried.StatusCode);
        JsonElement candidates = await BodyAsync(queried);
        Assert.Equal(deleteOwner ? 0 : 1, candidates.GetProperty("total").GetInt32());
        Assert.DoesNotContain(deleted.Id.ToString(), page.GetRawText());
        Assert.DoesNotContain(deleted.Id.ToString(), candidates.GetRawText());
        if (deleteOwner)
        {
            Assert.DoesNotContain(target.ToString(), page.GetRawText());
            Assert.DoesNotContain(target.ToString(), candidates.GetRawText());
        }
        else
        {
            Assert.Equal(target, candidates.GetProperty("items")[0].GetProperty("id").GetGuid());
        }

        HttpResponseMessage refused = await SendAsync(Post($"{ReviewsPath}/{correction.Summary.Id}/refresh",
            Json(new { expected_review_version = correction.Summary.Version }), session: session));
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal(ImportErrorCodes.ReviewStale, await ErrorKindAsync(refused));
        JsonElement correctionPage = await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{correction.Summary.Id}", session: session)));
        Assert.DoesNotContain(deleted.Id.ToString(), correctionPage.GetRawText());
        Assert.Equal(correction.Summary.Version, Version(correctionPage));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CorrectionRequiresAcknowledgingEarlierDecisionOnRowNowExact(bool previouslyMatched)
    {
        (string session, Guid customer) = await NewCustomerAsync();
        FinanceAuthority authority = new(customer, Tokens.HashToken(session));
        Guid account = await CreateAccountAsync(session);
        Guid expense = (await DefaultCategoriesAsync(session)).ExpenseCategoryId;
        Item previouslySkipped = new("X", 401, -3900, "MARKET WEST");
        Item other = new("Y", 402, -500, "BOOK STORE");
        Guid? target = null;
        if (previouslyMatched)
        {
            ImportReviewDetail prior = await Prepare(session, authority, account, [previouslySkipped with { Text = "MARKET" }], false, "F");
            ImportStatementSummary owner = (await Commit(authority, await Classify(authority, prior, expense))).Summary;
            target = Assert.Single((await Store.GetStatementAsync(authority, owner.Id, 1, 50)).Rows).Id;
        }
        string previousAction = previouslyMatched ? "match" : "skip";
        ImportReviewDetail first = await Prepare(session, authority, account, [previouslySkipped, other], true, "F");
        ImportReviewSummaryRecord firstReady = await Classify(authority, first, expense);
        firstReady = await Store.PatchReviewAsync(authority, firstReady.Id, firstReady.Version,
            [Choose(first.Page.Rows.Single(row => row.Description == previouslySkipped.Text), previousAction, target)], null);
        ImportStatementSummary support = (await Commit(authority, firstReady)).Summary;
        ImportReviewDetail independent = await Prepare(session, authority, account, [previouslySkipped], false, "F");
        await Commit(authority, await Classify(authority, independent, expense));

        ImportReviewDetail correction = await Prepare(session, authority, account, [previouslySkipped, other], true, "F", new(support.Id, support.Version));
        ImportReviewRowRecord exact = correction.Page.Rows.Single(row => row.Description == previouslySkipped.Text);
        Assert.True(exact.Skip);
        Assert.Equal(previousAction, exact.Reconciliation!.Previous);
        Assert.Equal("correction_exact", exact.Reconciliation.Pending);
        ImportReviewSummaryRecord summary = await Store.PatchReviewAsync(authority, correction.Summary.Id, correction.Summary.Version, [], true);
        Assert.Equal(ImportErrorCodes.DuplicateDecisionRequired, (await Assert.ThrowsAsync<ImportStoreException>(() => Commit(authority, summary))).Error);
        Assert.Equal(1, (await Store.GetStatementAsync(authority, support.Id, 1, 50)).Summary.ActiveDecisions);
        Assert.Equal(ImportErrorCodes.InvalidRequest, (await Assert.ThrowsAsync<ImportStoreException>(() => Store.PatchReviewAsync(
            authority, summary.Id, summary.Version, [Choose(exact, "separate") with { Override = true }], null))).Error);

        summary = await Store.PatchReviewAsync(authority, summary.Id, summary.Version, [Choose(exact, "acknowledge_exact")], null);
        Assert.Equal(0, summary.Reconciliation!.Pending);
        Assert.Equal(2, summary.Reconciliation.Exact);
        Assert.Equal(0, summary.Reconciliation.Confirmed);
        summary = await Store.RefreshReviewAsync(authority, summary.Id, summary.Version);
        Assert.Equal(0, summary.Reconciliation!.Pending);
        ImportCommitResult result = await Commit(authority, summary);
        Assert.Equal(0, result.Summary.ImportedCount);
        Assert.Equal(2, result.Summary.SuppressedCount);
        Assert.Equal(0, result.Summary.SkippedCount);
        Assert.Equal(0, result.Summary.ActiveDecisions);
        Assert.Equal(0, (await Store.GetStatementAsync(authority, support.Id, 1, 50)).Summary.ActiveDecisions);
        Assert.Equal(previouslyMatched ? "3/83.00" : "2/44.00", await Money(session, 4));
    }

    [Fact]
    public async Task IndistinguishableCopiesRequireFreshDecisionsAndExpiryLeavesHistoryAlone()
    {
        (string session, Guid customer) = await NewCustomerAsync();
        FinanceAuthority authority = new(customer, Tokens.HashToken(session));
        Guid account = await CreateAccountAsync(session);
        Guid expense = (await DefaultCategoriesAsync(session)).ExpenseCategoryId;
        ImportReviewDetail first = await Prepare(session, authority, account, FileRows("S", false), false, "S");
        await Commit(authority, await Classify(authority, first, expense));
        Item copy = FileRows("S", true)[0];
        ImportReviewDetail review = await Prepare(session, authority, account, [copy, copy], true, "S");
        ImportReviewSummaryRecord ready = await Classify(authority, review, expense);
        Guid target = Assert.Single(review.Page.Rows[0].Reconciliation!.Edges).Id;
        ready = await Store.PatchReviewAsync(authority, ready.Id, ready.Version,
            [Choose(review.Page.Rows[0], "match", target), Choose(review.Page.Rows[1], "skip")], null);
        ImportStatementSummary support = (await Commit(authority, ready)).Summary;
        ImportReviewDetail again = await Prepare(session, authority, account, [copy, copy], true, "S", new(support.Id, support.Version));
        Assert.All(again.Page.Rows, row =>
        {
            Assert.Equal("group", row.Reconciliation!.Previous);
            Assert.Null(row.Reconciliation.Target);
        });
        ImportReviewSummaryRecord grouped = await Classify(authority, again, expense);
        Assert.Equal(2, grouped.Reconciliation!.Pending);
        await ExecuteSqlAsync($"UPDATE import_reviews SET expires_at = NOW() - INTERVAL '1 minute' WHERE id = '{grouped.Id}'");
        Assert.Equal(ImportErrorCodes.ReviewExpired, (await Assert.ThrowsAsync<ImportStoreException>(() => Commit(authority, grouped))).Error);
        Assert.Equal(2, (await Store.GetStatementAsync(authority, support.Id, 1, 50)).Summary.ActiveDecisions);
        Assert.Equal("1/9.00", await Money(session, 5));
    }

    [Fact]
    public async Task CompetingEditsAndResetNeverFreeAnUndecidedCompetitor()
    {
        (string session, Guid customer) = await NewCustomerAsync();
        FinanceAuthority authority = new(customer, Tokens.HashToken(session));
        Guid account = await CreateAccountAsync(session);
        Guid expense = (await DefaultCategoriesAsync(session)).ExpenseCategoryId;
        ImportReviewDetail first = await Prepare(session, authority, account, FileRows("S", false), false, "S");
        await Commit(authority, await Classify(authority, first, expense));
        ImportReviewDetail second = await Prepare(session, authority, account, FileRows("S", true), true, "S");
        Guid id = second.Summary.Id;
        Guid target = Assert.Single(second.Page.Rows[0].Reconciliation!.Edges).Id;
        async Task<string> Claim(ImportReviewRowRecord row)
        {
            try
            {
                await Store.PatchReviewAsync(authority, id, 1, [Choose(row, "match", target)], null);

                return "ok";
            }
            catch (ImportStoreException error)
            {
                return error.Error;
            }
        }
        string[] results = await Task.WhenAll(second.Page.Rows.Select(Claim));
        Assert.Equal(["ok", ImportErrorCodes.VersionConflict], results.Order().ToArray());
        ImportReviewDetail current = await Store.GetReviewAsync(authority, id, 1, 50);
        ImportReviewRowRecord chosen = Assert.Single(current.Page.Rows, r => r.Reconciliation!.Target == target);
        ImportReviewSummaryRecord reset = await Store.PatchReviewAsync(authority, id, current.Summary.Version, [Choose(chosen, "reset")], null);
        Assert.Equal(1, reset.Reconciliation!.Pending);
        Assert.Equal(ImportErrorCodes.DuplicateDecisionRequired, (await Assert.ThrowsAsync<ImportStoreException>(() => Commit(authority, reset))).Error);
        Assert.Equal(0, await CountRowsAsync("statement_reconciliations"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HttpMissingPrimaryPdfReconcilesInBothOrders(bool pdfFirst)
    {
        (string session, Guid customer) = await NewCustomerAsync();
        Guid account = await CreateAccountAsync(session);
        Guid expense = (await DefaultCategoriesAsync(session)).ExpenseCategoryId;
        DateOnly start = new(2026, 4, 1);
        DateOnly end = new(2026, 4, 30);
        Item csvRow = new("T2", 404, -1300, "GREEN STALL");
        byte[] csvFile = CsvBytes(csvRow);
        byte[] pdfFile = FnbChequePdfFixture.Build(new FnbChequePdfFixture.FnbChequeStatementSpec(
            start, end, end, [new FnbChequePdfFixture.FnbChequeRowSpec("04 Apr", null, null, -1300)]));
        async Task<JsonElement> UploadCsv()
        {
            HttpResponseMessage response = await PostReviewAsync(session, csvFile, Options(account, "generic_csv", start, end, GenericConfig()));
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);

            return await BodyAsync(response);
        }
        async Task<JsonElement> UploadPdf()
        {
            HttpResponseMessage response = await PostReviewAsync(session, pdfFile, Options(account, "fnb_cheque_pdf", start, end));
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);

            return await BodyAsync(response);
        }
        JsonElement first = pdfFirst ? await UploadPdf() : await UploadCsv();
        Guid firstReview = first.GetProperty("summary").GetProperty("id").GetGuid();
        JsonElement firstRow = Rows(first)[0];
        Assert.Equal(pdfFirst, firstRow.GetProperty("warnings").EnumerateArray().Any(w => w.GetString() == ValidationCodes.DescriptionUnavailable));
        object firstDecision = pdfFirst
            ? new { row_id = firstRow.GetProperty("row_id").GetGuid(), keep_without_description = true, selected_category_id = expense }
            : new { row_id = firstRow.GetProperty("row_id").GetGuid(), selected_category_id = expense };
        HttpResponseMessage firstPatch = await SendAsync(Patch($"{ReviewsPath}/{firstReview}",
            Json(new { expected_review_version = 1, decisions = new[] { firstDecision } }), session: session));
        Assert.Equal(HttpStatusCode.OK, firstPatch.StatusCode);
        JsonElement firstPatched = await BodyAsync(firstPatch);
        HttpResponseMessage firstCommit = await SendAsync(Post($"{ReviewsPath}/{firstReview}/commit",
            Json(new { expected_review_version = Version(firstPatched), confirmed_summary_hash = Hash(firstPatched) }), session: session));
        Assert.Equal(HttpStatusCode.Created, firstCommit.StatusCode);
        Guid firstStatement = (await BodyAsync(firstCommit)).GetProperty("statement").GetProperty("id").GetGuid();
        JsonElement firstDetail = await BodyAsync(await SendAsync(Get($"{ImportsPath}/{firstStatement}", session: session)));
        Assert.Equal(1L, firstDetail.GetProperty("expected_transaction_count").GetInt64());
        JsonElement ownedRow = firstDetail.GetProperty("rows")[0];
        string originalDescription = ownedRow.GetProperty("description").GetString()!;
        Assert.Equal("2026-04-04", ownedRow.GetProperty("transaction_date").GetString());
        Assert.Equal("-13.00", ownedRow.GetProperty("amount").GetString());

        JsonElement second = pdfFirst ? await UploadCsv() : await UploadPdf();
        Guid secondReview = second.GetProperty("summary").GetProperty("id").GetGuid();
        JsonElement secondSummary = second.GetProperty("summary");
        Assert.Equal(1, secondSummary.GetProperty("reconciliation").GetProperty("pairs").GetInt32());
        Assert.Equal(1, secondSummary.GetProperty("reconciliation").GetProperty("singles").GetInt32());
        Assert.Equal(0, secondSummary.GetProperty("reconciliation").GetProperty("ambiguous").GetInt32());
        Assert.Equal(0, secondSummary.GetProperty("reconciliation").GetProperty("pending").GetInt32());
        JsonElement secondRow = Rows(second)[0];
        Assert.Equal(1, secondRow.GetProperty("reconciliation").GetProperty("total").GetInt32());
        Assert.Equal(JsonValueKind.Null, secondRow.GetProperty("reconciliation").GetProperty("action").ValueKind);
        Assert.Equal(JsonValueKind.Null, secondRow.GetProperty("reconciliation").GetProperty("target").ValueKind);
        if (!pdfFirst) Assert.Contains(ValidationCodes.DescriptionUnavailable, secondRow.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()));
        Guid rowId = secondRow.GetProperty("row_id").GetGuid();
        var candidateQuery = new { candidate_row_id = rowId, expected_review_version = Version(second), page = 1 };
        HttpResponseMessage candidateResponse = await SendAsync(Post($"{ReviewsPath}/{secondReview}/query", Json(candidateQuery), session: session));
        Assert.Equal(HttpStatusCode.OK, candidateResponse.StatusCode);
        JsonElement candidate = (await BodyAsync(candidateResponse)).GetProperty("items")[0];
        Assert.Equal(firstStatement, candidate.GetProperty("statement_id").GetGuid());
        Assert.Equal("same_day", candidate.GetProperty("reason").GetString());
        Assert.Equal(pdfFirst, candidate.GetProperty("missing_primary").GetBoolean());
        Assert.Equal(originalDescription, candidate.GetProperty("description").GetString());
        Guid target = candidate.GetProperty("id").GetGuid();
        object secondDecision = new
        {
            row_id = rowId,
            reconciliation_action = "match",
            match_target = target,
            keep_without_description = pdfFirst ? (bool?)null : true,
        };
        HttpResponseMessage secondPatch = await SendAsync(Patch($"{ReviewsPath}/{secondReview}",
            Json(new { expected_review_version = Version(second), decisions = new[] { secondDecision } }), session: session));
        Assert.Equal(HttpStatusCode.OK, secondPatch.StatusCode);
        JsonElement secondPatched = await BodyAsync(secondPatch);
        Assert.Equal(1, secondPatched.GetProperty("reconciliation").GetProperty("confirmed").GetInt32());
        Assert.Equal(1, secondPatched.GetProperty("suppressed_count").GetInt32());
        Assert.Equal(0, secondPatched.GetProperty("imported_count").GetInt32());
        Assert.Equal(0, secondPatched.GetProperty("skipped_count").GetInt32());
        Assert.Equal(1, secondPatched.GetProperty("total_rows").GetInt32());
        HttpResponseMessage secondCommit = await SendAsync(Post($"{ReviewsPath}/{secondReview}/commit",
            Json(new { expected_review_version = Version(secondPatched), confirmed_summary_hash = Hash(secondPatched) }), session: session));
        Assert.Equal(HttpStatusCode.Created, secondCommit.StatusCode);
        JsonElement secondBody = await BodyAsync(secondCommit);
        Assert.Equal(1, secondBody.GetProperty("statement").GetProperty("reconciliation").GetProperty("confirmed").GetInt32());
        Assert.DoesNotContain(target.ToString(), secondBody.GetRawText());
        Assert.Equal("1/13.00", await Money(session, 4));
        Assert.Equal("0/0.00", await Money(session, 3));

        JsonElement ownerAfter = await BodyAsync(await SendAsync(Get($"{ImportsPath}/{firstStatement}", session: session)));
        Assert.Equal(originalDescription, ownerAfter.GetProperty("rows")[0].GetProperty("description").GetString());
        Assert.Equal("2026-04-04", ownerAfter.GetProperty("rows")[0].GetProperty("transaction_date").GetString());
        Assert.Equal("-13.00", ownerAfter.GetProperty("rows")[0].GetProperty("amount").GetString());
        Guid secondStatement = secondBody.GetProperty("statement").GetProperty("id").GetGuid();
        JsonElement detail = await BodyAsync(await SendAsync(Get($"{ImportsPath}/{secondStatement}", session: session)));
        Assert.Equal(1, detail.GetProperty("statement").GetProperty("active_decisions").GetInt32());
        JsonElement evidence = Assert.Single(detail.GetProperty("evidence").EnumerateArray());
        Assert.Equal("match", evidence.GetProperty("decision").GetString());
        Assert.Equal("2026-04-04", evidence.GetProperty("supporting_date").GetString());
        Assert.Equal("2026-04-04", evidence.GetProperty("counted_date").GetString());
        Assert.Equal(firstStatement, evidence.GetProperty("owner").GetGuid());
        HttpResponseMessage replay = await SendAsync(Post($"{ReviewsPath}/{secondReview}/commit",
            Json(new { expected_review_version = Version(secondPatched), confirmed_summary_hash = Hash(secondPatched) }), session: session));
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        JsonElement replayBody = await BodyAsync(replay);
        Assert.True(replayBody.GetProperty("replayed").GetBoolean());
        Assert.Equal(secondStatement, replayBody.GetProperty("statement").GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task HttpGenericCsvTrustedIdsDoNotSuppressOrReconcile()
    {
        (string session, Guid customer) = await NewCustomerAsync();
        Guid account = await CreateAccountAsync(session);
        Guid expense = (await DefaultCategoriesAsync(session)).ExpenseCategoryId;
        DateOnly start = new(2026, 4, 1);
        DateOnly end = new(2026, 4, 30);
        Dictionary<string, object?> config = GenericConfig(3, "synthetic-trusted");
        async Task<JsonElement> Upload(string body)
        {
            HttpResponseMessage response = await PostReviewAsync(session, Encoding.UTF8.GetBytes("Date,Description,Amount,Reference\n" + body), Options(account, "generic_csv", start, end, config));
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);

            return await BodyAsync(response);
        }
        async Task<(JsonElement Body, Guid StatementId, Guid TransactionId)> PatchAndCommit(JsonElement upload)
        {
            Guid reviewId = upload.GetProperty("summary").GetProperty("id").GetGuid();
            JsonElement row = Rows(upload)[0];
            HttpResponseMessage category = await SendAsync(Patch($"{ReviewsPath}/{reviewId}", Json(new
            {
                expected_review_version = Version(upload),
                decisions = new[] { new { row_id = row.GetProperty("row_id").GetGuid(), selected_category_id = expense } },
            }), session: session));
            Assert.Equal(HttpStatusCode.OK, category.StatusCode);
            JsonElement patched = await BodyAsync(category);
            HttpResponseMessage committed = await SendAsync(Post($"{ReviewsPath}/{reviewId}/commit",
                Json(new { expected_review_version = Version(patched), confirmed_summary_hash = Hash(patched) }), session: session));
            Assert.Equal(HttpStatusCode.Created, committed.StatusCode);
            JsonElement body = await BodyAsync(committed);
            Guid statementId = body.GetProperty("statement").GetProperty("id").GetGuid();
            JsonElement detail = await BodyAsync(await SendAsync(Get($"{ImportsPath}/{statementId}", session: session)));

            return (body, statementId, detail.GetProperty("rows")[0].GetProperty("id").GetGuid());
        }

        JsonElement firstUpload = await Upload("2026-04-05,KIOSK,-20.00,one\n");
        (_, Guid firstStatement, Guid firstTransaction) = await PatchAndCommit(firstUpload);

        JsonElement differentId = await Upload("2026-04-05,KIOSK,-20.00,two\n");
        Assert.Equal(0, differentId.GetProperty("summary").GetProperty("reconciliation").GetProperty("pairs").GetInt32());
        Assert.Equal(0, differentId.GetProperty("summary").GetProperty("reconciliation").GetProperty("candidates").GetInt32());
        JsonElement differentRow = Rows(differentId)[0];
        Assert.Equal(0, differentRow.GetProperty("reconciliation").GetProperty("total").GetInt32());
        Assert.Empty(differentRow.GetProperty("near_candidates").EnumerateArray());
        Guid differentReview = differentId.GetProperty("summary").GetProperty("id").GetGuid();
        HttpResponseMessage refusedMatch = await SendAsync(Patch($"{ReviewsPath}/{differentReview}", Json(new
        {
            expected_review_version = Version(differentId),
            decisions = new[] { new { row_id = differentRow.GetProperty("row_id").GetGuid(), reconciliation_action = "match", match_target = firstTransaction } },
        }), session: session));
        Assert.Equal(HttpStatusCode.BadRequest, refusedMatch.StatusCode);
        Assert.Equal(ImportErrorCodes.InvalidRequest, await ErrorKindAsync(refusedMatch));
        JsonElement unchanged = await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{differentReview}", session: session)));
        Assert.Equal(Version(differentId), Version(unchanged));
        (_, _, Guid secondTransaction) = await PatchAndCommit(differentId);
        Assert.NotEqual(firstTransaction, secondTransaction);
        Assert.Equal("2/40.00", await Money(session, 4));

        JsonElement changedAmount = await Upload("2026-04-05,KIOSK,-21.00,one\n");
        Assert.Equal(0, changedAmount.GetProperty("summary").GetProperty("reconciliation").GetProperty("pairs").GetInt32());
        JsonElement changedRow = Rows(changedAmount)[0];
        Assert.Equal(1, changedRow.GetProperty("near_candidate_total").GetInt32());
        Assert.Contains("stable_id_changed", changedRow.GetProperty("duplicate_reasons").EnumerateArray().Select(r => r.GetString()));
        Assert.Equal(0, changedRow.GetProperty("reconciliation").GetProperty("total").GetInt32());
        Guid changedReview = changedAmount.GetProperty("summary").GetProperty("id").GetGuid();
        HttpResponseMessage changedRefused = await SendAsync(Patch($"{ReviewsPath}/{changedReview}", Json(new
        {
            expected_review_version = Version(changedAmount),
            decisions = new[] { new { row_id = changedRow.GetProperty("row_id").GetGuid(), reconciliation_action = "match", match_target = firstTransaction } },
        }), session: session));
        Assert.Equal(HttpStatusCode.BadRequest, changedRefused.StatusCode);
        Assert.Equal(ImportErrorCodes.InvalidRequest, await ErrorKindAsync(changedRefused));
        await PatchAndCommit(changedAmount);
        Assert.Equal("3/61.00", await Money(session, 4));
        Assert.Equal(3, await CountRowsAsync("transactions"));
        Assert.Equal(0, await CountRowsAsync("statement_reconciliations"));
        JsonElement firstDetail = await BodyAsync(await SendAsync(Get($"{ImportsPath}/{firstStatement}", session: session)));
        Assert.Equal("KIOSK", firstDetail.GetProperty("rows")[0].GetProperty("description").GetString());
        Assert.Equal("-20.00", firstDetail.GetProperty("rows")[0].GetProperty("amount").GetString());
    }

    [Fact]
    public async Task HttpPagedCandidatesAndAllPageBlockers()
    {
        (string session, Guid customer) = await NewCustomerAsync();
        FinanceAuthority authority = new(customer, Tokens.HashToken(session));
        Guid account = await CreateAccountAsync(session);
        Guid expense = (await DefaultCategoriesAsync(session)).ExpenseCategoryId;
        Item[] ownerRows =
        [
            new("S1", 402, -500, "SINGLE SHOP"),
            new("A1", 403, -600, "ALPHA ONE"),
            new("A2", 403, -600, "ALPHA TWO"),
        ];
        Item[] laterRows =
        [
            new("P1", 402, -500, "OTHER SHOP"),
            new("Q1", 403, -600, "BETA ONE"),
            new("Q2", 403, -600, "BETA TWO"),
        ];
        ImportReviewDetail owner = await Prepare(session, authority, account, ownerRows, false, "paged");
        _ = await Commit(authority, await Classify(authority, owner, expense));
        Assert.Equal("3/17.00", await Money(session, 4));
        ImportReviewDetail later = await Prepare(session, authority, account, laterRows, true, "paged");
        Guid reviewId = later.Summary.Id;
        ReconciliationCounts counts = later.Summary.Reconciliation!;
        Assert.Equal((3, 1, 2, 5, 2), (counts.Candidates, counts.Singles, counts.Ambiguous, counts.Pairs, counts.Pending));

        JsonElement pageOne = await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{reviewId}?page=1&page_size=1&sort_direction=asc", session: session)));
        Assert.Equal("OTHER SHOP", pageOne.GetProperty("page").GetProperty("rows")[0].GetProperty("description").GetString());
        HttpResponseMessage pendingResponse = await SendAsync(Post($"{ReviewsPath}/{reviewId}/query", Json(new { pending_only = true, page = 1, page_size = 1 }), session: session));
        Assert.Equal(HttpStatusCode.OK, pendingResponse.StatusCode);
        JsonElement pendingPage = await BodyAsync(pendingResponse);
        Assert.Equal(2, pendingPage.GetProperty("page").GetProperty("total").GetInt32());
        Assert.Single(pendingPage.GetProperty("page").GetProperty("rows").EnumerateArray());
        HttpResponseMessage initialCommit = await SendAsync(Post($"{ReviewsPath}/{reviewId}/commit",
            Json(new { expected_review_version = Version(pageOne), confirmed_summary_hash = Hash(pageOne) }), session: session));
        Assert.Equal(HttpStatusCode.BadRequest, initialCommit.StatusCode);
        Assert.Equal(ImportErrorCodes.DuplicateDecisionRequired, await ErrorKindAsync(initialCommit));
        Assert.Equal(1, await CountRowsAsync("statement_imports"));
        Assert.Equal(3, await CountRowsAsync("transactions"));
        Assert.Equal(0, await CountRowsAsync("statement_reconciliations"));

        Guid q1Id = later.Page.Rows.Single(r => r.Description == "BETA ONE").RowId;
        Guid q2Id = later.Page.Rows.Single(r => r.Description == "BETA TWO").RowId;
        string candidatesPath = $"{ReviewsPath}/{reviewId}/query";
        JsonElement candidatePage = await BodyAsync(await SendAsync(Post(candidatesPath, Json(new { candidate_row_id = q1Id, expected_review_version = 1, page = 1 }), session: session)));
        Assert.Equal(2, candidatePage.GetProperty("total").GetInt32());
        JsonElement[] candidates = candidatePage.GetProperty("items").EnumerateArray().ToArray();
        Guid alphaOne = candidates.Single(c => c.GetProperty("description").GetString() == "ALPHA ONE").GetProperty("id").GetGuid();
        Guid alphaTwo = candidates.Single(c => c.GetProperty("description").GetString() == "ALPHA TWO").GetProperty("id").GetGuid();
        foreach (int invalidPage in new[] { 0, 4001 })
        {
            HttpResponseMessage invalid = await SendAsync(Post(candidatesPath, Json(new { candidate_row_id = q1Id, expected_review_version = 1, page = invalidPage }), session: session));
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            Assert.Equal(ImportErrorCodes.InvalidRequest, await ErrorKindAsync(invalid));
        }
        HttpResponseMessage missingVersion = await SendAsync(Post(candidatesPath, Json(new { candidate_row_id = q1Id, page = 1 }), session: session));
        Assert.Equal(HttpStatusCode.BadRequest, missingVersion.StatusCode);
        HttpResponseMessage staleVersion = await SendAsync(Post(candidatesPath, Json(new { candidate_row_id = q1Id, expected_review_version = 2, page = 1 }), session: session));
        Assert.Equal(HttpStatusCode.Conflict, staleVersion.StatusCode);
        Assert.Equal(ImportErrorCodes.VersionConflict, await ErrorKindAsync(staleVersion));
        HttpResponseMessage inconsistent = await SendAsync(Post(candidatesPath, Json(new { candidate_row_id = q1Id, expected_review_version = 1, page = 1, pending_only = true }), session: session));
        Assert.Equal(HttpStatusCode.BadRequest, inconsistent.StatusCode);
        HttpResponseMessage extraFilter = await SendAsync(Post(candidatesPath, Json(new { candidate_row_id = q1Id, expected_review_version = 1, page = 1, description = "BETA" }), session: session));
        Assert.Equal(HttpStatusCode.BadRequest, extraFilter.StatusCode);
        Guid missingRow = Guid.NewGuid();
        HttpResponseMessage missing = await SendAsync(Post(candidatesPath, Json(new { candidate_row_id = missingRow, expected_review_version = 1, page = 1 }), session: session));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        (string foreignSession, _) = await NewCustomerAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(Post(candidatesPath, Json(new { candidate_row_id = q1Id, expected_review_version = 1, page = 1 }), session: foreignSession))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(Post(candidatesPath, Json(new { candidate_row_id = q1Id, expected_review_version = 1, page = 1 })))).StatusCode);

        HttpResponseMessage claim = await SendAsync(Patch($"{ReviewsPath}/{reviewId}", Json(new
        {
            expected_review_version = 1,
            decisions = new[] { new { row_id = q1Id, reconciliation_action = "match", match_target = alphaOne } },
        }), session: session));
        Assert.Equal(HttpStatusCode.OK, claim.StatusCode);
        JsonElement claimed = await BodyAsync(claim);
        Assert.Equal(1, claimed.GetProperty("reconciliation").GetProperty("confirmed").GetInt32());
        Assert.Equal(1, claimed.GetProperty("reconciliation").GetProperty("pending").GetInt32());
        JsonElement competitorPage = await BodyAsync(await SendAsync(Post(candidatesPath, Json(new { candidate_row_id = q2Id, expected_review_version = Version(claimed), page = 1 }), session: session)));
        Assert.True(competitorPage.GetProperty("items").EnumerateArray().Single(c => c.GetProperty("id").GetGuid() == alphaOne).GetProperty("occupied").GetBoolean());
        Assert.False(competitorPage.GetProperty("items").EnumerateArray().Single(c => c.GetProperty("id").GetGuid() == alphaTwo).GetProperty("occupied").GetBoolean());
        HttpResponseMessage reused = await SendAsync(Patch($"{ReviewsPath}/{reviewId}", Json(new
        {
            expected_review_version = Version(claimed),
            decisions = new[] { new { row_id = q2Id, reconciliation_action = "match", match_target = alphaOne } },
        }), session: session));
        Assert.Equal(HttpStatusCode.BadRequest, reused.StatusCode);
        Assert.Equal(ImportErrorCodes.InvalidRequest, await ErrorKindAsync(reused));
        JsonElement afterReuse = await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{reviewId}?page=1&page_size=10", session: session)));
        Assert.Equal(Version(claimed), Version(afterReuse));
        HttpResponseMessage afterOneChoice = await SendAsync(Post($"{ReviewsPath}/{reviewId}/commit",
            Json(new { expected_review_version = Version(claimed), confirmed_summary_hash = Hash(claimed) }), session: session));
        Assert.Equal(HttpStatusCode.BadRequest, afterOneChoice.StatusCode);
        Assert.Equal(ImportErrorCodes.DuplicateDecisionRequired, await ErrorKindAsync(afterOneChoice));
        Assert.Equal(1, await CountRowsAsync("statement_imports"));

        HttpResponseMessage separate = await SendAsync(Patch($"{ReviewsPath}/{reviewId}", Json(new
        {
            expected_review_version = Version(claimed),
            decisions = new[] { new { row_id = q2Id, reconciliation_action = "separate" } },
        }), session: session));
        Assert.Equal(HttpStatusCode.OK, separate.StatusCode);
        JsonElement ready = await BodyAsync(separate);
        Assert.Equal(0, ready.GetProperty("reconciliation").GetProperty("pending").GetInt32());
        HttpResponseMessage commit = await SendAsync(Post($"{ReviewsPath}/{reviewId}/commit",
            Json(new { expected_review_version = Version(ready), confirmed_summary_hash = Hash(ready) }), session: session));
        Assert.Equal(HttpStatusCode.Created, commit.StatusCode);
        JsonElement committed = await BodyAsync(commit);
        JsonElement statement = committed.GetProperty("statement");
        Assert.Equal(2, statement.GetProperty("imported_count").GetInt32());
        Assert.Equal(1, statement.GetProperty("suppressed_count").GetInt32());
        Assert.Equal(0, statement.GetProperty("skipped_count").GetInt32());
        Assert.Equal(3, statement.GetProperty("total_rows").GetInt32());
        Assert.Equal(2, statement.GetProperty("active_decisions").GetInt32());
        Assert.Equal("5/28.00", await Money(session, 4));
        JsonElement detail = await BodyAsync(await SendAsync(Get($"{ImportsPath}/{statement.GetProperty("id").GetGuid()}", session: session)));
        Assert.Equal(2, detail.GetProperty("evidence").GetArrayLength());
        Assert.Contains("match", detail.GetProperty("evidence").EnumerateArray().Select(e => e.GetProperty("decision").GetString()));
        Assert.Contains("separate", detail.GetProperty("evidence").EnumerateArray().Select(e => e.GetProperty("decision").GetString()));
    }

    [Fact]
    public async Task HttpCandidatesBeyondPreviewPageAndCommit()
    {
        (string session, Guid customer) = await NewCustomerAsync();
        FinanceAuthority authority = new(customer, Tokens.HashToken(session));
        Guid account = await CreateAccountAsync(session);
        Guid expense = (await DefaultCategoriesAsync(session)).ExpenseCategoryId;
        Item[] ownerRows = Enumerable.Range(1, 6).Select(n => new Item($"S{n}", 402, -700, $"SHOP {n}")).ToArray();
        ImportReviewDetail owner = await Prepare(session, authority, account, ownerRows, false, "six");
        _ = await Commit(authority, await Classify(authority, owner, expense));
        Assert.Equal("6/42.00", await Money(session, 4));
        ImportReviewDetail later = await Prepare(session, authority, account, [new Item("SEVEN", 402, -700, "SHOP SEVEN")], true, "six");
        Guid reviewId = later.Summary.Id;
        Guid rowId = later.Page.Rows[0].RowId;
        string candidatesPath = $"{ReviewsPath}/{reviewId}/query";
        JsonElement pageOne = await BodyAsync(await SendAsync(Post(candidatesPath, Json(new { candidate_row_id = rowId, expected_review_version = 1, page = 1 }), session: session)));
        Assert.Equal(6, pageOne.GetProperty("total").GetInt32());
        Assert.Equal(5, pageOne.GetProperty("items").GetArrayLength());
        JsonElement pageTwo = await BodyAsync(await SendAsync(Post(candidatesPath, Json(new { candidate_row_id = rowId, expected_review_version = 1, page = 2 }), session: session)));
        Assert.Equal(1, pageTwo.GetProperty("items").GetArrayLength());
        JsonElement pageThree = await BodyAsync(await SendAsync(Post(candidatesPath, Json(new { candidate_row_id = rowId, expected_review_version = 1, page = 3 }), session: session)));
        Assert.Equal(0, pageThree.GetProperty("items").GetArrayLength());
        Guid sixth = pageTwo.GetProperty("items")[0].GetProperty("id").GetGuid();
        HttpResponseMessage selected = await SendAsync(Patch($"{ReviewsPath}/{reviewId}", Json(new
        {
            expected_review_version = 1,
            decisions = new[] { new { row_id = rowId, reconciliation_action = "match", match_target = sixth } },
        }), session: session));
        Assert.Equal(HttpStatusCode.OK, selected.StatusCode);
        JsonElement ready = await BodyAsync(selected);
        Assert.Equal(1, ready.GetProperty("reconciliation").GetProperty("confirmed").GetInt32());
        Assert.Equal(0, ready.GetProperty("reconciliation").GetProperty("pending").GetInt32());
        HttpResponseMessage commit = await SendAsync(Post($"{ReviewsPath}/{reviewId}/commit",
            Json(new { expected_review_version = Version(ready), confirmed_summary_hash = Hash(ready) }), session: session));
        Assert.Equal(HttpStatusCode.Created, commit.StatusCode);
        JsonElement statement = (await BodyAsync(commit)).GetProperty("statement");
        Assert.Equal(0, statement.GetProperty("imported_count").GetInt32());
        Assert.Equal(1, statement.GetProperty("suppressed_count").GetInt32());
        Assert.Equal(0, statement.GetProperty("skipped_count").GetInt32());
        Assert.Equal(1, statement.GetProperty("active_decisions").GetInt32());
        Assert.Equal("6/42.00", await Money(session, 4));
    }

    [Fact]
    public async Task HttpCorrectionBindingRepeatAcknowledgementAndDeletedSource()
    {
        (string session, Guid customer) = await NewCustomerAsync();
        Guid account = await CreateAccountAsync(session);
        Guid expense = (await DefaultCategoriesAsync(session)).ExpenseCategoryId;
        DateOnly start = new(2026, 3, 1);
        DateOnly end = new(2026, 4, 30);
        byte[] ownerFile = CsvBytes(FileRows("X31/03", false));
        HttpResponseMessage ownerUploadResponse = await PostReviewAsync(session, ownerFile, Options(account, "generic_csv", start, end, GenericConfig()));
        Assert.Equal(HttpStatusCode.Created, ownerUploadResponse.StatusCode);
        JsonElement ownerUpload = await BodyAsync(ownerUploadResponse);
        Guid ownerReview = ownerUpload.GetProperty("summary").GetProperty("id").GetGuid();
        JsonElement ownerPatch = await BodyAsync(await SendAsync(Patch($"{ReviewsPath}/{ownerReview}", Json(new
        {
            expected_review_version = 1,
            decisions = new[] { new { row_id = Rows(ownerUpload)[0].GetProperty("row_id").GetGuid(), selected_category_id = expense } },
        }), session: session)));
        HttpResponseMessage ownerCommitResponse = await SendAsync(Post($"{ReviewsPath}/{ownerReview}/commit",
            Json(new { expected_review_version = Version(ownerPatch), confirmed_summary_hash = Hash(ownerPatch) }), session: session));
        Assert.Equal(HttpStatusCode.Created, ownerCommitResponse.StatusCode);
        JsonElement ownerStatement = (await BodyAsync(ownerCommitResponse)).GetProperty("statement");
        Guid ownerStatementId = ownerStatement.GetProperty("id").GetGuid();
        Guid ownerTransaction = (await BodyAsync(await SendAsync(Get($"{ImportsPath}/{ownerStatementId}", session: session)))).GetProperty("rows")[0].GetProperty("id").GetGuid();

        byte[] pdfFile = StandardPdfBytes(FileRows("X31/03", true));
        HttpResponseMessage supportUploadResponse = await PostReviewAsync(session, pdfFile, Options(account, "standard_bank_pdf", start, end));
        Assert.Equal(HttpStatusCode.Created, supportUploadResponse.StatusCode);
        JsonElement supportUpload = await BodyAsync(supportUploadResponse);
        Guid supportReview = supportUpload.GetProperty("summary").GetProperty("id").GetGuid();
        Assert.Equal(1, supportUpload.GetProperty("summary").GetProperty("reconciliation").GetProperty("singles").GetInt32());
        HttpResponseMessage supportPatch = await SendAsync(Patch($"{ReviewsPath}/{supportReview}", Json(new
        {
            expected_review_version = 1,
            decisions = new[] { new { row_id = Rows(supportUpload)[0].GetProperty("row_id").GetGuid(), reconciliation_action = "match", match_target = ownerTransaction } },
        }), session: session));
        Assert.Equal(HttpStatusCode.OK, supportPatch.StatusCode);
        JsonElement supportPatched = await BodyAsync(supportPatch);
        HttpResponseMessage supportCommitResponse = await SendAsync(Post($"{ReviewsPath}/{supportReview}/commit",
            Json(new { expected_review_version = Version(supportPatched), confirmed_summary_hash = Hash(supportPatched) }), session: session));
        Assert.Equal(HttpStatusCode.Created, supportCommitResponse.StatusCode);
        JsonElement supportStatement = (await BodyAsync(supportCommitResponse)).GetProperty("statement");
        Guid supportId = supportStatement.GetProperty("id").GetGuid();
        int supportVersion = supportStatement.GetProperty("version").GetInt32();
        Assert.Equal(1, supportStatement.GetProperty("active_decisions").GetInt32());

        HttpResponseMessage wrongFile = await PostReviewAsync(session, ownerFile, Options(account, "generic_csv", start, end, GenericConfig(), new(supportId, supportVersion)));
        Assert.Equal(HttpStatusCode.Conflict, wrongFile.StatusCode);
        Assert.Equal(ImportErrorCodes.ReviewStale, await ErrorKindAsync(wrongFile));
        HttpResponseMessage wrongVersion = await PostReviewAsync(session, pdfFile, Options(account, "standard_bank_pdf", start, end, correction: new(supportId, supportVersion + 1)));
        Assert.Equal(HttpStatusCode.Conflict, wrongVersion.StatusCode);
        Assert.Equal(ImportErrorCodes.ReviewStale, await ErrorKindAsync(wrongVersion));
        HttpResponseMessage ownerSource = await PostReviewAsync(session, ownerFile, Options(account, "generic_csv", start, end, GenericConfig(), new(ownerStatementId, ownerStatement.GetProperty("version").GetInt32())));
        Assert.Equal(HttpStatusCode.Conflict, ownerSource.StatusCode);
        Assert.Equal(ImportErrorCodes.ReviewStale, await ErrorKindAsync(ownerSource));
        (string foreignSession, _) = await NewCustomerAsync();
        Guid foreignAccount = await CreateAccountAsync(foreignSession);
        HttpResponseMessage foreignSource = await PostReviewAsync(foreignSession, pdfFile, Options(foreignAccount, "standard_bank_pdf", start, end, correction: new(supportId, supportVersion)));
        Assert.Equal(HttpStatusCode.Conflict, foreignSource.StatusCode);
        Assert.Equal(ImportErrorCodes.ReviewStale, await ErrorKindAsync(foreignSource));

        HttpResponseMessage correctionResponse = await PostReviewAsync(session, pdfFile, Options(account, "standard_bank_pdf", start, end, correction: new(supportId, supportVersion)));
        Assert.Equal(HttpStatusCode.Created, correctionResponse.StatusCode);
        JsonElement correction = await BodyAsync(correctionResponse);
        Guid correctionReview = correction.GetProperty("summary").GetProperty("id").GetGuid();
        JsonElement correctionRow = Rows(correction)[0];
        JsonElement choice = correctionRow.GetProperty("reconciliation");
        Assert.Equal("match", choice.GetProperty("previous").GetString());
        Assert.Equal(ownerTransaction, choice.GetProperty("previous_target").GetGuid());
        Assert.Equal(supportId, choice.GetProperty("previous_support").GetGuid());
        Assert.Equal("previous", choice.GetProperty("pending").GetString());
        Assert.Equal(JsonValueKind.Null, choice.GetProperty("action").ValueKind);
        Assert.Equal(JsonValueKind.Null, choice.GetProperty("target").ValueKind);
        Assert.Equal(supportId, choice.GetProperty("correction").GetProperty("id").GetGuid());
        Assert.Equal(supportVersion, choice.GetProperty("correction").GetProperty("version").GetInt32());
        HttpResponseMessage unresolved = await SendAsync(Post($"{ReviewsPath}/{correctionReview}/commit",
            Json(new { expected_review_version = 1, confirmed_summary_hash = Hash(correction) }), session: session));
        Assert.Equal(HttpStatusCode.BadRequest, unresolved.StatusCode);
        Assert.Equal(ImportErrorCodes.DuplicateDecisionRequired, await ErrorKindAsync(unresolved));
        Assert.Equal(2, await CountRowsAsync("statement_imports"));
        HttpResponseMessage reaffirm = await SendAsync(Patch($"{ReviewsPath}/{correctionReview}", Json(new
        {
            expected_review_version = 1,
            decisions = new[] { new { row_id = correctionRow.GetProperty("row_id").GetGuid(), reconciliation_action = "match", match_target = ownerTransaction } },
        }), session: session));
        Assert.Equal(HttpStatusCode.OK, reaffirm.StatusCode);
        JsonElement reaffirmed = await BodyAsync(reaffirm);
        Assert.Equal(0, reaffirmed.GetProperty("reconciliation").GetProperty("pending").GetInt32());
        HttpResponseMessage repeat = await SendAsync(Post($"{ReviewsPath}/{correctionReview}/commit",
            Json(new { expected_review_version = Version(reaffirmed), confirmed_summary_hash = Hash(reaffirmed) }), session: session));
        Assert.Equal(HttpStatusCode.Conflict, repeat.StatusCode);
        Assert.Equal(ImportErrorCodes.StatementRepeat, await ErrorKindAsync(repeat));
        Assert.Contains(supportId, (await BodyAsync(repeat)).GetProperty("existing_import_ids").EnumerateArray().Select(id => id.GetGuid()));
        Assert.Equal(2, await CountRowsAsync("statement_imports"));
        HttpResponseMessage overrideRepeat = await SendAsync(Patch($"{ReviewsPath}/{correctionReview}", Json(new
        {
            expected_review_version = Version(reaffirmed),
            decisions = Array.Empty<object>(),
            statement_override = true,
        }), session: session));
        Assert.Equal(HttpStatusCode.OK, overrideRepeat.StatusCode);
        JsonElement overridden = await BodyAsync(overrideRepeat);
        Assert.True(overridden.GetProperty("statement_override").GetBoolean());
        HttpResponseMessage correctionCommit = await SendAsync(Post($"{ReviewsPath}/{correctionReview}/commit",
            Json(new { expected_review_version = Version(overridden), confirmed_summary_hash = Hash(overridden) }), session: session));
        Assert.Equal(HttpStatusCode.Created, correctionCommit.StatusCode);
        JsonElement correctedStatement = (await BodyAsync(correctionCommit)).GetProperty("statement");
        Guid correctedId = correctedStatement.GetProperty("id").GetGuid();
        Assert.NotEqual(supportId, correctedId);
        Assert.Equal(1, correctedStatement.GetProperty("active_decisions").GetInt32());
        Assert.Equal(1, correctedStatement.GetProperty("suppressed_count").GetInt32());
        Assert.Equal(0, correctedStatement.GetProperty("imported_count").GetInt32());
        JsonElement oldSupport = await BodyAsync(await SendAsync(Get($"{ImportsPath}/{supportId}", session: session)));
        Assert.Equal(0, oldSupport.GetProperty("statement").GetProperty("active_decisions").GetInt32());
        Assert.Equal(supportVersion + 1, oldSupport.GetProperty("statement").GetProperty("version").GetInt32());
        Assert.Equal(1, oldSupport.GetProperty("statement").GetProperty("reconciliation").GetProperty("confirmed").GetInt32());
        Assert.Empty(oldSupport.GetProperty("evidence").EnumerateArray());
        Assert.Equal("1/39.00", await Money(session, 3));
        Assert.Equal("0/0.00", await Money(session, 4));
        HttpResponseMessage correctionReplay = await SendAsync(Post($"{ReviewsPath}/{correctionReview}/commit",
            Json(new { expected_review_version = Version(overridden), confirmed_summary_hash = Hash(overridden) }), session: session));
        Assert.Equal(HttpStatusCode.OK, correctionReplay.StatusCode);
        Assert.True((await BodyAsync(correctionReplay)).GetProperty("replayed").GetBoolean());

        HttpResponseMessage oldVersion = await PostReviewAsync(session, pdfFile, Options(account, "standard_bank_pdf", start, end, correction: new(supportId, supportVersion)));
        Assert.Equal(HttpStatusCode.Conflict, oldVersion.StatusCode);
        Assert.Equal(ImportErrorCodes.ReviewStale, await ErrorKindAsync(oldVersion));

        int correctedVersion = correctedStatement.GetProperty("version").GetInt32();
        HttpResponseMessage nextCorrection = await PostReviewAsync(session, pdfFile, Options(account, "standard_bank_pdf", start, end, correction: new(correctedId, correctedVersion)));
        Assert.Equal(HttpStatusCode.Created, nextCorrection.StatusCode);
        JsonElement nextBody = await BodyAsync(nextCorrection);
        Guid nextReview = nextBody.GetProperty("summary").GetProperty("id").GetGuid();
        HttpResponseMessage nextPatch = await SendAsync(Patch($"{ReviewsPath}/{nextReview}", Json(new
        {
            expected_review_version = 1,
            decisions = new[] { new { row_id = Rows(nextBody)[0].GetProperty("row_id").GetGuid(), reconciliation_action = "match", match_target = ownerTransaction } },
        }), session: session));
        Assert.Equal(HttpStatusCode.OK, nextPatch.StatusCode);
        JsonElement nextReady = await BodyAsync(nextPatch);
        long expectedOwned = (await BodyAsync(await SendAsync(Get($"{ImportsPath}/{correctedId}", session: session)))).GetProperty("expected_transaction_count").GetInt64();
        HttpResponseMessage deleted = await SendAsync(DeleteJson($"{ImportsPath}/{correctedId}", Json(new
        {
            expected_version = correctedVersion,
            expected_transaction_count = expectedOwned,
            confirm = true,
        }), session: session));
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        HttpResponseMessage staleSource = await SendAsync(Post($"{ReviewsPath}/{nextReview}/commit",
            Json(new { expected_review_version = Version(nextReady), confirmed_summary_hash = Hash(nextReady) }), session: session));
        Assert.Equal(HttpStatusCode.Conflict, staleSource.StatusCode);
        Assert.Equal(ImportErrorCodes.ReviewStale, await ErrorKindAsync(staleSource));
        Assert.Equal(2, await CountRowsAsync("statement_imports"));
        Assert.Equal(1, await CountRowsAsync("transactions"));
        JsonElement ownerFinal = await BodyAsync(await SendAsync(Get($"{ImportsPath}/{ownerStatementId}", session: session)));
        Assert.Equal("ARROW CAFE", ownerFinal.GetProperty("rows")[0].GetProperty("description").GetString());
        Assert.Equal("2026-03-31", ownerFinal.GetProperty("rows")[0].GetProperty("transaction_date").GetString());
        Assert.Equal("-39.00", ownerFinal.GetProperty("rows")[0].GetProperty("amount").GetString());
        Assert.Equal("1/39.00", await Money(session, 3));
    }

    [Theory]
    [InlineData("separate")]
    [InlineData("skip")]
    [InlineData("replace")]
    public async Task FnbAmbiguityAndCrossFormatGuardInteraction(string branch)
    {
        (string session, Guid customer) = await NewCustomerAsync();
        FinanceAuthority authority = new(customer, Tokens.HashToken(session));
        Guid account = await CreateAccountAsync(session);
        Guid expense = (await DefaultCategoriesAsync(session)).ExpenseCategoryId;
        DateOnly date = new(2026, 4, 5);
        Item csvOwner = new("csv-owner", 405, -1000, "SHOP ZERO");
        ImportReviewDetail owner = await Prepare(session, authority, account, [csvOwner], false, "fnb-guard");
        await Commit(authority, await Classify(authority, owner, expense));
        Item oldFnb = new("old", 405, -1000, "OLD SHOP", Missing: true);
        ParsedStatement oldParsed = new(StatementFormat.FnbChequePdf, [oldFnb.Parsed(0)], date, date, new Dictionary<string, string>(), [], []);
        ImportReviewDetail existing = await Store.CreateReviewAsync(authority, account, StatementSourceKind.FnbChequePdf, new ParserConfig(), date, date, oldParsed);
        Assert.Contains(ValidationCodes.DescriptionUnavailable, existing.Page.Rows[0].Warnings);
        Assert.Single(existing.Page.Rows[0].Reconciliation!.Edges);
        ImportReviewSummaryRecord existingReady = await Store.PatchReviewAsync(authority, existing.Summary.Id, 1,
            [Decide(existing.Page.Rows[0], keepWithoutDescription: true, category: expense, hasCategory: true)], null);
        ImportCommitResult existingCommit = await Commit(authority, existingReady);
        Assert.Equal(1, existingCommit.Summary.ImportedCount);
        Guid existingFnbTransaction = (await Store.GetStatementAsync(authority, existingCommit.Summary.Id, 1, 50)).Rows.Single().Id;
        Assert.Equal("OLD SHOP", (await Store.GetStatementAsync(authority, existingCommit.Summary.Id, 1, 50)).Rows.Single().Description);

        List<ParsedStatementRow> parsedRows = [new Item("new", 405, -1000, "NEW SHOP").Parsed(0)];
        if (branch == "skip") parsedRows.Add(new Item("extra", 406, -1100, "EXTRA SHOP").Parsed(1));
        ParsedStatement incomingParsed = new(StatementFormat.FnbChequePdf, parsedRows, date, date.AddDays(1), new Dictionary<string, string>(), [], []);
        ImportReviewDetail incoming = await Store.CreateReviewAsync(authority, account, StatementSourceKind.FnbChequePdf, new ParserConfig(), date, date.AddDays(1), incomingParsed);
        ImportReviewRowRecord row = incoming.Page.Rows.Single(r => r.Description == "NEW SHOP");
        Assert.Contains(StatementImportStore.AmbiguousDescriptionMatch, row.DuplicateReasons);
        Assert.Single(row.Reconciliation!.Edges);
        Assert.Equal(1, incoming.Page.Rows.Count(r => r.Reconciliation!.Edges.Length > 0));
        Guid csvTarget = row.Reconciliation.Edges[0].Id;
        Assert.Equal(ImportErrorCodes.InvalidRequest, (await Assert.ThrowsAsync<ImportStoreException>(() =>
            Store.PatchReviewAsync(authority, incoming.Summary.Id, 1, [Choose(row, "match", csvTarget)], null))).Error);

        ImportReviewSummaryRecord summary;
        if (branch == "separate")
        {
            ImportReviewSummaryRecord overridden = await Store.PatchReviewAsync(authority, incoming.Summary.Id, 1,
                [Decide(row, overrideValue: true)], null);
            Assert.Equal(1, overridden.Reconciliation!.Pending);
            Assert.Equal(ImportErrorCodes.DuplicateDecisionRequired, (await Assert.ThrowsAsync<ImportStoreException>(() => Commit(authority, overridden))).Error);
            summary = await Store.PatchReviewAsync(authority, incoming.Summary.Id, overridden.Version, [Choose(row, "separate")], null);
            ImportCommitResult committed = await Commit(authority, summary);
            Assert.Equal((1, 0, 0), (committed.Summary.ImportedCount, committed.Summary.SuppressedCount, committed.Summary.SkippedCount));
            Assert.Equal(3, await CountRowsAsync("transactions"));
            Assert.Equal("separate", await StringScalarAsync($"SELECT decision FROM statement_reconciliations WHERE supporting_import_id = '{committed.Summary.Id}'"));
            Assert.Null(await StringScalarAsync($"SELECT target_transaction_id::text FROM statement_reconciliations WHERE supporting_import_id = '{committed.Summary.Id}'"));
            Assert.Equal("OLD SHOP", (await Store.GetStatementAsync(authority, existingCommit.Summary.Id, 1, 50)).Rows.Single().Description);
        }
        else if (branch == "skip")
        {
            summary = await Store.PatchReviewAsync(authority, incoming.Summary.Id, 1, [Decide(row, skip: true)], null);
            ImportCommitResult committed = await Commit(authority, summary);
            Assert.Equal((1, 0, 1), (committed.Summary.ImportedCount, committed.Summary.SuppressedCount, committed.Summary.SkippedCount));
            Assert.Equal(3, await CountRowsAsync("transactions"));
            Assert.Equal("skip", await StringScalarAsync($"SELECT decision FROM statement_reconciliations WHERE supporting_import_id = '{committed.Summary.Id}'"));
            Assert.Null(await StringScalarAsync($"SELECT target_transaction_id::text FROM statement_reconciliations WHERE supporting_import_id = '{committed.Summary.Id}'"));
            Assert.Equal("OLD SHOP", (await Store.GetStatementAsync(authority, existingCommit.Summary.Id, 1, 50)).Rows.Single().Description);
        }
        else
        {
            summary = await Store.PatchReviewAsync(authority, incoming.Summary.Id, 1,
                [Decide(row, replaceExistingDescription: true, replaceTransactionId: existingFnbTransaction)], null);
            ImportCommitResult committed = await Commit(authority, summary);
            Assert.Equal((0, 1, 0), (committed.Summary.ImportedCount, committed.Summary.SuppressedCount, committed.Summary.SkippedCount));
            Assert.Equal(2, await CountRowsAsync("transactions"));
            Assert.Equal(0, await CountWhereAsync("statement_reconciliations", $"supporting_import_id = '{committed.Summary.Id}'"));
            Assert.Equal("NEW SHOP", (await Store.GetStatementAsync(authority, existingCommit.Summary.Id, 1, 50)).Rows.Single().Description);
        }
        Assert.Equal(0, summary.Reconciliation!.Confirmed);
    }

    [Fact]
    public async Task LegacyReviewWithoutReconciliationStateRefreshesAndCommits()
    {
        (string session, Guid customer) = await NewCustomerAsync();
        FinanceAuthority authority = new(customer, Tokens.HashToken(session));
        Guid account = await CreateAccountAsync(session);
        Guid expense = (await DefaultCategoriesAsync(session)).ExpenseCategoryId;
        JsonElement upload = await BodyAsync(await PostReviewAsync(session, CsvBytes(new Item("legacy", 404, -1000, "LEGACY SHOP")), Options(account, "generic_csv", new(2026, 4, 1), new(2026, 4, 30), GenericConfig())));
        Guid reviewId = upload.GetProperty("summary").GetProperty("id").GetGuid();
        await ExecuteSqlAsync($"UPDATE import_review_rows SET reconciliation_state = NULL WHERE review_id = '{reviewId}'");
        ImportReviewDetail stale = await Store.GetReviewAsync(authority, reviewId, 1, 50);
        Assert.True(stale.Summary.NeedsRefresh);
        Assert.Null(stale.Summary.Reconciliation);
        Assert.All(stale.Page.Rows, row => Assert.Null(row.Reconciliation));
        ImportReviewSummaryRecord refreshed = await Store.RefreshReviewAsync(authority, reviewId, 1);
        Assert.Equal(0, refreshed.Reconciliation!.Pending);
        Assert.Equal(0, refreshed.Reconciliation.Ambiguous);
        ImportReviewDetail current = await Store.GetReviewAsync(authority, reviewId, 1, 50);
        Assert.False(current.Summary.NeedsRefresh);
        Assert.NotNull(current.Page.Rows[0].Reconciliation);
        ImportReviewSummaryRecord ready = await Store.PatchReviewAsync(authority, reviewId, refreshed.Version,
            [Decide(current.Page.Rows[0], category: expense, hasCategory: true)], null);
        ImportCommitResult committed = await Commit(authority, ready);
        Assert.Equal(1, committed.Summary.ImportedCount);
        Assert.Equal("1/10.00", await Money(session, 4));
    }

    [Fact]
    public async Task ReconciliationSurfacesKeepPrivateDescriptionsOutOfLogsErrorsAndReceipts()
    {
        (string session, Guid customer) = await NewCustomerAsync();
        Guid account = await CreateAccountAsync(session);
        Guid expense = (await DefaultCategoriesAsync(session)).ExpenseCategoryId;
        DateOnly start = new(2026, 3, 1);
        DateOnly end = new(2026, 4, 30);
        const string ownerSentinel = "SentinelOwner_9931";
        const string incomingSentinel = ownerSentinel + " 31/03";
        byte[] ownerFile = CsvBytes(new Item("owner", 331, -3900, ownerSentinel));
        byte[] supportFile = StandardPdfBytes(new Item("support", 401, -3900, incomingSentinel));
        Factory.LogCapture.Clear();

        HttpResponseMessage ownerResponse = await PostReviewAsync(session, ownerFile, Options(account, "generic_csv", start, end, GenericConfig()));
        Assert.Equal(HttpStatusCode.Created, ownerResponse.StatusCode);
        JsonElement ownerBody = await BodyAsync(ownerResponse);
        Guid ownerReview = ownerBody.GetProperty("summary").GetProperty("id").GetGuid();
        HttpResponseMessage ownerPatch = await SendAsync(Patch($"{ReviewsPath}/{ownerReview}", Json(new
        {
            expected_review_version = 1,
            decisions = new[] { new { row_id = Rows(ownerBody)[0].GetProperty("row_id").GetGuid(), selected_category_id = expense } },
        }), session: session));
        Assert.Equal(HttpStatusCode.OK, ownerPatch.StatusCode);
        JsonElement ownerPatched = await BodyAsync(ownerPatch);
        HttpResponseMessage ownerCommit = await SendAsync(Post($"{ReviewsPath}/{ownerReview}/commit",
            Json(new { expected_review_version = Version(ownerPatched), confirmed_summary_hash = Hash(ownerPatched) }), session: session));
        Assert.Equal(HttpStatusCode.Created, ownerCommit.StatusCode);
        string ownerCommitText = await ownerCommit.Content.ReadAsStringAsync();
        Assert.DoesNotContain(ownerSentinel, ownerCommitText);

        HttpResponseMessage supportResponse = await PostReviewAsync(session, supportFile, Options(account, "standard_bank_pdf", start, end));
        Assert.Equal(HttpStatusCode.Created, supportResponse.StatusCode);
        JsonElement supportBody = await BodyAsync(supportResponse);
        Guid supportReview = supportBody.GetProperty("summary").GetProperty("id").GetGuid();
        Guid supportRow = Rows(supportBody)[0].GetProperty("row_id").GetGuid();
        string candidateBody = Json(new { candidate_row_id = supportRow, expected_review_version = 1, page = 1 });
        HttpResponseMessage candidateResponse = await SendAsync(Post($"{ReviewsPath}/{supportReview}/query", candidateBody, session: session));
        Assert.Equal(HttpStatusCode.OK, candidateResponse.StatusCode);
        JsonElement candidate = (await BodyAsync(candidateResponse)).GetProperty("items")[0];
        Guid target = candidate.GetProperty("id").GetGuid();
        Assert.Equal(ownerSentinel, candidate.GetProperty("description").GetString());
        string storedReviewState = await StringScalarAsync($"SELECT reconciliation_state::text FROM import_review_rows WHERE review_id = '{supportReview}'") ?? string.Empty;
        Assert.DoesNotContain(ownerSentinel, storedReviewState);
        Assert.DoesNotContain(incomingSentinel, storedReviewState);

        (string foreignSession, _) = await NewCustomerAsync();
        HttpResponseMessage foreign = await SendAsync(Post($"{ReviewsPath}/{supportReview}/query", candidateBody, session: foreignSession));
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        string foreignText = await foreign.Content.ReadAsStringAsync();
        Assert.DoesNotContain(ownerSentinel, foreignText);
        Assert.DoesNotContain(incomingSentinel, foreignText);
        Assert.DoesNotContain(target.ToString(), foreignText);
        Assert.Equal(["error"], (await BodyAsync(foreign)).EnumerateObject().Select(property => property.Name));

        HttpResponseMessage invalid = await SendAsync(Patch($"{ReviewsPath}/{supportReview}", Json(new
        {
            expected_review_version = 1,
            decisions = new[] { new { row_id = supportRow, reconciliation_action = "match", match_target = Guid.NewGuid() } },
        }), session: session));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        string invalidText = await invalid.Content.ReadAsStringAsync();
        Assert.DoesNotContain(ownerSentinel, invalidText);
        Assert.DoesNotContain(incomingSentinel, invalidText);
        Assert.Equal(["error"], (await BodyAsync(invalid)).EnumerateObject().Select(property => property.Name));

        HttpResponseMessage staleCommit = await SendAsync(Post($"{ReviewsPath}/{supportReview}/commit",
            Json(new { expected_review_version = 99, confirmed_summary_hash = Hash(supportBody) }), session: session));
        Assert.Equal(HttpStatusCode.Conflict, staleCommit.StatusCode);
        Assert.Equal(ImportErrorCodes.VersionConflict, await ErrorKindAsync(staleCommit));
        Assert.Equal(["error"], (await BodyAsync(staleCommit)).EnumerateObject().Select(property => property.Name));
        Assert.DoesNotContain(incomingSentinel, await staleCommit.Content.ReadAsStringAsync());

        HttpResponseMessage chosen = await SendAsync(Patch($"{ReviewsPath}/{supportReview}", Json(new
        {
            expected_review_version = 1,
            decisions = new[] { new { row_id = supportRow, reconciliation_action = "match", match_target = target } },
        }), session: session));
        Assert.Equal(HttpStatusCode.OK, chosen.StatusCode);
        JsonElement chosenBody = await BodyAsync(chosen);
        HttpResponseMessage commit = await SendAsync(Post($"{ReviewsPath}/{supportReview}/commit",
            Json(new { expected_review_version = Version(chosenBody), confirmed_summary_hash = Hash(chosenBody) }), session: session));
        Assert.Equal(HttpStatusCode.Created, commit.StatusCode);
        string commitText = await commit.Content.ReadAsStringAsync();
        Assert.DoesNotContain(ownerSentinel, commitText);
        Assert.DoesNotContain(incomingSentinel, commitText);
        Assert.DoesNotContain(target.ToString(), commitText);
        Guid supportStatement = (await BodyAsync(commit)).GetProperty("statement").GetProperty("id").GetGuid();
        string storedEvidence = await StringScalarAsync($"""
            SELECT COALESCE(string_agg(decision || ':' || source_slot::text || ':' || COALESCE(target_transaction_id::text, '') || ':' || COALESCE(supporting_date::text, ''), '|' ORDER BY source_slot), '')
            FROM statement_reconciliations WHERE supporting_import_id = '{supportStatement}'
            """) ?? string.Empty;
        Assert.DoesNotContain(ownerSentinel, storedEvidence);
        Assert.DoesNotContain(incomingSentinel, storedEvidence);
        HttpResponseMessage detail = await SendAsync(Get($"{ImportsPath}/{supportStatement}", session: session));
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        string detailText = await detail.Content.ReadAsStringAsync();
        Assert.DoesNotContain(ownerSentinel, detailText);
        Assert.DoesNotContain(incomingSentinel, detailText);

        string logs = string.Join('\n', Factory.LogCapture.Snapshot());
        Assert.DoesNotContain(ownerSentinel, logs);
        Assert.DoesNotContain(incomingSentinel, logs);
        Assert.DoesNotContain(target.ToString(), logs);
        Assert.Contains("audit.import_review_created", logs);
        Assert.Contains("audit.import_committed", logs);
        Assert.DoesNotContain(ownerSentinel, supportResponse.RequestMessage?.RequestUri?.ToString() ?? string.Empty);
        Assert.DoesNotContain(incomingSentinel, supportResponse.RequestMessage?.RequestUri?.ToString() ?? string.Empty);

        long expectedOwned = (await BodyAsync(detail)).GetProperty("expected_transaction_count").GetInt64();
        HttpResponseMessage deleted = await SendAsync(DeleteJson($"{ImportsPath}/{supportStatement}", Json(new
        {
            expected_version = 1,
            expected_transaction_count = expectedOwned,
            confirm = true,
        }), session: session));
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        Assert.Equal(0L, await CountWhereAsync("statement_reconciliations", $"supporting_import_id = '{supportStatement}'"));
        Assert.Equal(1L, await CountRowsAsync("transactions"));
        Assert.Equal("1/39.00", await Money(session, 3));
        Assert.Equal("0/0.00", await Money(session, 4));
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task LabelledImports(string run, bool pdfFirst)
    {
        (string session, Guid customer) = await NewCustomerAsync();
        FinanceAuthority authority = new(customer, Tokens.HashToken(session));
        Guid account = await CreateAccountAsync(session);
        Guid expense = (await DefaultCategoriesAsync(session)).ExpenseCategoryId;
        Item[] first = FileRows(run, pdfFirst);
        Item[] second = FileRows(run, !pdfFirst);
        Task<ImportReviewDetail> Later() => Prepare(session, authority, account, second, !pdfFirst, run);
        ImportReviewDetail owner = await Prepare(session, authority, account, first, pdfFirst, run);
        ImportReviewDetail? concurrent = run == "D-race" ? await Later() : null;
        ImportCommitResult original = await Commit(authority, await Classify(authority, owner, expense, tag: run == "D-retry" ? await CreateTagAsync(session, "Chosen") : null));
        int[] months = run is "C" or "S" ? [5] : [3, 4];
        async Task<string> Totals()
        {
            List<string> totals = [];
            foreach (int month in months)
            {
                totals.Add(await Money(session, month));
            }

            return string.Join(",", totals);
        }
        string before = await Totals();
        if (run == "R")
        {
            for (int i = 0; i < 2; i++)
            {
                ImportReviewDetail repeat = await Prepare(session, authority, account, first, false, i == 0 ? run : "R-crlf");
                Measure("repeat", repeat);
                ImportReviewSummaryRecord ready = await Classify(authority, repeat, expense);
                await Assert.ThrowsAsync<StatementRepeatException>(() => Commit(authority, ready));
                ready = await Store.PatchReviewAsync(authority, ready.Id, ready.Version, [], true);
                Assert.Equal(2, (await Commit(authority, ready)).Summary.SuppressedCount);
                Assert.True((await Commit(authority, ready)).Replayed);
            }
        }
        ImportReviewDetail later = concurrent ?? await Later();
        if (concurrent != null)
        {
            ImportReviewSummaryRecord stale = later.Summary;
            await Assert.ThrowsAsync<ImportStoreException>(() => Commit(authority, stale));
            await Store.RefreshReviewAsync(authority, stale.Id, stale.Version);
            later = await Store.GetReviewAsync(authority, stale.Id, 1, 50);
        }
        Measure($"{run} pdfFirst={pdfFirst}", later);
        ImportReviewSummaryRecord summary = await Classify(authority, later, expense);
        ImportReviewDetail classified = await Store.GetReviewAsync(authority, summary.Id, 1, 50);
        Assert.Equal(summary.Reconciliation, classified.Summary.Reconciliation);
        ReconciliationCounts counts = summary.Reconciliation!;
        Assert.Equal(0, counts.Confirmed);
        bool ambiguous = run is "A" or "A-skip" or "D-keep" or "D-skip" or "D-remove";
        int pairs = run switch
        {
            "F" or "P" or "P-default" or "E-owner" or "E-support" or "D-race" => 3,
            "S" or "C" or "T" => 2,
            "X31/03" or "D-retry" or "D-add" or "D-abandon" or "O" => 1,
            _ => ambiguous ? 4 : 0,
        };
        Assert.Equal(pairs, counts.Pairs);
        Assert.Equal(ambiguous ? 2 : pairs, counts.Candidates);
        Assert.Equal(ambiguous ? 2 : 0, counts.Ambiguous);
        Assert.Equal(ambiguous ? 0 : pairs, counts.Singles);
        Assert.Equal(ambiguous ? 2 : 0, counts.Pending);
        IReadOnlyList<ImportReviewRowRecord> incoming = classified.Page.Rows;
        IReadOnlyList<ImportStatementRowRecord> owned = (await Store.GetStatementAsync(authority, original.Summary.Id, 1, 50)).Rows;
        Dictionary<Guid, string> ownerLabels = owned.ToDictionary(r => r.Id, r => first[r.SourceRowNumber - 1].Label);
        int distinctOffers = incoming.Sum(row => row.Reconciliation!.Edges.Count(edge => ownerLabels[edge.Id] != second[row.SourceRowNumber - 1].Label));
        int missed = incoming.Count(row => !row.Reconciliation!.ExactDefault && ownerLabels.ContainsValue(second[row.SourceRowNumber - 1].Label) &&
            !row.Reconciliation.Edges.Any(edge => ownerLabels[edge.Id] == second[row.SourceRowNumber - 1].Label));
        int expectedDistinct = ambiguous ? 3 : run is "S" or "C" or "O" ? 1 : 0;
        Assert.Equal(expectedDistinct, distinctOffers);
        Assert.Equal(0, missed);
        output.WriteLine($"{run} pdfFirst={pdfFirst}: distinct offers={distinctOffers}, missed true copies={missed}");
        Guid Owner(string label) => owned.Single(r => first[r.SourceRowNumber - 1].Label == label).Id;
        async Task Blocked()
        {
            ImportStoreException refusal = await Assert.ThrowsAsync<ImportStoreException>(() => Commit(authority, summary));
            Assert.Equal(ImportErrorCodes.DuplicateDecisionRequired, refusal.Error);
            Assert.Equal(before, await Totals());
        }
        async Task Decide(params ImportDecision[] choices) => summary = await Store.PatchReviewAsync(authority, summary.Id, summary.Version, choices, null);
        if (ambiguous || run is "S" or "C")
        {
            if (ambiguous) await Blocked();
            Guid target = Owner(first[0].Label);
            int copy = run == "C" ? 1 : 0;
            await Decide(Choose(incoming[copy], "match", target));
            Assert.Equal(1, summary.Reconciliation!.Pending);
            await Blocked();
            await Assert.ThrowsAsync<ImportStoreException>(() => Decide(Choose(incoming[1 - copy], "match", target)));
            await Decide(Choose(incoming[1 - copy], run is "C" or "A-skip" or "D-skip" ? "skip" : "separate"));
        }
        else if (run == "O")
        {
            await Decide(Choose(incoming[1], "separate"));
        }
        else if (pairs > 0 && run is not ("P-default" or "D-add" or "D-abandon"))
        {
            if (run == "X31/03") Assert.Equal(pdfFirst ? "existing_date_clue" : "incoming_date_clue", Assert.Single(incoming[0].Reconciliation!.Edges).Reason);
            await Decide(incoming.Where(r => r.Reconciliation!.Edges.Length != 0).Select(r => Choose(r, "match", Owner(second[r.SourceRowNumber - 1].Label))).ToArray());
        }
        if (run == "D-abandon")
        {
            Assert.False((await Store.AbandonReviewAsync(authority, summary.Id, summary.Version)).Committed);
            Assert.Equal(before, await Totals());
            output.WriteLine($"{run}: no commit, reports unchanged at {before}");

            return;
        }
        if (run is "D-keep" or "D-skip" or "X31/03")
        {
            ReconciliationCounts? unchanged = summary.Reconciliation;
            summary = await Store.RefreshReviewAsync(authority, summary.Id, summary.Version);
            Assert.Equal(unchanged, summary.Reconciliation);
            using KitFactory restarted = new();
            StatementImportStore loaded = restarted.Services.GetRequiredService<StatementImportStore>();
            ImportReviewDetail reread = await loaded.GetReviewAsync(authority, summary.Id, 1, 50);
            Assert.Equal(unchanged, reread.Summary.Reconciliation);
            Assert.Equal(Owner(first[0].Label), reread.Page.Rows[0].Reconciliation!.Target);
            if (run == "X31/03")
            {
                Assert.Equal(incoming[0].Reconciliation!.Edges, reread.Page.Rows[0].Reconciliation!.Edges);
            }
            else
            {
                Assert.Equal(run == "D-keep" ? "separate" : "skip", reread.Page.Rows[1].Reconciliation!.Action);
            }
        }
        if (run is "D-remove" or "D-add")
        {
            if (run == "D-remove")
            {
                await Store.DeleteStatementAsync(authority, original.Summary.Id, original.Summary.Version, first.Length, true);
            }
            else
            {
                ImportReviewDetail contender = await Prepare(session, authority, account, [new("D3", 331, -2350, "THIRD")], false, run);
                await Commit(authority, await Classify(authority, contender, expense));
            }
            ImportStoreException error = await Assert.ThrowsAsync<ImportStoreException>(() => Commit(authority, summary));
            Assert.Equal(ImportErrorCodes.ReviewStale, error.Error);
            Assert.True((await Store.GetReviewAsync(authority, summary.Id, 1, 50)).Summary.NeedsRefresh);
            ImportReviewSummaryRecord changed = await Store.RefreshReviewAsync(authority, summary.Id, summary.Version);
            Assert.Equal(run == "D-remove" ? 2 : 1, changed.Reconciliation!.Pending);
            Assert.Equal(run == "D-remove" ? 0 : 2, changed.Reconciliation.Pairs);
            Assert.Equal(0, changed.Reconciliation.Confirmed);
            Measure($"{run} after refresh", await Store.GetReviewAsync(authority, summary.Id, 1, 50));
            string unchanged = await Totals();
            Assert.Equal(ImportErrorCodes.DuplicateDecisionRequired, (await Assert.ThrowsAsync<ImportStoreException>(() => Commit(authority, changed))).Error);
            Assert.Equal(unchanged, await Totals());
            output.WriteLine($"{run} {error.Error}: {before} -> {await Totals()}");

            return;
        }
        ImportCommitResult result = await Commit(authority, summary);
        Assert.True((await Commit(authority, summary)).Replayed);
        if (run == "D-retry")
        {
            using KitFactory restarted = new();
            StatementImportStore loaded = restarted.Services.GetRequiredService<StatementImportStore>();
            ImportCommitResult replay = await loaded.CommitReviewAsync(authority, summary.Id, summary.Version, summary.SummaryHash);
            Assert.True(replay.Replayed);
            Assert.Equal(result.Summary.Id, replay.Summary.Id);
            Assert.Equal(1, await CountWhereAsync("transactions", $"id = '{Owner("F2")}' AND category_id = '{expense}' AND category_confirmed AND NOT is_hidden_by_user AND version = 1"));
            Assert.Equal(1, await CountWhereAsync("transaction_merchant_tags", $"transaction_id = '{Owner("F2")}'"));
            Assert.Equal(1, await CountRowsAsync("statement_reconciliations"));
        }
        if (run == "X31/03")
        {
            ImportStatementRowRecord retained = Assert.Single((await Store.GetStatementAsync(authority, original.Summary.Id, 1, 50)).Rows);
            Assert.Equal(first[0].Text, retained.Description);
            Assert.Equal(first[0].Date, retained.TransactionDate);
            ActiveEvidence evidence = Assert.Single((await Store.GetStatementAsync(authority, result.Summary.Id, 1, 50)).Evidence!);
            Assert.Equal(second[0].Date, evidence.SupportingDate);
            Assert.Equal(first[0].Date, evidence.CountedDate);
        }
        Assert.Equal(summary.Reconciliation, result.Summary.Reconciliation);
        Assert.Equal(result.Summary.TotalRows, result.Summary.ImportedCount + result.Summary.SuppressedCount + result.Summary.SkippedCount);
        if (run == "C")
        {
            Assert.Equal("1/9.00", await Totals());
            CorrectionSource source = new(result.Summary.Id, result.Summary.Version);
            ImportStatementDetail wrong = await Store.GetStatementAsync(authority, source.Id, 1, 50);
            Assert.Equal(2, wrong.Summary.ActiveDecisions);
            ActiveEvidence wrongMatch = Assert.Single(wrong.Evidence!, evidence => evidence.Decision == "match");
            ActiveEvidence originalSkip = Assert.Single(wrong.Evidence!, evidence => evidence.Decision == "skip");
            await Assert.ThrowsAsync<ImportStoreException>(() => Prepare(session, authority, account, first, false, run, source));
            Assert.Equal("1/9.00", await Totals());
            ImportStatementDetail unchanged = await Store.GetStatementAsync(authority, source.Id, 1, 50);
            Assert.Equal(source.Version, unchanged.Summary.Version);
            Assert.Equal(wrong.Evidence, unchanged.Evidence);
            ImportReviewDetail correction = await Prepare(session, authority, account, second, true, run, source);
            Measure("C later PDF correction", correction);
            Assert.Equal(2, correction.Summary.Reconciliation!.Pending);
            summary = await Classify(authority, correction, expense);
            string path = $"{ReviewsPath}/{summary.Id}";
            HttpResponseMessage correctionPatch = await SendAsync(Patch(path, Json(new
            {
                expected_review_version = summary.Version,
                decisions = new object[]
                {
                    new { row_id = correction.Page.Rows[0].RowId, reconciliation_action = "match", match_target = Owner("S1") },
                    new { row_id = correction.Page.Rows[1].RowId, reconciliation_action = "separate" },
                },
            }), session: session));
            Assert.Equal(HttpStatusCode.OK, correctionPatch.StatusCode);
            JsonElement corrected = await BodyAsync(correctionPatch);
            HttpResponseMessage repeatRefusal = await SendAsync(Post($"{path}/commit",
                Json(new { expected_review_version = Version(corrected), confirmed_summary_hash = Hash(corrected) }), session: session));
            Assert.Equal(HttpStatusCode.Conflict, repeatRefusal.StatusCode);
            Assert.Equal(ImportErrorCodes.StatementRepeat, await ErrorKindAsync(repeatRefusal));
            Assert.Equal("1/9.00", await Totals());
            JsonElement acknowledged = await BodyAsync(await SendAsync(Patch(path, Json(new
            {
                expected_review_version = Version(corrected),
                decisions = Array.Empty<object>(),
                statement_override = true,
            }), session: session)));
            summary = (await Store.GetReviewAsync(authority, summary.Id, 1, 50)).Summary;
            HttpResponseMessage committed = await SendAsync(Post($"{path}/commit",
                Json(new { expected_review_version = Version(acknowledged), confirmed_summary_hash = Hash(acknowledged) }), session: session));
            Assert.Equal(HttpStatusCode.Created, committed.StatusCode);
            result = await Commit(authority, summary);
            Assert.True(result.Replayed);
            Assert.Equal(1, result.Summary.ImportedCount);
            Assert.Equal(0, result.Summary.SkippedCount);
            ImportStatementDetail retired = await Store.GetStatementAsync(authority, source.Id, 1, 50);
            Assert.Equal(source.Version + 1, retired.Summary.Version);
            Assert.Equal(0, retired.Summary.ActiveDecisions);
            Assert.Equal(1, result.Summary.Reconciliation!.Confirmed);
            ImportStatementDetail correctedDetail = await Store.GetStatementAsync(authority, result.Summary.Id, 1, 50);
            Assert.Equal("TIDE SNACK POS CD", Assert.Single(correctedDetail.Rows).Description);
            ActiveEvidence trueMatch = Assert.Single(correctedDetail.Evidence!, evidence => evidence.Decision == "match");
            Assert.Equal(originalSkip.Slot, trueMatch.Slot);
            Assert.Equal(wrongMatch.Slot, Assert.Single(correctedDetail.Evidence!, evidence => evidence.Decision == "separate").Slot);
            ImportStatementRowRecord retained = Assert.Single((await Store.GetStatementAsync(authority, original.Summary.Id, 1, 50)).Rows);
            Assert.Equal(Assert.Single(owned) with { Tags = retained.Tags }, retained);
            Assert.Empty(retained.Tags);
            Assert.Equal(1, await CountWhereAsync("transactions", $"id = '{retained.Id}' AND category_id = '{expense}' AND category_confirmed AND version = 1"));
        }
        string after = await Totals();
        output.WriteLine($"{run} pdfFirst={pdfFirst}: new/represented/skip={result.Summary.ImportedCount}/{result.Summary.SuppressedCount}/{result.Summary.SkippedCount} {before} -> {after}");
        if (run.StartsWith("E-", StringComparison.Ordinal))
        {
            ImportStatementSummary support = result.Summary;
            Assert.Equal(3, support.ActiveDecisions);
            support = await Store.SetStatementVisibilityAsync(authority, support.Id, true, support.Version, 0, true);
            Assert.Equal(after, await Totals());
            support = await Store.SetStatementVisibilityAsync(authority, support.Id, false, support.Version, 0, true);
            ImportStatementSummary target = original.Summary;
            target = await Store.SetStatementVisibilityAsync(authority, target.Id, true, target.Version, target.ImportedCount, true);
            string hidden = await Totals();
            Assert.Equal("0/0.00,0/0.00", hidden);
            Assert.Equal(4, (await Prepare(session, authority, account, first, pdfFirst, run)).Summary.SuppressedCount);
            target = await Store.SetStatementVisibilityAsync(authority, target.Id, false, target.Version, target.ImportedCount, true);
            Assert.Equal(after, await Totals());
            ImportStatementSummary deleted = run == "E-owner" ? target : support;
            await Store.DeleteStatementAsync(authority, deleted.Id, deleted.Version, deleted.ImportedCount, true);
            output.WriteLine($"{run} hidden={hidden} deleted={await Totals()}");
            Assert.Equal(run == "E-owner" ? 0 : 4, (await Prepare(session, authority, account, first, pdfFirst, run)).Summary.SuppressedCount);
            Assert.Equal(run == "E-owner" ? hidden : before, await Totals());
            if (run == "E-owner") Assert.Equal(0, (await Store.GetStatementAsync(authority, result.Summary.Id, 1, 50)).Summary.ActiveDecisions);
            else Assert.Equal(ImportErrorCodes.ImportDeleted, (await Assert.ThrowsAsync<ImportStoreException>(() => Commit(authority, summary))).Error);
        }
        Assert.Equal(run switch
        {
            "P" when !pdfFirst => "5/92.50,1/17.00",
            "P" => "4/53.50,2/56.00",
            "P-default" => "7/124.00,2/56.00",
            "A" or "D-keep" => "0/0.00,3/15.00",
            "S" or "C" => "2/18.00",
            "O" => "0/0.00,3/23.00",
            "X30/02" or "X30/03" or "X31/03 30/03" => "1/39.00,1/39.00",
            _ => before,
        }, after);
    }
}
