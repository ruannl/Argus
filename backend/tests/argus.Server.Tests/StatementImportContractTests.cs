using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using argus.Server.Data;
using argus.Server.Imports;
using Microsoft.Extensions.DependencyInjection;

namespace argus.Server.Tests;

public sealed class StatementImportContractTests(KitFactory factory) : ApiTestBase(factory)
{
    private const string ImportsPath = "/v1/finance/imports";
    private const string ReviewsPath = "/v1/finance/imports/reviews";
    private const string InspectPath = "/v1/finance/imports/inspect";

    private async Task<(string Session, Guid CustomerId)> NewCustomerAsync()
    {
        var email = UniqueEmail();
        var session = await RegisterVerifyLoginAsync(email);
        var me = await SendAsync(Get("/v1/me", session: session));
        Assert.Equal(HttpStatusCode.OK, me.StatusCode);

        return (session, (await BodyAsync(me)).GetProperty("id").GetGuid());
    }

    private async Task<Guid> CreateAccountAsync(string session, string name = "Cheque")
    {
        var response = await SendAsync(Post("/v1/finance/accounts", Json(new { display_name = name }), session: session));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        return (await BodyAsync(response)).GetProperty("id").GetGuid();
    }

    private async Task<JsonElement> InspectAsync(string session,
                                                 Guid accountId,
                                                 byte[] file,
                                                 string sourceKind = "fnb")
    {
        var options = Json(new { financial_account_id = accountId, source_kind = sourceKind, });
        var response = await SendAsync(MultipartPost(InspectPath, file, options, session: session));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        return await BodyAsync(response);
    }

    private async Task<JsonElement> PrepareAsync(string session,
                                                 Guid accountId,
                                                 byte[] file,
                                                 DateOnly start,
                                                 DateOnly end,
                                                 string sourceKind = "fnb",
                                                 object? parserConfig = null,
                                                 string? sourceFilename = null)
    {
        string options = sourceFilename is null
            ? Json(new { financial_account_id = accountId, source_kind = sourceKind, parser_config = parserConfig, start_date = start.ToString("yyyy-MM-dd"), end_date = end.ToString("yyyy-MM-dd"), currency = "ZAR", confirm_zar = true, })
            : Json(new { financial_account_id = accountId, source_kind = sourceKind, source_filename = sourceFilename, parser_config = parserConfig, start_date = start.ToString("yyyy-MM-dd"), end_date = end.ToString("yyyy-MM-dd"), currency = "ZAR", confirm_zar = true, });
        var response = await SendAsync(MultipartPost(ReviewsPath, file, options, session: session));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        return await BodyAsync(response);
    }

    private static JsonElement Summary(JsonElement review) =>
        review.TryGetProperty("summary", out var summary) ? summary : review;

    private static int Version(JsonElement review) =>
        Summary(review).GetProperty("version").GetInt32();

    private static string Hash(JsonElement review) =>
        Summary(review).GetProperty("summary_hash").GetString()!;

    private static JsonElement[] Rows(JsonElement review) =>
        review.GetProperty("page").GetProperty("rows").EnumerateArray().ToArray();

    private static string[] ImmutableRowSignatures(JsonElement review) =>
        Rows(review)
            .Select(row =>
            {
                JsonElement raw = row.GetProperty("raw_values");
                static string Raw(JsonElement values, string name) =>
                    values.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
                        ? value.GetString()!
                        : string.Empty;
                static string Codes(JsonElement row, string name) =>
                    string.Join(
                        ",",
                        row.GetProperty(name).EnumerateArray()
                            .Select(value => value.GetString() ?? string.Empty)
                            .Order(StringComparer.Ordinal));

                return string.Join(
                    '\u001f',
                    row.GetProperty("row_id").GetString(),
                    row.GetProperty("source_line").GetInt32().ToString(CultureInfo.InvariantCulture),
                    row.GetProperty("source_page").ValueKind == JsonValueKind.Null
                        ? "null"
                        : row.GetProperty("source_page").GetInt32().ToString(CultureInfo.InvariantCulture),
                    row.GetProperty("source_row_number").GetInt32().ToString(CultureInfo.InvariantCulture),
                    Raw(raw, "date"),
                    Raw(raw, "description"),
                    Raw(raw, "amount"),
                    Raw(raw, "flow_column"),
                    row.GetProperty("transaction_date").GetRawText(),
                    row.GetProperty("description").GetString(),
                    row.GetProperty("amount").GetRawText(),
                    Codes(row, "validation_codes"),
                    Codes(row, "warnings"),
                    row.GetProperty("skip").GetBoolean().ToString(),
                    row.GetProperty("override").GetBoolean().ToString());
            })
            .ToArray();

    private static object CommitBody(JsonElement review) => new
    {
        expected_review_version = Version(review),
        confirmed_summary_hash = Hash(review),
    };

    [Fact]
    public async Task InspectFnbReturnsPreviewAndPersistsNothing()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var file = StatementFixtureBuilder.BuildFnbCsv(10, chequeAccount: false).Bytes;

        var inspect = await InspectAsync(session, accountId, file);

        Assert.Equal("fnb_csv", inspect.GetProperty("detected_source_kind").GetString());
        Assert.True(inspect.GetProperty("can_prepare").GetBoolean());
        Assert.Equal(10, inspect.GetProperty("preview").GetArrayLength());
        Assert.Equal(0L, await CountRowsAsync("import_reviews"));
        Assert.Equal(0L, await CountRowsAsync("statement_imports"));
        Assert.Equal(0L, await CountRowsAsync("transactions"));
    }

    [Fact]
    public async Task PrepareCommitHistoryAndDetailFlow()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var file = StatementFixtureBuilder.BuildFnbCsv(3, chequeAccount: false).Bytes;

        var review = await PrepareAsync(session, accountId, file, new DateOnly(2024, 1, 1), new DateOnly(2024, 1, 31));
        Assert.Equal(3, review.GetProperty("summary").GetProperty("imported_count").GetInt32());
        Assert.Equal(3, Rows(review).Length);

        var commit = await SendAsync(Post($"{ReviewsPath}/{review.GetProperty("summary").GetProperty("id").GetGuid()}/commit", Json(CommitBody(review)), session: session));
        Assert.Equal(HttpStatusCode.Created, commit.StatusCode);
        var commitBody = await BodyAsync(commit);
        Assert.False(commitBody.GetProperty("replayed").GetBoolean());
        var statementId = commitBody.GetProperty("statement").GetProperty("id").GetGuid();
        Assert.Equal(3, commitBody.GetProperty("statement").GetProperty("imported_count").GetInt32());

        var history = await SendAsync(Get($"{ImportsPath}?limit=10", session: session));
        Assert.Equal(HttpStatusCode.OK, history.StatusCode);
        var items = (await BodyAsync(history)).GetProperty("items");
        Assert.Equal(1, items.GetArrayLength());
        Assert.Equal(statementId, items[0].GetProperty("id").GetGuid());

        var detail = await SendAsync(Get($"{ImportsPath}/{statementId}", session: session));
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        var detailBody = await BodyAsync(detail);
        Assert.Equal(3, detailBody.GetProperty("rows").GetArrayLength());
        Assert.Equal(200, detailBody.GetProperty("page_size").GetInt32());
        Assert.Equal(3, detailBody.GetProperty("expected_transaction_count").GetInt32());
        Assert.Equal(0L, await CountRowsAsync("import_reviews"));
    }

    [Fact]
    public async Task SourceFilenameIsNormalizedStoredOnHistoryAndNotLogged()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var file = StatementFixtureBuilder.BuildFnbCsv(3, chequeAccount: false).Bytes;
        string canary = "CanaryStatement_" + Guid.NewGuid().ToString("N") + ".pdf";
        Factory.LogCapture.Clear();

        var review = await PrepareAsync(
            session,
            accountId,
            file,
            new DateOnly(2024, 1, 1),
            new DateOnly(2024, 1, 31),
            sourceFilename: $"C:\\Users\\private\\{canary}");

        var commit = await SendAsync(Post(
            $"{ReviewsPath}/{review.GetProperty("summary").GetProperty("id").GetGuid()}/commit",
            Json(CommitBody(review)),
            session: session));
        Assert.Equal(HttpStatusCode.Created, commit.StatusCode);
        var committed = (await BodyAsync(commit)).GetProperty("statement");
        Assert.Equal(canary, committed.GetProperty("source_filename").GetString());

        var history = await BodyAsync(await SendAsync(Get($"{ImportsPath}?limit=10", session: session)));
        Assert.Equal(canary, history.GetProperty("items")[0].GetProperty("source_filename").GetString());
        var detail = await BodyAsync(await SendAsync(Get($"{ImportsPath}/{committed.GetProperty("id").GetGuid()}", session: session)));
        Assert.Equal(canary, detail.GetProperty("statement").GetProperty("source_filename").GetString());
        Assert.False(Factory.LogCapture.Contains(canary), string.Join("\n", Factory.LogCapture.Snapshot()));
    }

    [Fact]
    public async Task InvalidOrOversizeSourceFilenameIsRejected()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var file = StatementFixtureBuilder.BuildFnbCsv(3, chequeAccount: false).Bytes;
        foreach (string invalid in new[] { "folder/..", new string('a', 256), "bad\nname.csv" })
        {
            var options = Json(new
            {
                financial_account_id = accountId,
                source_kind = "fnb",
                source_filename = invalid,
                start_date = "2024-01-01",
                end_date = "2024-01-31",
                currency = "ZAR",
                confirm_zar = true,
            });
            var response = await SendAsync(MultipartPost(ReviewsPath, file, options, session: session));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("invalid_request", await ErrorKindAsync(response));
        }
    }

    [Fact]
    public async Task InspectReportsTheLastCommittedCoverageForTheOwnedAccountAndFormat()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var zip = StatementFixtureBuilder.BuildFnbZip(3, chequeAccount: false).Bytes;
        var csv = StatementFixtureBuilder.BuildFnbCsv(3, chequeAccount: false).Bytes;

        var initial = await InspectAsync(session, accountId, csv);
        Assert.Equal(0, initial.GetProperty("previous_imports").GetArrayLength());

        var review = await PrepareAsync(session, accountId, zip, new DateOnly(2024, 1, 1), new DateOnly(2024, 1, 31), sourceFilename: "previous-import.zip");
        var reviewId = review.GetProperty("summary").GetProperty("id").GetGuid();
        var commit = await SendAsync(Post($"{ReviewsPath}/{reviewId}/commit", Json(CommitBody(review)), session: session));
        Assert.Equal(HttpStatusCode.Created, commit.StatusCode);

        var reinspect = await InspectAsync(session, accountId, csv);
        var previous = reinspect.GetProperty("previous_imports");
        Assert.Equal(1, previous.GetArrayLength());
        Assert.Equal("fnb_zip", previous[0].GetProperty("source_type").GetString());
        Assert.Equal("2024-01-01", previous[0].GetProperty("start_date").GetString());
        Assert.Equal("2024-01-31", previous[0].GetProperty("end_date").GetString());
        Assert.Equal("previous-import.zip", previous[0].GetProperty("source_filename").GetString());
        Assert.False(string.IsNullOrWhiteSpace(previous[0].GetProperty("created_at").GetString()));

        var otherAccount = await CreateAccountAsync(session, "Savings");
        var otherInspect = await InspectAsync(session, otherAccount, csv);
        Assert.Equal(0, otherInspect.GetProperty("previous_imports").GetArrayLength());

        var genericFile = Encoding.UTF8.GetBytes("Date,Description,Amount\n2025-01-02,Coffee,-12.34\n");
        var genericInspect = await InspectAsync(session, accountId, genericFile, "generic_csv");
        Assert.Equal(0, genericInspect.GetProperty("previous_imports").GetArrayLength());
    }

    [Fact]
    public async Task ReviewHonoursTheRequestedPageSize()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var file = StatementFixtureBuilder.BuildFnbCsv(120, chequeAccount: false).Bytes;
        var review = await PrepareAsync(session, accountId, file, new DateOnly(2024, 1, 1), new DateOnly(2024, 12, 31));
        var reviewId = review.GetProperty("summary").GetProperty("id").GetGuid();

        var defaultPage = await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{reviewId}", session: session)));
        Assert.Equal(120, Rows(defaultPage).Length);
        Assert.Equal(200, defaultPage.GetProperty("page").GetProperty("page_size").GetInt32());

        var first = await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{reviewId}?page=1&page_size=100", session: session)));
        Assert.Equal(100, Rows(first).Length);
        Assert.Equal(100, first.GetProperty("page").GetProperty("page_size").GetInt32());

        var second = await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{reviewId}?page=2&page_size=100", session: session)));
        Assert.Equal(20, Rows(second).Length);
        Assert.Equal(2, second.GetProperty("page").GetProperty("page").GetInt32());
    }

    [Fact]
    public async Task ReviewRowsSortByTransactionDateInTheRequestedDirection()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var file = StatementFixtureBuilder.BuildFnbCsv(3, chequeAccount: false).Bytes;
        var review = await PrepareAsync(session, accountId, file, new DateOnly(2024, 1, 1), new DateOnly(2024, 1, 31));
        var reviewId = review.GetProperty("summary").GetProperty("id").GetGuid();

        await ExecuteSqlAsync($"""
            UPDATE import_review_rows
            SET transaction_date = CASE source_row_number
                WHEN 1 THEN DATE '2024-01-20'
                WHEN 2 THEN DATE '2024-01-10'
                WHEN 3 THEN DATE '2024-01-30'
            END
            WHERE review_id = '{reviewId}'
            """);

        var defaultOrder = Rows(await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{reviewId}", session: session))))
            .Select(row => row.GetProperty("transaction_date").GetString())
            .ToArray();
        string?[] expectedAscending = ["2024-01-10", "2024-01-20", "2024-01-30"];
        Assert.Equal(expectedAscending, defaultOrder);

        var newestFirst = Rows(await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{reviewId}?sort_direction=desc", session: session))))
            .Select(row => row.GetProperty("transaction_date").GetString())
            .ToArray();
        string?[] expectedDescending = ["2024-01-30", "2024-01-20", "2024-01-10"];
        Assert.Equal(expectedDescending, newestFirst);
    }

    [Theory]
    [InlineData(150, 150, 70)]
    [InlineData(200, 200, 20)]
    public async Task ReviewHonoursPageSizesAboveOneHundred(int pageSize, int firstPageCount, int secondPageCount)
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var file = StatementFixtureBuilder.BuildFnbCsv(220, chequeAccount: false).Bytes;
        var review = await PrepareAsync(session, accountId, file, new DateOnly(2024, 1, 1), new DateOnly(2024, 12, 31));
        var reviewId = review.GetProperty("summary").GetProperty("id").GetGuid();

        var first = await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{reviewId}?page=1&page_size={pageSize}", session: session)));
        Assert.Equal(firstPageCount, Rows(first).Length);
        Assert.Equal(pageSize, first.GetProperty("page").GetProperty("page_size").GetInt32());

        var second = await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{reviewId}?page=2&page_size={pageSize}", session: session)));
        Assert.Equal(secondPageCount, Rows(second).Length);
        Assert.Equal(2, second.GetProperty("page").GetProperty("page").GetInt32());
    }

    [Fact]
    public async Task CsvCommitPreservesDisplayWhitespaceAndNormalizesMatching()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var config = new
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
        };
        const string firstDescription = "Cafe  Corner\tnote";
        const string secondDescription = "Multi\nline   note";
        var firstFile = Encoding.UTF8.GetBytes("Date,Description,Amount\n" + $"2025-01-02,\"{firstDescription}\",-10.00\n" + $"2025-01-03,\"{secondDescription}\",-20.00\n");
        var first = await PrepareAsync(session, accountId, firstFile, new DateOnly(2025, 1, 1), new DateOnly(2025, 1, 31), sourceKind: "generic_csv", parserConfig: config);
        Assert.Contains(Rows(first), row => row.GetProperty("description").GetString() == firstDescription);
        Assert.Contains(Rows(first), row => row.GetProperty("description").GetString() == secondDescription);

        var commit = await SendAsync(Post($"{ReviewsPath}/{first.GetProperty("summary").GetProperty("id").GetGuid()}/commit", Json(CommitBody(first)), session: session));
        Assert.Equal(HttpStatusCode.Created, commit.StatusCode);
        var statementId = (await BodyAsync(commit)).GetProperty("statement").GetProperty("id").GetGuid();
        var detailRows = (await BodyAsync(await SendAsync(Get($"{ImportsPath}/{statementId}", session: session)))).GetProperty("rows");
        Assert.Contains(detailRows.EnumerateArray(), row => row.GetProperty("description").GetString() == firstDescription);
        Assert.Contains(detailRows.EnumerateArray(), row => row.GetProperty("description").GetString() == secondDescription);

        var secondFile = Encoding.UTF8.GetBytes("Date,Description,Amount\n" + "2025-01-02,Cafe Corner note,-10.00\n" + "2025-01-03,Multi line note,-20.00\n");
        var second = await PrepareAsync(session, accountId, secondFile, new DateOnly(2025, 1, 1), new DateOnly(2025, 1, 31), sourceKind: "generic_csv", parserConfig: config);
        Assert.Equal(2, second.GetProperty("summary").GetProperty("suppressed_count").GetInt32());
        Assert.Equal("Cafe Corner note", Rows(second)[0].GetProperty("description").GetString());
        Assert.Equal("Multi line note", Rows(second)[1].GetProperty("description").GetString());
    }

    [Fact]
    public async Task NegativeGenericColumnIndexIsRejectedWithoutEffects()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var file = Encoding.UTF8.GetBytes("Date,Description,Amount\n2025-01-02,Shop,-1.00\n");
        var options = Json(new
        {
            financial_account_id = accountId,
            source_kind = "generic_csv",
            parser_config = new
            {
                format = "generic",
                header_line = 1,
                delimiter = ",",
                date_format = "yyyy-MM-dd",
                decimal_separator = ".",
                thousands_separator = "none",
                amount_mode = "signed",
                date_column = -1,
                description_column = 1,
                amount_column = 2,
                direction = "normal",
            },
            start_date = "2025-01-01",
            end_date = "2025-01-31",
            currency = "ZAR",
            confirm_zar = true,
        });

        var response = await SendAsync(MultipartPost(ReviewsPath, file, options, session: session));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("format_confirmation_required", await ErrorKindAsync(response));
        Assert.Equal(0L, await CountRowsAsync("import_reviews"));
        Assert.Equal(0L, await CountRowsAsync("import_review_rows"));
        Assert.Equal(0L, await CountRowsAsync("import_commit_receipts"));
    }

    [Fact]
    public async Task PatchCannotRewritePreparedSourceRowsOrSummaryIdentity()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var file = StatementFixtureBuilder.BuildFnbCsv(2, chequeAccount: false).Bytes;
        var review = await PrepareAsync(session, accountId, file, new DateOnly(2024, 1, 1), new DateOnly(2024, 1, 31));
        var summary = review.GetProperty("summary");
        var reviewId = summary.GetProperty("id").GetGuid();
        var versionBefore = summary.GetProperty("version").GetInt32();
        var totalBefore = summary.GetProperty("total_rows").GetInt32();
        var importedBefore = summary.GetProperty("imported_count").GetInt32();
        var suppressedBefore = summary.GetProperty("suppressed_count").GetInt32();
        var skippedBefore = summary.GetProperty("skipped_count").GetInt32();
        var hashBefore = summary.GetProperty("summary_hash").GetString();
        var parserConfigBefore = await StringScalarAsync($"SELECT parser_config::text FROM import_reviews WHERE id = '{reviewId}'");
        var fingerprintBefore = await StringScalarAsync($"SELECT statement_fingerprint FROM import_reviews WHERE id = '{reviewId}'");
        var expiresAtBefore = await StringScalarAsync($"SELECT expires_at::text FROM import_reviews WHERE id = '{reviewId}'");
        var rowsBefore = Rows(review);
        var rowsBeforeRaw = review.GetProperty("page").GetProperty("rows").GetRawText();
        var snapshots = rowsBefore.Select(row => new
        {
            RowId = row.GetProperty("row_id").GetGuid(),
            SourceLine = row.GetProperty("source_line").GetInt32(),
            SourcePage = row.GetProperty("source_page").GetRawText(),
            SourceRowNumber = row.GetProperty("source_row_number").GetInt32(),
            TransactionDate = row.GetProperty("transaction_date").GetString(),
            Description = row.GetProperty("description").GetString(),
            Amount = row.GetProperty("amount").GetString(),
            RawValues = row.GetProperty("raw_values").GetRawText(),
            Validation = row.GetProperty("validation_codes").GetRawText(),
            Warnings = row.GetProperty("warnings").GetRawText(),
            DuplicateState = row.GetProperty("duplicate_state").GetString(),
            WithinFileState = row.GetProperty("within_file_state").GetString(),
            Override = row.GetProperty("override").GetBoolean(),
        }).ToArray();

        var injectedResponse = await SendAsync(Patch(
            $"{ReviewsPath}/{reviewId}",
            Json(new
            {
                expected_review_version = versionBefore,
                decisions = new[]
                {
                    new
                    {
                        row_id = rowsBefore[0].GetProperty("row_id").GetGuid(),
                        skip = true,
                        description = "Injected rewrite",
                        amount = "999.99",
                    },
                },
            }),
            session: session));
        Assert.Equal(HttpStatusCode.BadRequest, injectedResponse.StatusCode);
        var unchanged = await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{reviewId}", session: session)));
        var unchangedSummary = unchanged.GetProperty("summary");
        Assert.Equal(versionBefore, unchangedSummary.GetProperty("version").GetInt32());
        Assert.Equal(hashBefore, unchangedSummary.GetProperty("summary_hash").GetString());
        Assert.Equal(totalBefore, unchangedSummary.GetProperty("total_rows").GetInt32());
        Assert.Equal(importedBefore, unchangedSummary.GetProperty("imported_count").GetInt32());
        Assert.Equal(suppressedBefore, unchangedSummary.GetProperty("suppressed_count").GetInt32());
        Assert.Equal(skippedBefore, unchangedSummary.GetProperty("skipped_count").GetInt32());
        Assert.Equal(summary.GetProperty("possible_duplicate_count").GetInt32(), unchangedSummary.GetProperty("possible_duplicate_count").GetInt32());
        Assert.Equal(summary.GetProperty("exact_override_count").GetInt32(), unchangedSummary.GetProperty("exact_override_count").GetInt32());
        Assert.Equal(summary.GetProperty("within_file_pending_count").GetInt32(), unchangedSummary.GetProperty("within_file_pending_count").GetInt32());
        Assert.Equal(summary.GetProperty("statement_override").GetBoolean(), unchangedSummary.GetProperty("statement_override").GetBoolean());
        Assert.Equal(summary.GetProperty("financial_account_id").GetString(), unchangedSummary.GetProperty("financial_account_id").GetString());
        Assert.Equal(summary.GetProperty("source_kind").GetString(), unchangedSummary.GetProperty("source_kind").GetString());
        Assert.Equal(summary.GetProperty("start_date").GetString(), unchangedSummary.GetProperty("start_date").GetString());
        Assert.Equal(summary.GetProperty("end_date").GetString(), unchangedSummary.GetProperty("end_date").GetString());
        Assert.Equal(summary.GetProperty("status").GetString(), unchangedSummary.GetProperty("status").GetString());
        Assert.Equal(summary.GetProperty("invalid_unskipped_count").GetInt32(), unchangedSummary.GetProperty("invalid_unskipped_count").GetInt32());
        Assert.Equal(parserConfigBefore, await StringScalarAsync($"SELECT parser_config::text FROM import_reviews WHERE id = '{reviewId}'"));
        Assert.Equal(fingerprintBefore, await StringScalarAsync($"SELECT statement_fingerprint FROM import_reviews WHERE id = '{reviewId}'"));
        Assert.Equal(expiresAtBefore, await StringScalarAsync($"SELECT expires_at::text FROM import_reviews WHERE id = '{reviewId}'"));
        Assert.Equal(rowsBeforeRaw, unchanged.GetProperty("page").GetProperty("rows").GetRawText());

        var patchedResponse = await SendAsync(Patch(
            $"{ReviewsPath}/{reviewId}",
            Json(new
            {
                expected_review_version = versionBefore,
                decisions = new[]
                {
                    new
                    {
                        row_id = rowsBefore[0].GetProperty("row_id").GetGuid(),
                        skip = true,
                    },
                },
            }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, patchedResponse.StatusCode);
        var patched = await BodyAsync(patchedResponse);
        Assert.Equal(versionBefore + 1, patched.GetProperty("version").GetInt32());
        Assert.Equal(totalBefore, patched.GetProperty("total_rows").GetInt32());
        Assert.Equal(importedBefore - 1, patched.GetProperty("imported_count").GetInt32());
        Assert.Equal(suppressedBefore, patched.GetProperty("suppressed_count").GetInt32());
        Assert.Equal(skippedBefore + 1, patched.GetProperty("skipped_count").GetInt32());
        Assert.NotEqual(hashBefore, patched.GetProperty("summary_hash").GetString());
        Assert.Equal(parserConfigBefore, await StringScalarAsync($"SELECT parser_config::text FROM import_reviews WHERE id = '{reviewId}'"));
        Assert.Equal(fingerprintBefore, await StringScalarAsync($"SELECT statement_fingerprint FROM import_reviews WHERE id = '{reviewId}'"));
        Assert.Equal(expiresAtBefore, await StringScalarAsync($"SELECT expires_at::text FROM import_reviews WHERE id = '{reviewId}'"));

        var reread = await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{reviewId}", session: session)));
        var rereadSummary = reread.GetProperty("summary");
        Assert.Equal(versionBefore + 1, rereadSummary.GetProperty("version").GetInt32());
        Assert.Equal(summary.GetProperty("financial_account_id").GetString(), rereadSummary.GetProperty("financial_account_id").GetString());
        Assert.Equal(summary.GetProperty("source_kind").GetString(), rereadSummary.GetProperty("source_kind").GetString());
        Assert.Equal(summary.GetProperty("start_date").GetString(), rereadSummary.GetProperty("start_date").GetString());
        Assert.Equal(summary.GetProperty("end_date").GetString(), rereadSummary.GetProperty("end_date").GetString());
        Assert.Equal(totalBefore, rereadSummary.GetProperty("total_rows").GetInt32());
        Assert.Equal(importedBefore - 1, rereadSummary.GetProperty("imported_count").GetInt32());
        Assert.Equal(suppressedBefore, rereadSummary.GetProperty("suppressed_count").GetInt32());
        Assert.Equal(skippedBefore + 1, rereadSummary.GetProperty("skipped_count").GetInt32());
        var rowsAfter = Rows(reread);
        Assert.Equal(snapshots.Length, rowsAfter.Length);
        var skippedRow = Assert.Single(rowsAfter, candidate => candidate.GetProperty("row_id").GetGuid() == snapshots[0].RowId);
        Assert.True(skippedRow.GetProperty("skip").GetBoolean());
        var untouchedRow = Assert.Single(rowsAfter, candidate => candidate.GetProperty("row_id").GetGuid() == snapshots[1].RowId);
        Assert.False(untouchedRow.GetProperty("skip").GetBoolean());
        foreach (var snapshot in snapshots)
        {
            var row = Assert.Single(rowsAfter, candidate => candidate.GetProperty("row_id").GetGuid() == snapshot.RowId);
            Assert.Equal(snapshot.SourceLine, row.GetProperty("source_line").GetInt32());
            Assert.Equal(snapshot.SourcePage, row.GetProperty("source_page").GetRawText());
            Assert.Equal(snapshot.SourceRowNumber, row.GetProperty("source_row_number").GetInt32());
            Assert.Equal(snapshot.TransactionDate, row.GetProperty("transaction_date").GetString());
            Assert.Equal(snapshot.Description, row.GetProperty("description").GetString());
            Assert.Equal(snapshot.Amount, row.GetProperty("amount").GetString());
            Assert.Equal(snapshot.RawValues, row.GetProperty("raw_values").GetRawText());
            Assert.Equal(snapshot.Validation, row.GetProperty("validation_codes").GetRawText());
            Assert.Equal(snapshot.Warnings, row.GetProperty("warnings").GetRawText());
            Assert.Equal(snapshot.DuplicateState, row.GetProperty("duplicate_state").GetString());
            Assert.Equal(snapshot.WithinFileState, row.GetProperty("within_file_state").GetString());
            Assert.Equal(snapshot.Override, row.GetProperty("override").GetBoolean());
        }
    }

    [Fact]
    public async Task PrepareDoesNotMutateSeededFinanceData()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var tagResponse = await SendAsync(Post("/v1/finance/merchant-tags", Json(new { display_name = "SeedTag" }), session: session));
        Assert.Equal(HttpStatusCode.Created, tagResponse.StatusCode);
        var tagId = (await BodyAsync(tagResponse)).GetProperty("id").GetGuid();

        const string preamble = "one\ntwo\nthree\nfour\nfive\nsix\n" + "Date,Amount,Balance,Description\n";
        var seedFile = Encoding.UTF8.GetBytes(preamble + "2025/01/02,-10.00,0.00,Seed merchant\n");
        var seed = await PrepareAsync(session, accountId, seedFile, new DateOnly(2025, 1, 1), new DateOnly(2025, 1, 31));
        var seedReviewId = seed.GetProperty("summary").GetProperty("id").GetGuid();
        var seedRowId = Rows(seed)[0].GetProperty("row_id").GetGuid();
        var tagged = await SendAsync(Patch($"{ReviewsPath}/{seedReviewId}", Json(new { expected_review_version = Version(seed), decisions = new[] { new { row_id = seedRowId, selected_tag_ids = new[] { tagId } }, }, }), session: session));
        Assert.Equal(HttpStatusCode.OK, tagged.StatusCode);
        var seedPatched = await BodyAsync(tagged);
        var seedCommit = await SendAsync(Post($"{ReviewsPath}/{seedReviewId}/commit", Json(CommitBody(seedPatched)), session: session));
        Assert.Equal(HttpStatusCode.Created, seedCommit.StatusCode);
        var statementId = (await BodyAsync(seedCommit)).GetProperty("statement").GetProperty("id").GetGuid();
        var detail = await BodyAsync(await SendAsync(Get($"{ImportsPath}/{statementId}", session: session)));
        var transactionId = detail.GetProperty("rows")[0].GetProperty("id").GetGuid();
        Assert.Contains(tagId, detail.GetProperty("rows")[0].GetProperty("tags").EnumerateArray().Select(tag => tag.GetProperty("id").GetGuid()));

        var categories = await BodyAsync(await SendAsync(Get("/v1/finance/categories", session: session)));
        var uncategorised = categories.GetProperty("categories").EnumerateArray().Single(category => category.GetProperty("display_name").GetString() == "Uncategorised");
        var categoryId = uncategorised.GetProperty("id").GetGuid();
        var categoriesBeforeRaw = categories.GetRawText();
        var tagsBeforeRaw = (await BodyAsync(await SendAsync(Get("/v1/finance/merchant-tags", session: session)))).GetRawText();
        var statementBeforeRaw = (await BodyAsync(await SendAsync(Get($"{ImportsPath}/{statementId}", session: session)))).GetProperty("statement").GetRawText();

        var categoryCountBefore = await CountRowsAsync("categories");
        var tagCountBefore = await CountRowsAsync("merchant_tags");
        var tagLinkCountBefore = await CountRowsAsync("transaction_merchant_tags");
        var importVersionBefore = await ScalarAsync($"SELECT import_version FROM financial_accounts WHERE id = '{accountId}'");
        var transactionCountBefore = await CountRowsAsync("transactions");
        var transactionPredicate =
            $"id = '{transactionId}' AND financial_account_id = '{accountId}' " +
            $"AND category_id = '{categoryId}' AND description = 'Seed merchant' " +
            "AND amount = -10.00 AND transaction_date = DATE '2025-01-02' " +
            "AND is_hidden_by_user = FALSE AND version = 1";
        var tagPredicate = $"id = '{tagId}' AND display_name = 'SeedTag'";
        var categoryPredicate = $"id = '{categoryId}' AND display_name = 'Uncategorised'";
        var tagLinkPredicate = $"transaction_id = '{transactionId}' AND merchant_tag_id = '{tagId}'";
        Assert.Equal(1L, await CountWhereAsync("transactions", transactionPredicate));
        Assert.Equal(1L, await CountWhereAsync("merchant_tags", tagPredicate));
        Assert.Equal(1L, await CountWhereAsync("categories", categoryPredicate));
        Assert.Equal(1L, await CountWhereAsync("transaction_merchant_tags", tagLinkPredicate));

        var secondFile = Encoding.UTF8.GetBytes(preamble + "2025/01/03,-20.00,0.00,Second merchant\n");
        var second = await PrepareAsync(session, accountId, secondFile, new DateOnly(2025, 1, 1), new DateOnly(2025, 1, 31));
        Assert.Equal(1, second.GetProperty("summary").GetProperty("total_rows").GetInt32());

        Assert.Equal(transactionCountBefore, await CountRowsAsync("transactions"));
        Assert.Equal(1L, await CountRowsAsync("statement_imports"));
        Assert.Equal(importVersionBefore, await ScalarAsync($"SELECT import_version FROM financial_accounts WHERE id = '{accountId}'"));
        Assert.Equal(categoriesBeforeRaw, (await BodyAsync(await SendAsync(Get("/v1/finance/categories", session: session)))).GetRawText());
        Assert.Equal(tagsBeforeRaw, (await BodyAsync(await SendAsync(Get("/v1/finance/merchant-tags", session: session)))).GetRawText());
        Assert.Equal(statementBeforeRaw, (await BodyAsync(await SendAsync(Get($"{ImportsPath}/{statementId}", session: session)))).GetProperty("statement").GetRawText());
        Assert.Equal(categoryCountBefore, await CountRowsAsync("categories"));
        Assert.Equal(tagCountBefore, await CountRowsAsync("merchant_tags"));
        Assert.Equal(tagLinkCountBefore, await CountRowsAsync("transaction_merchant_tags"));
        Assert.Equal(1L, await CountWhereAsync("transactions", transactionPredicate));
        Assert.Equal(1L, await CountWhereAsync("merchant_tags", tagPredicate));
        Assert.Equal(1L, await CountWhereAsync("categories", categoryPredicate));
        Assert.Equal(1L, await CountWhereAsync("transaction_merchant_tags", tagLinkPredicate));
        Assert.Equal(1L, await CountWhereAsync("statement_imports", $"id = '{statementId}' AND financial_account_id = '{accountId}'"));
        Assert.Equal(1L, await CountRowsAsync("import_reviews"));
    }

    [Fact]
    public async Task RepeatedCommitReplaysTheSameReceipt()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var file = StatementFixtureBuilder.BuildFnbCsv(3, chequeAccount: false).Bytes;
        var review = await PrepareAsync(session, accountId, file, new DateOnly(2024, 1, 1), new DateOnly(2024, 1, 31));
        var reviewId = review.GetProperty("summary").GetProperty("id").GetGuid();

        var first = await SendAsync(Post($"{ReviewsPath}/{reviewId}/commit", Json(CommitBody(review)), session: session));
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var firstId = (await BodyAsync(first)).GetProperty("statement").GetProperty("id").GetGuid();

        var second = await SendAsync(Post($"{ReviewsPath}/{reviewId}/commit", Json(CommitBody(review)), session: session));
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var secondBody = await BodyAsync(second);
        Assert.True(secondBody.GetProperty("replayed").GetBoolean());
        Assert.Equal(firstId, secondBody.GetProperty("statement").GetProperty("id").GetGuid());
        Assert.Equal(3L, await CountRowsAsync("transactions"));
        Assert.Equal(1L, await CountRowsAsync("statement_imports"));
    }

    [Fact]
    public async Task EntirelySuppressedStatementCommitsWithZeroNewRowsAfterStatementOverride()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var file = StatementFixtureBuilder.BuildFnbCsv(3, chequeAccount: false).Bytes;
        var first = await PrepareAsync(session, accountId, file, new DateOnly(2024, 1, 1), new DateOnly(2024, 1, 31));
        var firstCommit = await SendAsync(Post($"{ReviewsPath}/{first.GetProperty("summary").GetProperty("id").GetGuid()}/commit", Json(CommitBody(first)), session: session));
        Assert.Equal(HttpStatusCode.Created, firstCommit.StatusCode);

        var second = await PrepareAsync(session, accountId, file, new DateOnly(2024, 1, 1), new DateOnly(2024, 1, 31));
        Assert.Equal(0, second.GetProperty("summary").GetProperty("imported_count").GetInt32());
        Assert.Equal(3, second.GetProperty("summary").GetProperty("suppressed_count").GetInt32());
        Assert.Equal(0, second.GetProperty("summary").GetProperty("skipped_count").GetInt32());
        Assert.All(Rows(second), row => Assert.True(row.GetProperty("skip").GetBoolean()));

        var reviewId = second.GetProperty("summary").GetProperty("id").GetGuid();
        var repeat = await SendAsync(Post($"{ReviewsPath}/{reviewId}/commit", Json(CommitBody(second)), session: session));
        Assert.Equal(HttpStatusCode.Conflict, repeat.StatusCode);
        Assert.Equal("statement_repeat", await ErrorKindAsync(repeat));

        var patch = await SendAsync(Patch($"{ReviewsPath}/{reviewId}", Json(new { expected_review_version = Version(second), decisions = Array.Empty<object>(), statement_override = true, }), session: session));
        Assert.Equal(HttpStatusCode.OK, patch.StatusCode);
        var patched = await BodyAsync(patch);
        var commit = await SendAsync(Post($"{ReviewsPath}/{reviewId}/commit", Json(CommitBody(patched)), session: session));
        Assert.Equal(HttpStatusCode.Created, commit.StatusCode);
        var statement = (await BodyAsync(commit)).GetProperty("statement");
        Assert.Equal(0, statement.GetProperty("imported_count").GetInt32());
        Assert.Equal(3, statement.GetProperty("suppressed_count").GetInt32());
        Assert.Equal(3L, await CountRowsAsync("transactions"));
        Assert.Equal(2L, await CountRowsAsync("statement_imports"));
    }

    [Fact]
    public async Task UnskippingADefaultSkippedDuplicateIncludesItWithAnOverride()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var preamble = "one\ntwo\nthree\nfour\nfive\nsix\n" + "Date,Amount,Balance,Description\n";
        var firstFile = Encoding.UTF8.GetBytes(preamble + "2025/01/02,-10.00,0.00,Existing coffee\n");
        var first = await PrepareAsync(session, accountId, firstFile, new DateOnly(2025, 1, 1), new DateOnly(2025, 1, 31));
        var firstCommit = await SendAsync(Post($"{ReviewsPath}/{first.GetProperty("summary").GetProperty("id").GetGuid()}/commit", Json(CommitBody(first)), session: session));
        Assert.Equal(HttpStatusCode.Created, firstCommit.StatusCode);

        var secondFile = Encoding.UTF8.GetBytes(preamble + "2025/01/02,-10.00,0.00,Existing coffee\n" + "2025/01/03,-20.00,0.00,New coffee\n");
        var second = await PrepareAsync(session, accountId, secondFile, new DateOnly(2025, 1, 1), new DateOnly(2025, 1, 31));
        var summary = second.GetProperty("summary");
        Assert.Equal(1, summary.GetProperty("imported_count").GetInt32());
        Assert.Equal(1, summary.GetProperty("suppressed_count").GetInt32());
        var duplicate = Assert.Single(Rows(second), row => row.GetProperty("duplicate_state").GetString() == "suppressed");
        Assert.True(duplicate.GetProperty("skip").GetBoolean());

        var unskipped = await SendAsync(Patch(
            $"{ReviewsPath}/{summary.GetProperty("id").GetGuid()}",
            Json(new
            {
                expected_review_version = Version(second),
                decisions = new[]
                {
                    new
                    {
                        row_id = duplicate.GetProperty("row_id").GetGuid(),
                        skip = false,
                        @override = true,
                    },
                },
            }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, unskipped.StatusCode);
        var patched = await BodyAsync(unskipped);
        Assert.Equal(2, patched.GetProperty("imported_count").GetInt32());
        Assert.Equal(0, patched.GetProperty("suppressed_count").GetInt32());
        Assert.Equal(1, patched.GetProperty("exact_override_count").GetInt32());

        var commit = await SendAsync(Post($"{ReviewsPath}/{summary.GetProperty("id").GetGuid()}/commit", Json(CommitBody(patched)), session: session));
        Assert.Equal(HttpStatusCode.Created, commit.StatusCode);
        Assert.Equal(3L, await CountRowsAsync("transactions"));
    }

    [Fact]
    public async Task InvalidSuppressedOverlapRowIsSkippedByDefaultAndStaysSuppressed()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var preamble = "one\ntwo\nthree\nfour\nfive\nsix\n" + "Date,Amount,Balance,Description\n";
        var firstFile = Encoding.UTF8.GetBytes(preamble + "2025/01/02,-10.00,0.00,Existing coffee\n");
        var first = await PrepareAsync(session, accountId, firstFile, new DateOnly(2025, 1, 1), new DateOnly(2025, 1, 31));
        var firstCommit = await SendAsync(Post($"{ReviewsPath}/{first.GetProperty("summary").GetProperty("id").GetGuid()}/commit", Json(CommitBody(first)), session: session));
        Assert.Equal(HttpStatusCode.Created, firstCommit.StatusCode);

        var secondFile = Encoding.UTF8.GetBytes(preamble + "2025/01/02,-10.00,0.00,Existing coffee\n" + "2025/02/05,-20.00,0.00,New coffee\n");
        var second = await PrepareAsync(session, accountId, secondFile, new DateOnly(2025, 2, 1), new DateOnly(2025, 2, 28));
        var summary = second.GetProperty("summary");
        Assert.Equal(1, summary.GetProperty("imported_count").GetInt32());
        Assert.Equal(1, summary.GetProperty("suppressed_count").GetInt32());
        Assert.Equal(0, summary.GetProperty("skipped_count").GetInt32());
        Assert.Equal(0, summary.GetProperty("invalid_unskipped_count").GetInt32());
        var overlap = Assert.Single(Rows(second), row => row.GetProperty("description").GetString() == "Existing coffee");
        Assert.True(overlap.GetProperty("skip").GetBoolean());
        Assert.Contains("date_outside_period", overlap.GetProperty("validation_codes").EnumerateArray().Select(code => code.GetString()!));
        Assert.Equal("suppressed", overlap.GetProperty("duplicate_state").GetString());

        var commit = await SendAsync(Post($"{ReviewsPath}/{summary.GetProperty("id").GetGuid()}/commit", Json(CommitBody(second)), session: session));
        Assert.Equal(HttpStatusCode.Created, commit.StatusCode);
        Assert.Equal(2L, await CountRowsAsync("transactions"));
    }

    [Fact]
    public async Task SkippedWithinFileRepeatsDoNotBlockImport()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var preamble = "one\ntwo\nthree\nfour\nfive\nsix\n" + "Date,Amount,Balance,Description\n";
        var file = Encoding.UTF8.GetBytes(preamble + "2025/01/02,-10.00,0.00,Repeated old coffee\n" + "2025/01/02,-10.00,0.00,Repeated old coffee\n" + "2025/02/05,-20.00,0.00,New coffee\n");
        var review = await PrepareAsync(session, accountId, file, new DateOnly(2025, 2, 1), new DateOnly(2025, 2, 28));
        var summary = review.GetProperty("summary");
        var reviewId = summary.GetProperty("id").GetGuid();
        Assert.Equal(3, summary.GetProperty("total_rows").GetInt32());
        Assert.Equal(1, summary.GetProperty("imported_count").GetInt32());
        Assert.Equal(2, summary.GetProperty("skipped_count").GetInt32());
        Assert.Equal(0, summary.GetProperty("within_file_pending_count").GetInt32());
        Assert.Equal(0, summary.GetProperty("invalid_unskipped_count").GetInt32());
        var skippedRepeats = Rows(review).Where(row => row.GetProperty("description").GetString() == "Repeated old coffee").ToArray();
        Assert.Equal(2, skippedRepeats.Length);
        Assert.All(skippedRepeats, row =>
        {
            Assert.True(row.GetProperty("skip").GetBoolean());
            Assert.Equal("skip", row.GetProperty("within_file_state").GetString());
        });

        var commit = await SendAsync(Post($"{ReviewsPath}/{reviewId}/commit", Json(CommitBody(review)), session: session));
        Assert.Equal(HttpStatusCode.Created, commit.StatusCode);
        Assert.Equal(1L, await CountRowsAsync("transactions"));
        Assert.Equal(1L, await CountRowsAsync("statement_imports"));
    }

    [Fact]
    public async Task WorkspaceClassificationAndHiddenLayersDoNotReleaseImportOccurrences()
    {
        var (session, customerId) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var file = StatementFixtureBuilder.BuildFnbCsv(3, chequeAccount: false).Bytes;
        var first = await PrepareAsync(session, accountId, file, new DateOnly(2024, 1, 1), new DateOnly(2024, 1, 31));
        var firstId = first.GetProperty("summary").GetProperty("id").GetGuid();
        var firstCommit = await SendAsync(Post($"{ReviewsPath}/{firstId}/commit", Json(CommitBody(first)), session: session));
        Assert.Equal(HttpStatusCode.Created, firstCommit.StatusCode);
        var statementId = (await BodyAsync(firstCommit)).GetProperty("statement").GetProperty("id").GetGuid();
        var statementDetail = await SendAsync(Get($"{ImportsPath}/{statementId}", session: session));
        var transactionId = (await BodyAsync(statementDetail)).GetProperty("rows")[0].GetProperty("id").GetGuid();
        var identityBefore = await StringScalarAsync($"SELECT identity_key FROM transactions WHERE customer_id = '{customerId}' AND id = '{transactionId}'");

        var categoriesResponse = await SendAsync(Get("/v1/finance/categories", session: session));
        var categoryId = (await BodyAsync(categoriesResponse)).GetProperty("categories").EnumerateArray().First(category => category.GetProperty("kind").GetString() == "Expense").GetProperty("id").GetGuid();
        var tagResponse = await SendAsync(Post("/v1/finance/merchant-tags", Json(new { display_name = "Synthetic overlap tag" }), session: session));
        Assert.Equal(HttpStatusCode.Created, tagResponse.StatusCode);
        var tagId = (await BodyAsync(tagResponse)).GetProperty("id").GetGuid();
        var edit = await SendAsync(Patch(
            $"/v1/finance/transactions/{transactionId}",
            Json(new
            {
                expected_version = 1,
                changes = new { category_id = categoryId, add_tag_ids = new[] { tagId }, is_hidden_by_user = true },
                confirm = true,
            }), session: session));
        Assert.Equal(HttpStatusCode.OK, edit.StatusCode);

        var hideParent = await SendAsync(Post($"{ImportsPath}/{statementId}/hide", Json(new { expected_version = 1, expected_transaction_count = 3, confirm = true }), session: session));
        Assert.Equal(HttpStatusCode.OK, hideParent.StatusCode);

        var second = await PrepareAsync(session, accountId, file, new DateOnly(2024, 1, 1), new DateOnly(2024, 1, 31));
        Assert.Equal(0, second.GetProperty("summary").GetProperty("imported_count").GetInt32());
        Assert.Equal(3, second.GetProperty("summary").GetProperty("suppressed_count").GetInt32());
        var secondId = second.GetProperty("summary").GetProperty("id").GetGuid();
        var overrideResponse = await SendAsync(Patch($"{ReviewsPath}/{secondId}", Json(new { expected_review_version = Version(second), decisions = Array.Empty<object>(), statement_override = true }), session: session));
        Assert.Equal(HttpStatusCode.OK, overrideResponse.StatusCode);
        var overridden = await BodyAsync(overrideResponse);
        var secondCommit = await SendAsync(Post($"{ReviewsPath}/{secondId}/commit", Json(CommitBody(overridden)), session: session));
        Assert.Equal(HttpStatusCode.Created, secondCommit.StatusCode);
        Assert.Equal(0, (await BodyAsync(secondCommit)).GetProperty("statement").GetProperty("imported_count").GetInt32());

        Assert.Equal(3L, await CountRowsAsync("transactions"));
        Assert.Equal(identityBefore, await StringScalarAsync($"SELECT identity_key FROM transactions WHERE customer_id = '{customerId}' AND id = '{transactionId}'"));
        Assert.Equal(1L, await ScalarAsync($"""
            SELECT COUNT(*) FROM transactions
            WHERE customer_id = '{customerId}' AND id = '{transactionId}'
              AND category_id = '{categoryId}' AND is_hidden_by_user = TRUE
            """));
        Assert.Equal(1L, await ScalarAsync($"""
            SELECT COUNT(*) FROM transaction_merchant_tags
            WHERE customer_id = '{customerId}' AND transaction_id = '{transactionId}'
              AND merchant_tag_id = '{tagId}'
            """));
    }

    [Fact]
    public async Task HideRestorePreservesIndividualFlagAndDeleteReleasesIdentities()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var file = StatementFixtureBuilder.BuildFnbCsv(3, chequeAccount: false).Bytes;
        var review = await PrepareAsync(session, accountId, file, new DateOnly(2024, 1, 1), new DateOnly(2024, 1, 31));
        var reviewId = review.GetProperty("summary").GetProperty("id").GetGuid();
        var commit = await SendAsync(Post($"{ReviewsPath}/{reviewId}/commit", Json(CommitBody(review)), session: session));
        var statementId = (await BodyAsync(commit)).GetProperty("statement").GetProperty("id").GetGuid();

        var transactionId = (await BodyAsync(await SendAsync(Get($"{ImportsPath}/{statementId}", session: session)))).GetProperty("rows")[0].GetProperty("id").GetGuid();
        await ExecuteSqlAsync($"UPDATE transactions SET is_hidden_by_user = TRUE WHERE id = '{transactionId}'");

        var detail = await BodyAsync(await SendAsync(Get($"{ImportsPath}/{statementId}", session: session)));
        var summary = detail.GetProperty("statement");
        var expectedVersion = summary.GetProperty("version").GetInt32();
        var expectedCount = detail.GetProperty("expected_transaction_count").GetInt64();

        var hide = await SendAsync(Post($"{ImportsPath}/{statementId}/hide", Json(new { expected_version = expectedVersion, expected_transaction_count = expectedCount, confirm = true }), session: session));
        Assert.Equal(HttpStatusCode.OK, hide.StatusCode);
        var hidden = await BodyAsync(hide);
        Assert.True(hidden.GetProperty("is_hidden").GetBoolean());
        Assert.Equal(3, hidden.GetProperty("live_hidden_count").GetInt32());

        var restore = await SendAsync(Post($"{ImportsPath}/{statementId}/restore", Json(new { expected_version = hidden.GetProperty("version").GetInt32(), expected_transaction_count = expectedCount, confirm = true, }), session: session));
        Assert.Equal(HttpStatusCode.OK, restore.StatusCode);
        var restored = await BodyAsync(restore);
        Assert.False(restored.GetProperty("is_hidden").GetBoolean());
        Assert.Equal(1, restored.GetProperty("live_hidden_count").GetInt32());

        var hiddenFlag = await SendAsync(Get($"{ImportsPath}/{statementId}", session: session));
        var hiddenFlagBody = await BodyAsync(hiddenFlag);
        Assert.True(hiddenFlagBody.GetProperty("rows")[0].GetProperty("is_hidden_by_user").GetBoolean());

        var deleted = await SendAsync(DeleteJson($"{ImportsPath}/{statementId}", Json(new { expected_version = restored.GetProperty("version").GetInt32(), expected_transaction_count = expectedCount, confirm = true, }), session: session));
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        Assert.True((await BodyAsync(deleted)).GetProperty("deleted").GetBoolean());
        Assert.Equal(0L, await CountRowsAsync("statement_imports"));
        Assert.Equal(0L, await CountRowsAsync("transactions"));

        var reimport = await PrepareAsync(session, accountId, file, new DateOnly(2024, 1, 1), new DateOnly(2024, 1, 31));
        Assert.Equal(3, reimport.GetProperty("summary").GetProperty("imported_count").GetInt32());
    }

    [Fact]
    public async Task ForeignReviewAndStatementIdsReturnNotFound()
    {
        var (ownerSession, _) = await NewCustomerAsync();
        var (intruderSession, _) = await NewCustomerAsync();
        var ownerAccount = await CreateAccountAsync(ownerSession);
        var file = StatementFixtureBuilder.BuildFnbCsv(2, chequeAccount: false).Bytes;
        var review = await PrepareAsync(ownerSession, ownerAccount, file, new DateOnly(2024, 1, 1), new DateOnly(2024, 1, 31));
        var reviewId = review.GetProperty("summary").GetProperty("id").GetGuid();

        var probe = await SendAsync(Get($"{ReviewsPath}/{reviewId}", session: intruderSession));
        Assert.Equal(HttpStatusCode.NotFound, probe.StatusCode);
        var foreignInspect = await SendAsync(MultipartPost(InspectPath, file, Json(new { financial_account_id = ownerAccount, source_kind = "fnb" }), session: intruderSession));
        Assert.Equal(HttpStatusCode.NotFound, foreignInspect.StatusCode);
    }

    [Fact]
    public async Task CommitToMissingOrForeignReviewDoesNotSeedCategories()
    {
        var (ownerSession, _) = await NewCustomerAsync();
        var (intruderSession, intruderCustomerId) = await NewCustomerAsync();
        var ownerAccount = await CreateAccountAsync(ownerSession);
        var file = StatementFixtureBuilder.BuildFnbCsv(2, chequeAccount: false).Bytes;
        var review = await PrepareAsync(ownerSession, ownerAccount, file, new DateOnly(2024, 1, 1), new DateOnly(2024, 1, 31));
        var reviewId = review.GetProperty("summary").GetProperty("id").GetGuid();
        var commitBody = Json(CommitBody(review));

        async Task<long> IntruderCategoryCountAsync() => await ScalarAsync(
            $"SELECT COUNT(*) FROM categories WHERE customer_id = '{intruderCustomerId}'");
        async Task<long> IntruderSeededMarkerAsync() => await ScalarAsync(
            "SELECT COUNT(*) FROM customers " +
            $"WHERE id = '{intruderCustomerId}' AND categories_seeded_at IS NOT NULL");

        Assert.Equal(0L, await IntruderCategoryCountAsync());
        Assert.Equal(0L, await IntruderSeededMarkerAsync());

        var missing = await SendAsync(Post($"{ReviewsPath}/{Guid.NewGuid()}/commit", commitBody, session: intruderSession));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("not_found", await ErrorKindAsync(missing));
        Assert.Equal(0L, await IntruderCategoryCountAsync());
        Assert.Equal(0L, await IntruderSeededMarkerAsync());

        var foreign = await SendAsync(Post($"{ReviewsPath}/{reviewId}/commit", commitBody, session: intruderSession));
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        Assert.Equal("not_found", await ErrorKindAsync(foreign));
        Assert.Equal(0L, await IntruderCategoryCountAsync());
        Assert.Equal(0L, await IntruderSeededMarkerAsync());

        Assert.Equal(0L, await CountRowsAsync("statement_imports"));
        Assert.Equal(0L, await CountRowsAsync("transactions"));
        Assert.Equal(0L, await CountRowsAsync("import_commit_receipts"));
        var reread = await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{reviewId}", session: ownerSession)));
        Assert.Equal(Version(review), reread.GetProperty("summary").GetProperty("version").GetInt32());
    }

    [Fact]
    public async Task SourceCanaryNeverReachesLogs()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var csv = "one\ntwo\nthree\nfour\nfive\nsix\nDate,Amount,Balance,Description\n" + "2024/01/02,-10.00,0.00,CanaryDescription_7731\n" + "2024/01/03,-11.00,0.00,Second row\n";
        var file = System.Text.Encoding.UTF8.GetBytes(csv);
        var review = await PrepareAsync(session, accountId, file, new DateOnly(2024, 1, 1), new DateOnly(2024, 1, 31), sourceKind: "fnb");
        var commit = await SendAsync(Post($"{ReviewsPath}/{review.GetProperty("summary").GetProperty("id").GetGuid()}/commit", Json(CommitBody(review)), session: session));
        Assert.Equal(HttpStatusCode.Created, commit.StatusCode);
        Assert.False(Factory.LogCapture.Contains("Canary"));
        Assert.False(Factory.LogCapture.Contains("CanaryDescription_7731"));
    }

    [Fact]
    public async Task ReviewSuggestionsUseOwnedTagNamesAsCompleteTokens()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var tagResponse = await SendAsync(Post("/v1/finance/merchant-tags", Json(new { display_name = "Woolworths" }), session: session));
        Assert.Equal(HttpStatusCode.Created, tagResponse.StatusCode);
        var tagId = (await BodyAsync(tagResponse)).GetProperty("id").GetGuid();

        var csv = "one\ntwo\nthree\nfour\nfive\nsix\n" + "Date,Amount,Balance,Description\n" + "2024/01/02,-10.00,0.00,Woolworths groceries\n" + "2024/01/03,-11.00,0.00,WoolworthsX groceries\n";
        var review = await PrepareAsync(session, accountId, System.Text.Encoding.UTF8.GetBytes(csv), new DateOnly(2024, 1, 1), new DateOnly(2024, 1, 31));
        var rows = Rows(review);
        var suggestedRow = rows.Single(row => row.GetProperty("description").GetString() == "Woolworths groceries");
        var nonMatchingRow = rows.Single(row => row.GetProperty("description").GetString() == "WoolworthsX groceries");
        Assert.Contains(tagId.ToString(), suggestedRow.GetProperty("suggested_tag_ids").EnumerateArray().Select(value => value.GetString()));
        Assert.DoesNotContain(tagId.ToString(), nonMatchingRow.GetProperty("suggested_tag_ids").EnumerateArray().Select(value => value.GetString()));
        Assert.Equal(
            "tag_name",
            suggestedRow.GetProperty("suggested_tag_evidence")
                .GetProperty(tagId.ToString())
                .GetProperty("kind")
                .GetString());
        Assert.Empty(suggestedRow.GetProperty("selected_tag_ids").EnumerateArray());
    }

    [Fact]
    public async Task ReviewSuggestionsIncludeUserAliases()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var tagResponse = await SendAsync(Post("/v1/finance/merchant-tags", Json(new { display_name = "Serene Pharmacy" }), session: session));
        var tagId = (await BodyAsync(tagResponse)).GetProperty("id").GetGuid();
        var aliasResponse = await SendAsync(Post("/v1/finance/merchant-aliases", Json(new
        {
            display_alias = "apteek",
            merchant_tag_id = tagId,
        }), session: session));
        Assert.Equal(HttpStatusCode.Created, aliasResponse.StatusCode);

        var config = new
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
        };
        var csv = "Date,Description,Amount\n2025-01-02,SERENE APTEEK 410586*5387 02 OCT,-100.00\n";
        var review = await PrepareAsync(session, accountId, System.Text.Encoding.UTF8.GetBytes(csv), new DateOnly(2025, 1, 1), new DateOnly(2025, 1, 31), sourceKind: "generic_csv", parserConfig: config);

        var reviewRow = Rows(review).Single();
        var suggested = reviewRow.GetProperty("suggested_tag_ids").EnumerateArray().Select(value => value.GetString()).ToArray();
        Assert.Contains(tagId.ToString(), suggested);
        Assert.Equal(
            "alias",
            reviewRow.GetProperty("suggested_tag_evidence")
                .GetProperty(tagId.ToString())
                .GetProperty("kind")
                .GetString());
    }

    [Fact]
    public async Task CategoryOnlyMultiRowAssignmentWritesExactlyItsExplicitTargets()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var categoryBody = await BodyAsync(await SendAsync(Get("/v1/finance/categories", session: session)));
        Guid CategoryId(string name) =>
            categoryBody.GetProperty("categories").EnumerateArray()
                .Single(item => item.GetProperty("display_name").GetString() == name)
                .GetProperty("id").GetGuid();
        var groceries = CategoryId("Groceries");
        var dining = CategoryId("Dining out");
        var travel = CategoryId("Travel");

        var tagResponse = await SendAsync(Post("/v1/finance/merchant-tags", Json(new { display_name = "Multi scope tag" }), session: session));
        Assert.Equal(HttpStatusCode.Created, tagResponse.StatusCode);
        var tagId = (await BodyAsync(tagResponse)).GetProperty("id").GetGuid();
        var neighborDescription = "Multi neighbor market";
        var aliasResponse = await SendAsync(Post("/v1/finance/merchant-aliases", Json(new
        {
            display_alias = neighborDescription,
            merchant_tag_id = tagId,
            category_id = groceries,
        }), session: session));
        Assert.Equal(HttpStatusCode.Created, aliasResponse.StatusCode);
        var aliasId = (await BodyAsync(aliasResponse)).GetProperty("id").GetGuid();

        var config = new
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
        };
        var review = await PrepareAsync(
            session,
            accountId,
            System.Text.Encoding.UTF8.GetBytes("Date,Description,Amount\n2025-01-02,Multi neighbor market,-10.00\n2025-01-03,Multi target one,-20.00\n2025-01-04,Multi target two,-30.00\n"),
            new DateOnly(2025, 1, 1),
            new DateOnly(2025, 1, 31),
            sourceKind: "generic_csv",
            parserConfig: config);
        var reviewId = review.GetProperty("summary").GetProperty("id").GetGuid();
        var rows = Rows(review);
        var neighbor = rows.Single(row => row.GetProperty("description").GetString() == neighborDescription);
        var targetOne = rows.Single(row => row.GetProperty("description").GetString() == "Multi target one");
        var targetTwo = rows.Single(row => row.GetProperty("description").GetString() == "Multi target two");
        Assert.Equal(groceries, neighbor.GetProperty("suggested_category_id").GetGuid());
        Assert.Equal(1, review.GetProperty("summary").GetProperty("categorised_count").GetInt32());
        var neighborRaw = neighbor.GetRawText();

        var aliasUpdate = await SendAsync(Patch($"/v1/finance/merchant-aliases/{aliasId}", Json(new
        {
            display_alias = neighborDescription,
            merchant_tag_id = tagId,
            category_id = travel,
        }), session: session));
        Assert.Equal(HttpStatusCode.OK, aliasUpdate.StatusCode);

        var setBoth = await SendAsync(Patch($"{ReviewsPath}/{reviewId}", Json(new
        {
            expected_review_version = Version(review),
            decisions = new[]
            {
                new { row_id = targetOne.GetProperty("row_id").GetGuid(), selected_category_id = dining },
                new { row_id = targetTwo.GetProperty("row_id").GetGuid(), selected_category_id = dining },
            },
        }), session: session));
        Assert.Equal(HttpStatusCode.OK, setBoth.StatusCode);
        var setSummary = await BodyAsync(setBoth);
        Assert.Equal(Version(review) + 1, Version(setSummary));

        var after = await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{reviewId}", session: session)));
        var afterRows = Rows(after);
        Assert.Equal(neighborRaw, afterRows.Single(row => row.GetProperty("description").GetString() == neighborDescription).GetRawText());
        foreach (var description in new[] { "Multi target one", "Multi target two" })
        {
            var row = afterRows.Single(item => item.GetProperty("description").GetString() == description);
            Assert.Equal(dining, row.GetProperty("selected_category_id").GetGuid());
            Assert.True(row.GetProperty("category_decided").GetBoolean());
        }
        Assert.Equal(3, after.GetProperty("summary").GetProperty("categorised_count").GetInt32());
        Assert.NotEqual(Hash(review), Hash(after));
    }

    [Fact]
    public async Task CategoryOnlyPatchWritesOnlyExplicitTargetsAndPreservesNeighborEvidence()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var categoryBody = await BodyAsync(await SendAsync(Get("/v1/finance/categories", session: session)));
        Guid CategoryId(string name) =>
            categoryBody.GetProperty("categories").EnumerateArray()
                .Single(item => item.GetProperty("display_name").GetString() == name)
                .GetProperty("id").GetGuid();
        var groceries = CategoryId("Groceries");
        var dining = CategoryId("Dining out");
        var travel = CategoryId("Travel");

        var tagResponse = await SendAsync(Post("/v1/finance/merchant-tags", Json(new { display_name = "Category scope tag" }), session: session));
        Assert.Equal(HttpStatusCode.Created, tagResponse.StatusCode);
        var tagId = (await BodyAsync(tagResponse)).GetProperty("id").GetGuid();

        var neighborDescription = "Neighbor market scope";
        var targetDescription = "Target market scope";
        var aliasResponse = await SendAsync(Post("/v1/finance/merchant-aliases", Json(new
        {
            display_alias = neighborDescription,
            merchant_tag_id = tagId,
            category_id = groceries,
        }), session: session));
        Assert.Equal(HttpStatusCode.Created, aliasResponse.StatusCode);
        var aliasId = (await BodyAsync(aliasResponse)).GetProperty("id").GetGuid();

        var targetAliasResponse = await SendAsync(Post("/v1/finance/merchant-aliases", Json(new
        {
            display_alias = targetDescription,
            merchant_tag_id = tagId,
            category_id = travel,
        }), session: session));
        Assert.Equal(HttpStatusCode.Created, targetAliasResponse.StatusCode);
        var targetAliasId = (await BodyAsync(targetAliasResponse)).GetProperty("id").GetGuid();

        var config = new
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
        };
        var csv = "Date,Description,Amount\n" +
                  $"2025-01-02,{neighborDescription},-10.00\n" +
                  $"2025-01-03,{targetDescription},-20.00\n";
        var review = await PrepareAsync(session, accountId, System.Text.Encoding.UTF8.GetBytes(csv), new DateOnly(2025, 1, 1), new DateOnly(2025, 1, 31), sourceKind: "generic_csv", parserConfig: config);
        var reviewId = review.GetProperty("summary").GetProperty("id").GetGuid();
        var beforeRows = Rows(review);
        var neighborBefore = beforeRows.Single(row => row.GetProperty("description").GetString() == neighborDescription);
        var targetBefore = beforeRows.Single(row => row.GetProperty("description").GetString() == targetDescription);
        var neighborRowId = neighborBefore.GetProperty("row_id").GetGuid();
        var targetRowId = targetBefore.GetProperty("row_id").GetGuid();
        Assert.Equal(groceries, neighborBefore.GetProperty("suggested_category_id").GetGuid());
        Assert.Equal(travel, targetBefore.GetProperty("suggested_category_id").GetGuid());
        Assert.Contains(tagId, neighborBefore.GetProperty("suggested_tag_ids").EnumerateArray().Select(value => value.GetGuid()));
        Assert.Equal(2, review.GetProperty("summary").GetProperty("categorised_count").GetInt32());
        var neighborRawBefore = neighborBefore.GetRawText();
        var neighborUpdatedBefore = await StringScalarAsync($"SELECT updated_at::text FROM import_review_rows WHERE row_id = '{neighborRowId}'");

        // Change the alias evidence after preparation. The legacy whole-review
        // refresh would rewrite the neighbor's stored suggestion; the isolated
        // lane must leave it exactly as prepared.
        var aliasUpdate = await SendAsync(Patch($"/v1/finance/merchant-aliases/{aliasId}", Json(new
        {
            display_alias = neighborDescription,
            merchant_tag_id = tagId,
            category_id = dining,
        }), session: session));
        Assert.Equal(HttpStatusCode.OK, aliasUpdate.StatusCode);

        var setTarget = await SendAsync(Patch($"{ReviewsPath}/{reviewId}", Json(new
        {
            expected_review_version = Version(review),
            decisions = new[] { new { row_id = targetRowId, selected_category_id = dining } },
        }), session: session));
        Assert.Equal(HttpStatusCode.OK, setTarget.StatusCode);
        var setSummary = await BodyAsync(setTarget);
        Assert.Equal(Version(review) + 1, Version(setSummary));
        var afterSet = await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{reviewId}", session: session)));
        var afterSetRows = Rows(afterSet);
        var neighborAfterSet = afterSetRows.Single(row => row.GetProperty("description").GetString() == neighborDescription);
        var targetAfterSet = afterSetRows.Single(row => row.GetProperty("description").GetString() == targetDescription);
        Assert.Equal(neighborRawBefore, neighborAfterSet.GetRawText());
        Assert.Equal(neighborUpdatedBefore, await StringScalarAsync($"SELECT updated_at::text FROM import_review_rows WHERE row_id = '{neighborRowId}'"));
        Assert.Equal(dining, targetAfterSet.GetProperty("selected_category_id").GetGuid());
        Assert.True(targetAfterSet.GetProperty("category_decided").GetBoolean());
        Assert.Equal(travel, targetAfterSet.GetProperty("suggested_category_id").GetGuid());
        Assert.Equal(2, afterSet.GetProperty("summary").GetProperty("categorised_count").GetInt32());
        Assert.NotEqual(Hash(review), Hash(afterSet));

        // Change the other row's evidence again, then Clear only the neighbor.
        var targetAliasUpdate = await SendAsync(Patch($"/v1/finance/merchant-aliases/{targetAliasId}", Json(new
        {
            display_alias = targetDescription,
            merchant_tag_id = tagId,
            category_id = dining,
        }), session: session));
        Assert.Equal(HttpStatusCode.OK, targetAliasUpdate.StatusCode);

        var clearNeighbor = await SendAsync(Patch($"{ReviewsPath}/{reviewId}", Json(new
        {
            expected_review_version = Version(afterSet),
            decisions = new[] { new { row_id = neighborRowId, selected_category_id = (Guid?)null } },
        }), session: session));
        Assert.Equal(HttpStatusCode.OK, clearNeighbor.StatusCode);
        var afterClear = await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{reviewId}", session: session)));
        var neighborAfterClear = Rows(afterClear).Single(row => row.GetProperty("description").GetString() == neighborDescription);
        var targetAfterClear = Rows(afterClear).Single(row => row.GetProperty("description").GetString() == targetDescription);
        Assert.Equal(JsonValueKind.Null, neighborAfterClear.GetProperty("selected_category_id").ValueKind);
        Assert.True(neighborAfterClear.GetProperty("category_decided").GetBoolean());
        Assert.Equal(targetAfterSet.GetRawText(), targetAfterClear.GetRawText());
        Assert.Equal(groceries, neighborAfterClear.GetProperty("suggested_category_id").GetGuid());

        // Change the target's evidence again, then Restore the neighbor.
        // Restore copies the neighbor's stored suggestion at preparation
        // (Groceries), never a replacement alias.
        var targetAliasUpdateAgain = await SendAsync(Patch($"/v1/finance/merchant-aliases/{targetAliasId}", Json(new
        {
            display_alias = targetDescription,
            merchant_tag_id = tagId,
            category_id = groceries,
        }), session: session));
        Assert.Equal(HttpStatusCode.OK, targetAliasUpdateAgain.StatusCode);

        var aliasUpdateAgain = await SendAsync(Patch($"/v1/finance/merchant-aliases/{aliasId}", Json(new
        {
            display_alias = neighborDescription,
            merchant_tag_id = tagId,
            category_id = travel,
        }), session: session));
        Assert.Equal(HttpStatusCode.OK, aliasUpdateAgain.StatusCode);

        var restoreNeighbor = await SendAsync(Patch($"{ReviewsPath}/{reviewId}", Json(new
        {
            expected_review_version = Version(afterClear),
            decisions = new[] { new { row_id = neighborRowId, reset_category_to_suggestion = true } },
        }), session: session));
        Assert.Equal(HttpStatusCode.OK, restoreNeighbor.StatusCode);
        var afterRestore = await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{reviewId}", session: session)));
        var neighborAfterRestore = Rows(afterRestore).Single(row => row.GetProperty("description").GetString() == neighborDescription);
        var targetAfterRestore = Rows(afterRestore).Single(row => row.GetProperty("description").GetString() == targetDescription);
        Assert.Equal(groceries, neighborAfterRestore.GetProperty("suggested_category_id").GetGuid());
        Assert.Equal(groceries, neighborAfterRestore.GetProperty("selected_category_id").GetGuid());
        Assert.False(neighborAfterRestore.GetProperty("category_decided").GetBoolean());
        Assert.Equal(targetAfterSet.GetRawText(), targetAfterRestore.GetRawText());
        Assert.Equal(neighborRawBefore, neighborAfterRestore.GetRawText());

        // Explicit refresh remains the independent evidence path: it recomputes
        // the current aliases (neighbor Travel, target Groceries) while keeping
        // the target's deliberate Dining decision.
        var refresh = await SendAsync(Post($"{ReviewsPath}/{reviewId}/refresh", Json(new { expected_review_version = Version(afterRestore) }), session: session));
        Assert.Equal(HttpStatusCode.OK, refresh.StatusCode);
        var afterRefresh = await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{reviewId}", session: session)));
        var refreshedRows = Rows(afterRefresh);
        var neighborAfterRefresh = refreshedRows.Single(row => row.GetProperty("description").GetString() == neighborDescription);
        var targetAfterRefresh = refreshedRows.Single(row => row.GetProperty("description").GetString() == targetDescription);
        Assert.Equal(travel, neighborAfterRefresh.GetProperty("suggested_category_id").GetGuid());
        Assert.Equal(travel, neighborAfterRefresh.GetProperty("selected_category_id").GetGuid());
        Assert.False(neighborAfterRefresh.GetProperty("category_decided").GetBoolean());
        Assert.Equal(groceries, targetAfterRefresh.GetProperty("suggested_category_id").GetGuid());
        Assert.Equal(dining, targetAfterRefresh.GetProperty("selected_category_id").GetGuid());
        Assert.True(targetAfterRefresh.GetProperty("category_decided").GetBoolean());

        // Accepting the displayed UUID when it is already selected still needs
        // the version and deliberate provenance to move.
        var acceptSame = await SendAsync(Patch($"{ReviewsPath}/{reviewId}", Json(new
        {
            expected_review_version = Version(afterRefresh),
            decisions = new[] { new { row_id = neighborRowId, selected_category_id = travel } },
        }), session: session));
        Assert.Equal(HttpStatusCode.OK, acceptSame.StatusCode);
        var accepted = await BodyAsync(acceptSame);
        Assert.Equal(Version(afterRefresh) + 1, Version(accepted));
        var afterAccept = await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{reviewId}", session: session)));
        var neighborAfterAccept = Rows(afterAccept).Single(row => row.GetProperty("description").GetString() == neighborDescription);
        var targetAfterAccept = Rows(afterAccept).Single(row => row.GetProperty("description").GetString() == targetDescription);
        Assert.Equal(travel, neighborAfterAccept.GetProperty("selected_category_id").GetGuid());
        Assert.True(neighborAfterAccept.GetProperty("category_decided").GetBoolean());
        Assert.Equal(targetAfterRefresh.GetRawText(), targetAfterAccept.GetRawText());
    }

    [Fact]
    public async Task CategoryOnlyPatchValidationFailuresLeaveTheReviewUnchanged()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var categoryBody = await BodyAsync(await SendAsync(Get("/v1/finance/categories", session: session)));
        Guid CategoryId(string name) =>
            categoryBody.GetProperty("categories").EnumerateArray()
                .Single(item => item.GetProperty("display_name").GetString() == name)
                .GetProperty("id").GetGuid();
        var dining = CategoryId("Dining out");
        var uncategorised = CategoryId("Uncategorised");

        var config = new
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
        };
        var review = await PrepareAsync(
            session,
            accountId,
            System.Text.Encoding.UTF8.GetBytes("Date,Description,Amount\n2025-01-02,First scope row,-10.00\n2025-01-03,Second scope row,-20.00\n"),
            new DateOnly(2025, 1, 1),
            new DateOnly(2025, 1, 31),
            sourceKind: "generic_csv",
            parserConfig: config);
        var reviewId = review.GetProperty("summary").GetProperty("id").GetGuid();
        var rows = Rows(review);
        var firstRow = rows[0].GetProperty("row_id").GetGuid();
        var secondRow = rows[1].GetProperty("row_id").GetGuid();
        var rowsBefore = string.Join('\n', rows.Select(row => row.GetRawText()));

        async Task AssertUnchangedAsync()
        {
            var reread = await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{reviewId}", session: session)));
            Assert.Equal(Version(review), reread.GetProperty("summary").GetProperty("version").GetInt32());
            Assert.Equal(Hash(review), reread.GetProperty("summary").GetProperty("summary_hash").GetString());
            Assert.Equal(rowsBefore, string.Join('\n', Rows(reread).Select(row => row.GetRawText())));
        }

        FutureFailure missing = new(
            HttpStatusCode.BadRequest,
            "invalid_request",
            new { expected_review_version = Version(review), decisions = new[] { new { row_id = Guid.NewGuid(), selected_category_id = dining } } });
        await AssertFailureAsync(missing);
        await AssertUnchangedAsync();

        await AssertFailureAsync(new(
            HttpStatusCode.BadRequest,
            "invalid_request",
            new { expected_review_version = Version(review), decisions = new[] { new { row_id = firstRow, selected_category_id = dining }, new { row_id = firstRow, selected_category_id = dining } } }));
        await AssertUnchangedAsync();

        await AssertFailureAsync(new(
            HttpStatusCode.Conflict,
            "version_conflict",
            new { expected_review_version = Version(review) - 1, decisions = new[] { new { row_id = firstRow, selected_category_id = dining } } }));
        await AssertUnchangedAsync();

        await AssertFailureAsync(new(
            HttpStatusCode.Conflict,
            "category_unavailable",
            new { expected_review_version = Version(review), decisions = new[] { new { row_id = firstRow, selected_category_id = dining }, new { row_id = secondRow, selected_category_id = Guid.NewGuid() } } }));
        await AssertUnchangedAsync();

        await AssertFailureAsync(new(
            HttpStatusCode.Conflict,
            "category_unavailable",
            new { expected_review_version = Version(review), decisions = new[] { new { row_id = firstRow, selected_category_id = uncategorised } } }));
        await AssertUnchangedAsync();

        var (otherSession, _) = await NewCustomerAsync();
        var otherCategories = await BodyAsync(await SendAsync(Get("/v1/finance/categories", session: otherSession)));
        var foreignCategory = otherCategories.GetProperty("categories").EnumerateArray()
            .Single(item => item.GetProperty("display_name").GetString() == "Groceries").GetProperty("id").GetGuid();
        await AssertFailureAsync(new(
            HttpStatusCode.Conflict,
            "category_unavailable",
            new { expected_review_version = Version(review), decisions = new[] { new { row_id = firstRow, selected_category_id = foreignCategory } } }));
        await AssertUnchangedAsync();

        var created = await BodyAsync(await SendAsync(Post("/v1/finance/categories", Json(new { display_name = "Scope archived category", kind = "Expense" }), session: session)));
        var archivedCategory = created.GetProperty("id").GetGuid();
        var archive = await SendAsync(Post($"/v1/finance/categories/{archivedCategory}/archive", "{}", session: session));
        Assert.Equal(HttpStatusCode.OK, archive.StatusCode);
        await AssertFailureAsync(new(
            HttpStatusCode.Conflict,
            "category_unavailable",
            new { expected_review_version = Version(review), decisions = new[] { new { row_id = firstRow, selected_category_id = archivedCategory } } }));
        await AssertUnchangedAsync();

        var createdDeleted = await BodyAsync(await SendAsync(Post("/v1/finance/categories", Json(new { display_name = "Scope deleted category", kind = "Expense" }), session: session)));
        var deletedCategory = createdDeleted.GetProperty("id").GetGuid();
        var delete = await SendAsync(Delete($"/v1/finance/categories/{deletedCategory}", session: session));
        Assert.Equal(HttpStatusCode.OK, delete.StatusCode);
        await AssertFailureAsync(new(
            HttpStatusCode.Conflict,
            "category_unavailable",
            new { expected_review_version = Version(review), decisions = new[] { new { row_id = firstRow, selected_category_id = deletedCategory } } }));
        await AssertUnchangedAsync();

        var otherAccount = await CreateAccountAsync(otherSession);
        var otherReview = await PrepareAsync(
            otherSession,
            otherAccount,
            System.Text.Encoding.UTF8.GetBytes("Date,Description,Amount\n2025-01-02,Foreign review row,-10.00\n"),
            new DateOnly(2025, 1, 1),
            new DateOnly(2025, 1, 31),
            sourceKind: "generic_csv",
            parserConfig: config);
        var foreignRow = Rows(otherReview)[0].GetProperty("row_id").GetGuid();
        await AssertFailureAsync(new(
            HttpStatusCode.BadRequest,
            "invalid_request",
            new { expected_review_version = Version(review), decisions = new[] { new { row_id = foreignRow, selected_category_id = dining } } }));
        await AssertUnchangedAsync();

        var validAfterFailures = await SendAsync(Patch($"{ReviewsPath}/{reviewId}", Json(new
        {
            expected_review_version = Version(review),
            decisions = new[] { new { row_id = firstRow, selected_category_id = dining } },
        }), session: session));
        Assert.Equal(HttpStatusCode.OK, validAfterFailures.StatusCode);
        var validSummary = await BodyAsync(validAfterFailures);
        Assert.Equal(Version(review) + 1, Version(validSummary));
        var validReview = await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{reviewId}", session: session)));
        Assert.Equal(dining, Rows(validReview).Single(row => row.GetProperty("row_id").GetGuid() == firstRow).GetProperty("selected_category_id").GetGuid());
        Assert.Equal(1, validReview.GetProperty("summary").GetProperty("categorised_count").GetInt32());

        async Task AssertFailureAsync(FutureFailure failure)
        {
            var response = await SendAsync(Patch($"{ReviewsPath}/{reviewId}", Json(failure.Body), session: session));
            Assert.Equal(failure.Status, response.StatusCode);
            Assert.Equal(failure.Kind, await ErrorKindAsync(response));
        }
    }

    [Fact]
    public async Task CategoryOnlyPatchRejectsCategoryArchivedBeforeCommit()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var config = new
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
        };
        var review = await PrepareAsync(
            session,
            accountId,
            System.Text.Encoding.UTF8.GetBytes("Date,Description,Amount\n2025-01-02,Commit scope row,-10.00\n"),
            new DateOnly(2025, 1, 1),
            new DateOnly(2025, 1, 31),
            sourceKind: "generic_csv",
            parserConfig: config);
        var reviewId = review.GetProperty("summary").GetProperty("id").GetGuid();
        var rowId = Rows(review)[0].GetProperty("row_id").GetGuid();
        var created = await BodyAsync(await SendAsync(Post("/v1/finance/categories", Json(new { display_name = "Commit scope category", kind = "Expense" }), session: session)));
        var categoryId = created.GetProperty("id").GetGuid();

        var patch = await SendAsync(Patch($"{ReviewsPath}/{reviewId}", Json(new
        {
            expected_review_version = Version(review),
            decisions = new[] { new { row_id = rowId, selected_category_id = categoryId } },
        }), session: session));
        Assert.Equal(HttpStatusCode.OK, patch.StatusCode);
        var patched = await BodyAsync(patch);

        var archive = await SendAsync(Post($"/v1/finance/categories/{categoryId}/archive", "{}", session: session));
        Assert.Equal(HttpStatusCode.OK, archive.StatusCode);

        var commit = await SendAsync(Post($"{ReviewsPath}/{reviewId}/commit", Json(CommitBody(patched)), session: session));
        Assert.Equal(HttpStatusCode.Conflict, commit.StatusCode);
        Assert.Equal("category_unavailable", await ErrorKindAsync(commit));
        Assert.Equal(0L, await CountRowsAsync("statement_imports"));
        Assert.Equal(0L, await CountRowsAsync("transactions"));
        Assert.Equal(1L, await CountRowsAsync("import_reviews"));
    }

    private sealed record FutureFailure(HttpStatusCode Status, string Kind, object Body);

    [Fact]
    public async Task NearMatchIsAWarningAndDoesNotSuppress()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var firstCsv = "one\ntwo\nthree\nfour\nfive\nsix\n" + "Date,Amount,Balance,Description\n" + "2025/01/02,-10.00,0.00,Coffee shop\n";
        var first = await PrepareAsync(session, accountId, System.Text.Encoding.UTF8.GetBytes(firstCsv), new DateOnly(2025, 1, 1), new DateOnly(2025, 1, 31));
        var firstCommit = await SendAsync(Post($"{ReviewsPath}/{first.GetProperty("summary").GetProperty("id").GetGuid()}/commit", Json(CommitBody(first)), session: session));
        Assert.Equal(HttpStatusCode.Created, firstCommit.StatusCode);

        var secondCsv = "one\ntwo\nthree\nfour\nfive\nsix\n" + "Date,Amount,Balance,Description\n" + "2025/01/02,-10.00,0.00,Coffee shop branch\n" + "2025/01/04,-10.00,0.00,Coffee shop evening\n";
        var second = await PrepareAsync(session, accountId, System.Text.Encoding.UTF8.GetBytes(secondCsv), new DateOnly(2025, 1, 1), new DateOnly(2025, 1, 31));
        var rows = Rows(second);
        Assert.Equal(1, second.GetProperty("summary").GetProperty("possible_duplicate_count").GetInt32());
        var nearRow = rows.Single(row => row.GetProperty("description").GetString() == "Coffee shop branch");
        var otherRow = rows.Single(row => row.GetProperty("description").GetString() == "Coffee shop evening");
        Assert.Equal("none", nearRow.GetProperty("duplicate_state").GetString());
        Assert.NotEmpty(nearRow.GetProperty("near_candidates").EnumerateArray());
        Assert.Empty(otherRow.GetProperty("near_candidates").EnumerateArray());
    }

    [Fact]
    public async Task ReviewCanFilterToUntaggedRows()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var tagResponse = await SendAsync(Post("/v1/finance/merchant-tags", Json(new { display_name = "Groceries" }), session: session));
        Assert.Equal(HttpStatusCode.Created, tagResponse.StatusCode);
        var tagId = (await BodyAsync(tagResponse)).GetProperty("id").GetGuid();

        var header = "one\ntwo\nthree\nfour\nfive\nsix\nDate,Amount,Balance,Description\n";
        var review = await PrepareAsync(session, accountId, System.Text.Encoding.UTF8.GetBytes(header + "2025/01/02,-10.00,0.00,Tagged row\n2025/01/03,-11.00,0.00,Untagged row\n"), new DateOnly(2025, 1, 1), new DateOnly(2025, 1, 31));
        var reviewId = review.GetProperty("summary").GetProperty("id").GetGuid();
        var rows = Rows(review);
        var taggedRow = rows.Single(row => row.GetProperty("description").GetString() == "Tagged row");

        var patch = await SendAsync(Patch($"{ReviewsPath}/{reviewId}", Json(new
        {
            expected_review_version = Version(review),
            decisions = new[] { new { row_id = taggedRow.GetProperty("row_id").GetGuid(), selected_tag_ids = new[] { tagId } } },
        }), session: session));
        Assert.Equal(HttpStatusCode.OK, patch.StatusCode);

        var filtered = await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{reviewId}?untagged=true", session: session)));
        var filteredRows = Rows(filtered);
        Assert.Single(filteredRows);
        Assert.Equal("Untagged row", filteredRows[0].GetProperty("description").GetString());
        Assert.Equal(1, filtered.GetProperty("page").GetProperty("total").GetInt32());

        var all = Rows(await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{reviewId}", session: session))));
        Assert.Equal(2, all.Length);
    }

    [Fact]
    public async Task ReviewDescriptionFilterIsLiteralBodyOnlyAndPrivate()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var header = "one\ntwo\nthree\nfour\nfive\nsix\nDate,Amount,Balance,Description\n";
        var csv = header +
            "2025/01/02,-10.00,0.00,SuperSpar Dely Road\n" +
            "2025/01/03,-11.00,0.00,Spar Menlyn\n" +
            "2025/01/04,-12.00,0.00,Woolworths Food\n" +
            "2025/01/05,-13.00,0.00,100% Coffee\n" +
            "2025/01/06,-14.00,0.00,PrivateCanary_7731\n";
        var review = await PrepareAsync(session, accountId, System.Text.Encoding.UTF8.GetBytes(csv), new DateOnly(2025, 1, 1), new DateOnly(2025, 1, 31));
        var reviewId = review.GetProperty("summary").GetProperty("id").GetGuid();

        // The GET route carries only nonsensitive filters; description query
        // parameters are ignored rather than treated as private search input.
        var getAttempt = await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{reviewId}?description=PrivateCanary_7731", session: session)));
        Assert.Equal(5, Rows(getAttempt).Length);
        Assert.Equal(5, getAttempt.GetProperty("page").GetProperty("total").GetInt32());

        async Task<JsonElement> QueryAsync(object body)
        {
            var response = await SendAsync(Post($"{ReviewsPath}/{reviewId}/query", Json(body), session: session));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

            return await BodyAsync(response);
        }

        var filtered = await QueryAsync(new { description = "  SPAR  " });
        var filteredRows = Rows(filtered);
        Assert.Equal(2, filteredRows.Length);
        Assert.Equal(2, filtered.GetProperty("page").GetProperty("total").GetInt32());
        Assert.Equal(
            new[] { "SuperSpar Dely Road", "Spar Menlyn" },
            filteredRows.Select(row => row.GetProperty("description").GetString()).ToArray());

        var secondPage = await QueryAsync(new
        {
            page = 2,
            page_size = 1,
            sort_direction = "asc",
            description = "spar",
        });
        Assert.Single(Rows(secondPage));
        Assert.Equal("Spar Menlyn", Rows(secondPage)[0].GetProperty("description").GetString());
        Assert.Equal(2, secondPage.GetProperty("page").GetProperty("total").GetInt32());

        var literalPercent = await QueryAsync(new { description = "%" });
        Assert.Single(Rows(literalPercent));
        Assert.Equal("100% Coffee", Rows(literalPercent)[0].GetProperty("description").GetString());

        var noMatch = await QueryAsync(new { description = "NoSuchMerchant" });
        Assert.Empty(Rows(noMatch));
        Assert.Equal(0, noMatch.GetProperty("page").GetProperty("total").GetInt32());

        var canaryResponse = await QueryAsync(new { description = "PrivateCanary_7731" });
        Assert.Single(Rows(canaryResponse));
        Assert.False(Factory.LogCapture.Contains("PrivateCanary_7731"));

        var tooLong = await SendAsync(Post($"{ReviewsPath}/{reviewId}/query", Json(new { description = new string('a', 201) }), session: session));
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        Assert.Equal("invalid_request", await ErrorKindAsync(tooLong));

        var unknown = await SendAsync(Post($"{ReviewsPath}/{reviewId}/query", Json(new { description = "spar", unexpected = true }), session: session));
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Equal("invalid_request", await ErrorKindAsync(unknown));
    }

    [Fact]
    public async Task ReviewCanFilterToPossibleDuplicates()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var header = "one\ntwo\nthree\nfour\nfive\nsix\nDate,Amount,Balance,Description\n";
        var first = await PrepareAsync(session, accountId, System.Text.Encoding.UTF8.GetBytes(header + "2025/01/02,-10.00,0.00,Coffee shop\n"), new DateOnly(2025, 1, 1), new DateOnly(2025, 1, 31));
        var firstCommit = await SendAsync(Post($"{ReviewsPath}/{first.GetProperty("summary").GetProperty("id").GetGuid()}/commit", Json(CommitBody(first)), session: session));
        Assert.Equal(HttpStatusCode.Created, firstCommit.StatusCode);

        var secondCsv = header + "2025/01/02,-10.00,0.00,Coffee shop branch\n2025/01/04,-22.00,0.00,Bookstore\n";
        var second = await PrepareAsync(session, accountId, System.Text.Encoding.UTF8.GetBytes(secondCsv), new DateOnly(2025, 1, 1), new DateOnly(2025, 1, 31));
        var reviewId = second.GetProperty("summary").GetProperty("id").GetGuid();
        Assert.Equal(1, second.GetProperty("summary").GetProperty("possible_duplicate_count").GetInt32());

        var filtered = await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{reviewId}?duplicates=possible", session: session)));
        var filteredRows = Rows(filtered);
        Assert.Single(filteredRows);
        Assert.Equal("Coffee shop branch", filteredRows[0].GetProperty("description").GetString());
        Assert.Equal(1, filtered.GetProperty("page").GetProperty("total").GetInt32());

        var excluded = Rows(await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{reviewId}?duplicates=exclude", session: session))));
        Assert.Single(excluded);
        Assert.Equal("Bookstore", excluded[0].GetProperty("description").GetString());

        var all = Rows(await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{reviewId}", session: session))));
        Assert.Equal(2, all.Length);
    }

    [Fact]
    public async Task ReviewCanExcludeSuppressedExactDuplicates()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var header = "one\ntwo\nthree\nfour\nfive\nsix\nDate,Amount,Balance,Description\n";
        var first = await PrepareAsync(session, accountId, System.Text.Encoding.UTF8.GetBytes(header + "2025/01/02,-10.00,0.00,Coffee shop\n"), new DateOnly(2025, 1, 1), new DateOnly(2025, 1, 31));
        var firstCommit = await SendAsync(Post($"{ReviewsPath}/{first.GetProperty("summary").GetProperty("id").GetGuid()}/commit", Json(CommitBody(first)), session: session));
        Assert.Equal(HttpStatusCode.Created, firstCommit.StatusCode);

        var secondCsv = header + "2025/01/02,-10.00,0.00,Coffee shop\n2025/01/04,-22.00,0.00,Bookstore\n";
        var second = await PrepareAsync(session, accountId, System.Text.Encoding.UTF8.GetBytes(secondCsv), new DateOnly(2025, 1, 1), new DateOnly(2025, 1, 31));
        var reviewId = second.GetProperty("summary").GetProperty("id").GetGuid();
        Assert.Equal(1, second.GetProperty("summary").GetProperty("suppressed_count").GetInt32());

        var excluded = await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{reviewId}?duplicates=exclude", session: session)));
        var excludedRows = Rows(excluded);
        Assert.Single(excludedRows);
        Assert.Equal("Bookstore", excludedRows[0].GetProperty("description").GetString());
        Assert.Equal(1, excluded.GetProperty("page").GetProperty("total").GetInt32());

        var all = Rows(await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{reviewId}", session: session))));
        Assert.Equal(2, all.Length);
    }

    [Fact]
    public async Task WithinFileRepeatsRequireAGroupDecision()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var csv = "one\ntwo\nthree\nfour\nfive\nsix\n" + "Date,Amount,Balance,Description\n" + "2025/01/02,-10.00,0.00,Identical coffee\n" + "2025/01/02,-10.00,0.00,Identical coffee\n";
        var review = await PrepareAsync(session, accountId, System.Text.Encoding.UTF8.GetBytes(csv), new DateOnly(2025, 1, 1), new DateOnly(2025, 1, 31));
        var reviewId = review.GetProperty("summary").GetProperty("id").GetGuid();
        var rows = Rows(review);
        Assert.All(rows, row => Assert.Equal("pending", row.GetProperty("within_file_state").GetString()));

        var repeats = await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{reviewId}?repeats=file", session: session)));
        Assert.Equal(2, Rows(repeats).Length);
        Assert.Equal(2, repeats.GetProperty("page").GetProperty("total").GetInt32());
        Assert.All(Rows(repeats), row => Assert.NotNull(row.GetProperty("within_file_group").GetString()));

        var blocked = await SendAsync(Post($"{ReviewsPath}/{reviewId}/commit", Json(CommitBody(review)), session: session));
        Assert.Equal(HttpStatusCode.BadRequest, blocked.StatusCode);
        Assert.Equal("duplicate_decision_required", await ErrorKindAsync(blocked));

        var patch = await SendAsync(Patch(
            $"{ReviewsPath}/{reviewId}",
            Json(new
            {
                expected_review_version = Version(review),
                decisions = new[]
                {
                    new
                    {
                        row_id = rows[0].GetProperty("row_id").GetGuid(),
                        within_file_group = rows[0].GetProperty("within_file_group").GetString(),
                        within_file_action = "keep_all",
                    },
                },
            }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, patch.StatusCode);
        var patched = await BodyAsync(patch);
        var commit = await SendAsync(Post($"{ReviewsPath}/{reviewId}/commit", Json(CommitBody(patched)), session: session));
        Assert.Equal(HttpStatusCode.Created, commit.StatusCode);
        Assert.Equal(2, (await BodyAsync(commit)).GetProperty("statement").GetProperty("imported_count").GetInt32());
        Assert.Equal(2L, await CountRowsAsync("transactions"));
    }

    [Fact]
    public async Task EmptyDescriptionAndLiteralFallbackHaveDifferentIdentities()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var config = new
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
        };

        var empty = await PrepareAsync(session, accountId, System.Text.Encoding.UTF8.GetBytes("Date,Description,Amount\n2025-01-02,,-10.00\n"), new DateOnly(2025, 1, 1), new DateOnly(2025, 1, 31), sourceKind: "generic_csv", parserConfig: config);
        var emptyCommit = await SendAsync(Post($"{ReviewsPath}/{empty.GetProperty("summary").GetProperty("id").GetGuid()}/commit", Json(CommitBody(empty)), session: session));
        Assert.Equal(HttpStatusCode.Created, emptyCommit.StatusCode);

        var literal = await PrepareAsync(
            session, accountId,
            System.Text.Encoding.UTF8.GetBytes("Date,Description,Amount\n2025-01-02,No description,-10.00\n"),
            new DateOnly(2025, 1, 1), new DateOnly(2025, 1, 31),
            sourceKind: "generic_csv", parserConfig: config);
        Assert.Equal(1, literal.GetProperty("summary").GetProperty("imported_count").GetInt32());
        Assert.Equal(0, literal.GetProperty("summary").GetProperty("suppressed_count").GetInt32());

        var literalCommit = await SendAsync(Post($"{ReviewsPath}/{literal.GetProperty("summary").GetProperty("id").GetGuid()}/commit", Json(CommitBody(literal)), session: session));
        Assert.Equal(HttpStatusCode.Created, literalCommit.StatusCode);

        var caseVariant = await PrepareAsync(
            session, accountId,
            System.Text.Encoding.UTF8.GetBytes("Date,Description,Amount\n2025-01-02,no description,-10.00\n"),
            new DateOnly(2025, 1, 1), new DateOnly(2025, 1, 31),
            sourceKind: "generic_csv", parserConfig: config);
        Assert.Equal(0, caseVariant.GetProperty("summary").GetProperty("imported_count").GetInt32());
        Assert.Equal(1, caseVariant.GetProperty("summary").GetProperty("suppressed_count").GetInt32());
    }

    [Fact]
    public async Task SkippingTheMatchedOccurrenceRepairsPairingBeforeCommit()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var preamble = "one\ntwo\nthree\nfour\nfive\nsix\n" + "Date,Amount,Balance,Description\n";
        var firstFile = System.Text.Encoding.UTF8.GetBytes(preamble + "2025/01/02,-10.00,0.00,Same coffee\n");
        var first = await PrepareAsync(session, accountId, firstFile, new DateOnly(2025, 1, 1), new DateOnly(2025, 1, 31));
        var firstCommit = await SendAsync(Post($"{ReviewsPath}/{first.GetProperty("summary").GetProperty("id").GetGuid()}/commit", Json(CommitBody(first)), session: session));
        Assert.Equal(HttpStatusCode.Created, firstCommit.StatusCode);

        var secondFile = System.Text.Encoding.UTF8.GetBytes(preamble + "2025/01/02,-10.00,0.00,Same coffee\n" + "2025/01/02,-10.00,0.00,Same coffee\n");
        var second = await PrepareAsync(session, accountId, secondFile, new DateOnly(2025, 1, 1), new DateOnly(2025, 1, 31));
        Assert.Equal(1, second.GetProperty("summary").GetProperty("imported_count").GetInt32());
        Assert.Equal(1, second.GetProperty("summary").GetProperty("suppressed_count").GetInt32());
        var rows = Rows(second);
        var matchedOccurrence = rows.OrderBy(row => row.GetProperty("source_row_number").GetInt32()).First();
        var reviewId = second.GetProperty("summary").GetProperty("id").GetGuid();

        var skipped = await SendAsync(Patch(
            $"{ReviewsPath}/{reviewId}",
            Json(new
            {
                expected_review_version = Version(second),
                decisions = new[]
                {
                    new
                    {
                        row_id = matchedOccurrence.GetProperty("row_id").GetGuid(),
                        skip = true,
                        within_file_state = "skip",
                    },
                },
            }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, skipped.StatusCode);
        var patched = await BodyAsync(skipped);
        Assert.Equal(0, patched.GetProperty("imported_count").GetInt32());
        Assert.Equal(2, patched.GetProperty("suppressed_count").GetInt32());
        Assert.Equal(0, patched.GetProperty("skipped_count").GetInt32());

        var reread = await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{reviewId}", session: session)));
        var rereadRows = Rows(reread);
        var pairedRow = rereadRows.OrderBy(row => row.GetProperty("source_row_number").GetInt32()).Last();
        Assert.Equal("suppressed", pairedRow.GetProperty("duplicate_state").GetString());
        Assert.Equal("none", pairedRow.GetProperty("within_file_state").GetString());

        var commit = await SendAsync(Post($"{ReviewsPath}/{reviewId}/commit", Json(CommitBody(patched)), session: session));
        Assert.Equal(HttpStatusCode.Created, commit.StatusCode);
        Assert.Equal(0, (await BodyAsync(commit)).GetProperty("statement").GetProperty("imported_count").GetInt32());
        Assert.Equal(1L, await CountRowsAsync("transactions"));
    }

    [Fact]
    public async Task TenThousandRowGenericImportPreparesWithoutCombinatorialWork()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        StringBuilder builder = new StringBuilder("Date,Description,Amount\n");
        for (var index = 0; index < 10_000; index++)
        {
            var date = new DateOnly(2025, 1, 1).AddDays(index % 28);
            builder.Append(date.ToString("yyyy-MM-dd")).Append(",Merchant ").Append(index.ToString("D5")).Append(",-").Append((index + 1).ToString()).Append(".00\n");
        }
        var config = new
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
        };

        var review = await PrepareAsync(session, accountId, Encoding.UTF8.GetBytes(builder.ToString()), new DateOnly(2025, 1, 1), new DateOnly(2025, 1, 31), sourceKind: "generic_csv", parserConfig: config);

        Assert.Equal(10_000, review.GetProperty("summary").GetProperty("total_rows").GetInt32());
        Assert.Equal(10_000, review.GetProperty("summary").GetProperty("imported_count").GetInt32());
        Assert.Equal(0, review.GetProperty("summary").GetProperty("suppressed_count").GetInt32());

        var reviewId = review.GetProperty("summary").GetProperty("id").GetGuid();
        Stopwatch commitClock = Stopwatch.StartNew();
        var commit = await SendAsync(Post($"{ReviewsPath}/{reviewId}/commit", Json(CommitBody(review)), session: session));
        commitClock.Stop();
        Assert.Equal(HttpStatusCode.Created, commit.StatusCode);
        Assert.Equal(10_000, (await BodyAsync(commit)).GetProperty("statement").GetProperty("imported_count").GetInt32());
        Assert.Equal(10_000L, await CountRowsAsync("transactions"));

        Stopwatch replayClock = Stopwatch.StartNew();
        var replay = await SendAsync(Post($"{ReviewsPath}/{reviewId}/commit", Json(CommitBody(review)), session: session));
        replayClock.Stop();
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.True((await BodyAsync(replay)).GetProperty("replayed").GetBoolean());
        Assert.Equal(1L, await CountRowsAsync("statement_imports"));
        Assert.Equal(1L, await CountRowsAsync("import_commit_receipts"));

        Console.WriteLine($"10k import commit {commitClock.ElapsedMilliseconds}ms; " + $"receipt replay {replayClock.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task InconsistentCanonicalDigestAcrossUnpairedRowsFailsClosed()
    {
        var (session, customerId) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var config = new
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
            stable_id_column = 3,
            source_namespace = "bank",
        };
        var first = await PrepareAsync(session, accountId, Encoding.UTF8.GetBytes("Date,Description,Amount,ID\n2025-01-02,Shop one,-10.00,A\n"), new DateOnly(2025, 1, 1), new DateOnly(2025, 1, 31), sourceKind: "generic_csv", parserConfig: config);
        var firstId = first.GetProperty("summary").GetProperty("id").GetGuid();
        var commit = await SendAsync(Post($"{ReviewsPath}/{firstId}/commit", Json(CommitBody(first)), session: session));
        Assert.Equal(HttpStatusCode.Created, commit.StatusCode);

        // Simulate a corrupted/foreign digest: the existing row's canonical
        // components differ from the digest, and its stable ID (A) conflicts
        // with the incoming row's stable ID (B) so the matcher would not pair
        // them. The whole-group canonical check must still fail closed.
        var incomingKey = StatementIdentity.ComputeIdentityKey(
            new DateOnly(2025, 1, 3), -2000, "shop two");
        await ExecuteSqlAsync($"UPDATE transactions SET identity_key = '{incomingKey}' WHERE customer_id = '{customerId}'");

        var secondCsv = "Date,Description,Amount,ID\n2025-01-03,Shop two,-20.00,B\n";
        var options = Json(new { financial_account_id = accountId, source_kind = "generic_csv", parser_config = config, start_date = "2025-01-01", end_date = "2025-01-31", currency = "ZAR", confirm_zar = true, });
        var response = await SendAsync(MultipartPost(ReviewsPath, Encoding.UTF8.GetBytes(secondCsv), options, session: session));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("identity_conflict", await ErrorKindAsync(response));
    }

    [Fact]
    public async Task CanonicalBackfillSuppressesAReimportOfALegacyRow()
    {
        var (session, customerId) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var categories = await BodyAsync(await SendAsync(Get("/v1/finance/categories", session: session)));
        var categoryId = categories.GetProperty("categories").EnumerateArray().First(item => item.GetProperty("display_name").GetString() == "Groceries").GetProperty("id").GetGuid();
        Guid statementId = Guid.NewGuid();
        Guid transactionId = Guid.NewGuid();
        await ExecuteSqlAsync($"""
            INSERT INTO statement_imports (
                id, customer_id, financial_account_id, source_type, statement_label,
                statement_fingerprint, start_date, end_date, created_at, updated_at)
            VALUES (
                '{statementId}', '{customerId}', '{accountId}', 'csv', 'Legacy statement',
                'legacy-fingerprint', DATE '2025-01-01', DATE '2025-01-31', NOW(), NOW());
            INSERT INTO transactions (
                id, customer_id, financial_account_id, statement_import_id, transaction_date,
                description, normalized_description, amount, category_id, source_type,
                source_row_number, identity_key, occurrence_index, created_at, updated_at)
            VALUES (
                '{transactionId}', '{customerId}', '{accountId}', '{statementId}', DATE '2025-01-02',
                'Legacy coffee', 'legacy coffee', -10.00, '{categoryId}', 'csv',
                1, 'legacy-key', 1, NOW(), NOW());
            """);

        // The startup migration has already recorded its marker; this test
        // simulates a populated legacy upgrade by clearing it for the isolated
        // test database.
        await ExecuteSqlAsync(
            "DELETE FROM data_migrations WHERE name = '0006_canonical_identity_backfill'");
        await PersistenceTestSupport.BackfillAsync(TestEnvironment.RequireTestDatabaseUrl());

        var csv = "one\ntwo\nthree\nfour\nfive\nsix\n" + "Date,Amount,Balance,Description\n" + "2025/01/02,-10.00,0.00,Legacy coffee\n";
        var review = await PrepareAsync(session, accountId, System.Text.Encoding.UTF8.GetBytes(csv), new DateOnly(2025, 1, 1), new DateOnly(2025, 1, 31));

        Assert.Equal(0, review.GetProperty("summary").GetProperty("imported_count").GetInt32());
        Assert.Equal(1, review.GetProperty("summary").GetProperty("suppressed_count").GetInt32());
    }

    [Fact]
    public async Task ImportRoutesSetNoStore()
    {
        var (session, _) = await NewCustomerAsync();
        var response = await SendAsync(Get("/v1/finance/imports", session: session));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
    }

    [Fact]
    public async Task BackfillHandlesMixedLegacyAndCanonicalKeys()
    {
        var (session, customerId) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var categories = await BodyAsync(await SendAsync(Get("/v1/finance/categories", session: session)));
        var categoryId = categories.GetProperty("categories").EnumerateArray().First(item => item.GetProperty("display_name").GetString() == "Groceries").GetProperty("id").GetGuid();
        DateOnly date = new DateOnly(2025, 1, 2);
        const long cents = -1000;
        const string display = "Same canonical row";
        const string normalized = "same canonical row";
        var canonicalKey = StatementIdentity.ComputeIdentityKey(date, cents, normalized);
        var canonicalFingerprint = StatementIdentity.ComputeStatementFingerprint(
            [
                new ParsedStatementRow(
                    Guid.NewGuid(), 1, null, 1,
                    new Dictionary<string, string?>(StringComparer.Ordinal)
                    {
                        ["date"] = "2025-01-02",
                        ["description"] = display,
                        ["amount"] = "-10.00",
                    },
                    date, display, normalized, cents, [], [], null, null),
            ],
            new DateOnly(2025, 1, 1), new DateOnly(2025, 1, 31));
        Guid firstStatement = Guid.NewGuid();
        Guid secondStatement = Guid.NewGuid();
        Guid firstTransaction = Guid.NewGuid();
        Guid secondTransaction = Guid.NewGuid();
        await ExecuteSqlAsync($"""
            INSERT INTO statement_imports (
                id, customer_id, financial_account_id, source_type, statement_label,
                statement_fingerprint, start_date, end_date, created_at, updated_at)
            VALUES
                ('{firstStatement}', '{customerId}', '{accountId}', 'csv', 'Legacy one',
                 'legacy-fingerprint-one', DATE '2025-01-01', DATE '2025-01-31',
                 NOW() - INTERVAL '2 minutes', NOW() - INTERVAL '2 minutes'),
                ('{secondStatement}', '{customerId}', '{accountId}', 'csv', 'Legacy two',
                 '{canonicalFingerprint}', DATE '2025-01-01', DATE '2025-01-31',
                 NOW() - INTERVAL '1 minute', NOW() - INTERVAL '1 minute');
            INSERT INTO transactions (
                id, customer_id, financial_account_id, statement_import_id, transaction_date,
                description, normalized_description, amount, category_id, source_type,
                source_row_number, identity_key, occurrence_index, created_at, updated_at)
            VALUES
                ('{firstTransaction}', '{customerId}', '{accountId}', '{firstStatement}',
                 DATE '2025-01-02', '{display}', '{normalized}', -10.00, '{categoryId}', 'csv',
                 1, 'legacy-one', 1, NOW() - INTERVAL '2 minutes', NOW() - INTERVAL '2 minutes'),
                ('{secondTransaction}', '{customerId}', '{accountId}', '{secondStatement}',
                 DATE '2025-01-02', '{display}', '{normalized}', -10.00, '{categoryId}', 'csv',
                 1, '{canonicalKey}', 1, NOW() - INTERVAL '1 minute', NOW() - INTERVAL '1 minute');
            """);
        await ExecuteSqlAsync("DELETE FROM data_migrations WHERE name = '0006_canonical_identity_backfill'");
        await PersistenceTestSupport.BackfillAsync(TestEnvironment.RequireTestDatabaseUrl());

        Assert.Equal(2L, await CountWhereAsync("transactions", $"identity_key = '{canonicalKey}'"));
        Assert.Equal(1L, await CountWhereAsync("transactions", $"identity_key = '{canonicalKey}' AND occurrence_index = 1"));
        Assert.Equal(1L, await CountWhereAsync("transactions", $"identity_key = '{canonicalKey}' AND occurrence_index = 2"));
        Assert.Equal(2L, await CountWhereAsync("statement_imports", $"statement_fingerprint = '{canonicalFingerprint}'"));
        Assert.Equal(1L, await CountWhereAsync("statement_imports", $"statement_fingerprint = '{canonicalFingerprint}' AND fingerprint_occurrence = 1"));
        Assert.Equal(1L, await CountWhereAsync("statement_imports", $"statement_fingerprint = '{canonicalFingerprint}' AND fingerprint_occurrence = 2"));
    }

    [Fact]
    public async Task GenericCsvInspectAndCommit()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var csv = "Date,Description,Amount\n" + "2025-01-02,\"Coffee, large\",-12.34\n" + "2025-01-03,Salary,1000.00\n";
        var file = System.Text.Encoding.UTF8.GetBytes(csv);
        var inspect = await InspectAsync(session, accountId, file, "generic_csv");
        Assert.Equal("generic_csv", inspect.GetProperty("detected_source_kind").GetString());
        Assert.True(inspect.GetProperty("mapping").TryGetProperty("header_line", out _));

        var config = new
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
        };
        var review = await PrepareAsync(session, accountId, file, new DateOnly(2025, 1, 1), new DateOnly(2025, 1, 31), sourceKind: "generic_csv", parserConfig: config);
        Assert.Equal(2, review.GetProperty("summary").GetProperty("imported_count").GetInt32());
        var commit = await SendAsync(Post($"{ReviewsPath}/{review.GetProperty("summary").GetProperty("id").GetGuid()}/commit", Json(CommitBody(review)), session: session));
        Assert.Equal(HttpStatusCode.Created, commit.StatusCode);
    }

    [Fact]
    public async Task PdfRejectedByParserCreatesNoRecordsAndLeaksNoCanary()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var file = BuildPdfWithHeaderlessCanaryPage();
        var inspectOptions = Json(new { financial_account_id = accountId, source_kind = "standard_bank_pdf", });

        var inspect = await SendAsync(MultipartPost(InspectPath, file, inspectOptions, session: session));
        Assert.Equal(HttpStatusCode.BadRequest, inspect.StatusCode);
        Assert.Equal("unsupported_layout", await ErrorKindAsync(inspect));
        var inspectText = await inspect.Content.ReadAsStringAsync();
        Assert.DoesNotContain("CanaryOmitted_7731", inspectText, StringComparison.Ordinal);
        Assert.DoesNotContain("BAD-DATE", inspectText, StringComparison.Ordinal);
        Assert.False(Factory.LogCapture.Contains("CanaryOmitted_7731"));

        var prepareOptions = Json(new { financial_account_id = accountId, source_kind = "standard_bank_pdf", start_date = "2025-01-01", end_date = "2025-01-31", currency = "ZAR", confirm_zar = true, });
        var prepare = await SendAsync(MultipartPost(ReviewsPath, file, prepareOptions, session: session));
        Assert.Equal(HttpStatusCode.BadRequest, prepare.StatusCode);
        Assert.Equal("unsupported_layout", await ErrorKindAsync(prepare));
        var prepareText = await prepare.Content.ReadAsStringAsync();
        Assert.DoesNotContain("CanaryOmitted_7731", prepareText, StringComparison.Ordinal);
        Assert.False(Factory.LogCapture.Contains("CanaryOmitted_7731"));

        Assert.Equal(0L, await CountRowsAsync("import_reviews"));
        Assert.Equal(0L, await CountRowsAsync("import_review_rows"));
        Assert.Equal(0L, await CountRowsAsync("statement_imports"));
        Assert.Equal(0L, await CountRowsAsync("transactions"));
        Assert.Equal(0L, await CountRowsAsync("import_commit_receipts"));
    }

    [Fact]
    public async Task PdfRejectionLeavesSeededFinanceStateUntouched()
    {
        var (session, customerId) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var tagResponse = await SendAsync(Post("/v1/finance/merchant-tags", Json(new { display_name = "SeededTag" }), session: session));
        Assert.Equal(HttpStatusCode.Created, tagResponse.StatusCode);
        var tagId = (await BodyAsync(tagResponse)).GetProperty("id").GetGuid();
        var categoriesBody = await BodyAsync(await SendAsync(Get("/v1/finance/categories", session: session)));
        var groceriesId = categoriesBody.GetProperty("categories").EnumerateArray()
            .First(item => item.GetProperty("display_name").GetString() == "Groceries").GetProperty("id").GetGuid();
        const string header = "one\ntwo\nthree\nfour\nfive\nsix\nDate,Amount,Balance,Description\n";
        var seedReview = await PrepareAsync(
            session,
            accountId,
            Encoding.UTF8.GetBytes(header + "2025/03/01,-10.00,0.00,Seeded merchant one\n2025/03/02,-20.00,0.00,Seeded merchant two\n"),
            new DateOnly(2025, 3, 1),
            new DateOnly(2025, 3, 31));
        var seedReviewId = seedReview.GetProperty("summary").GetProperty("id").GetGuid();
        var seedRow = Rows(seedReview)[0];
        var tagged = await BodyAsync(await SendAsync(Patch(
            $"{ReviewsPath}/{seedReviewId}",
            Json(new
            {
                expected_review_version = Version(seedReview),
                decisions = new[]
                {
                    new
                    {
                        row_id = seedRow.GetProperty("row_id").GetGuid(),
                        selected_tag_ids = new[] { tagId },
                        selected_category_id = groceriesId,
                    },
                },
            }),
            session: session)));
        var seedCommit = await SendAsync(Post($"{ReviewsPath}/{seedReviewId}/commit", Json(CommitBody(tagged)), session: session));
        Assert.Equal(HttpStatusCode.Created, seedCommit.StatusCode);
        Assert.Equal(2L, await CountRowsAsync("transactions"));
        Assert.Equal(1L, await CountRowsAsync("statement_imports"));
        Assert.Equal(1L, await CountRowsAsync("import_commit_receipts"));
        Assert.Equal(1L, await CountRowsAsync("transaction_merchant_tags"));

        var live = await PrepareAsync(
            session,
            accountId,
            Encoding.UTF8.GetBytes(header + "2025/04/01,-30.00,0.00,Live merchant\n"),
            new DateOnly(2025, 4, 1),
            new DateOnly(2025, 4, 30));
        var liveReviewId = live.GetProperty("summary").GetProperty("id").GetGuid();
        string before = await CustomerFinanceSnapshotAsync(customerId, accountId);

        var file = ProductionPdfFixture.Build(4, asset: ProductionAssetVariant.DifferentBytes, balance: ProductionPdfFixture.PrivacyBalance);
        var inspect = await SendAsync(MultipartPost(
            InspectPath,
            file,
            Json(new { financial_account_id = accountId, source_kind = "standard_bank_pdf", }),
            session: session));
        Assert.Equal(HttpStatusCode.BadRequest, inspect.StatusCode);
        Assert.Equal("unsupported_layout", await ErrorKindAsync(inspect));
        string inspectText = await inspect.Content.ReadAsStringAsync();
        Assert.DoesNotContain(ProductionPdfFixture.PrivacyBalance, inspectText, StringComparison.Ordinal);
        Assert.DoesNotContain("\"summary\"", inspectText, StringComparison.Ordinal);

        var prepare = await SendAsync(MultipartPost(
            ReviewsPath,
            file,
            Json(new { financial_account_id = accountId, source_kind = "standard_bank_pdf", start_date = "2025-01-01", end_date = "2025-01-31", currency = "ZAR", confirm_zar = true, }),
            session: session));
        Assert.Equal(HttpStatusCode.BadRequest, prepare.StatusCode);
        Assert.Equal("unsupported_layout", await ErrorKindAsync(prepare));
        string prepareText = await prepare.Content.ReadAsStringAsync();
        Assert.DoesNotContain(ProductionPdfFixture.PrivacyBalance, prepareText, StringComparison.Ordinal);
        Assert.DoesNotContain("\"summary\"", prepareText, StringComparison.Ordinal);

        Assert.Equal(before, await CustomerFinanceSnapshotAsync(customerId, accountId));
        var liveRead = await SendAsync(Get($"{ReviewsPath}/{liveReviewId}", session: session));
        Assert.Equal(HttpStatusCode.OK, liveRead.StatusCode);
        Assert.Equal(Version(live), Version(await BodyAsync(liveRead)));
    }

    [Fact]
    public async Task PdfWithARasterCoverIsRejectedWithoutRecords()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        MinimalPdfBuilder pdf = new MinimalPdfBuilder();
        pdf.AddPage([new PdfText(40, 800, "Synthetic Bank"), new PdfText(40, 780, "Synthetic statement")], 1, 50, 50);
        var file = pdf.Build();
        var inspectOptions = Json(new { financial_account_id = accountId, source_kind = "standard_bank_pdf", });

        var inspect = await SendAsync(MultipartPost(InspectPath, file, inspectOptions, session: session));
        Assert.Equal(HttpStatusCode.BadRequest, inspect.StatusCode);
        Assert.Equal("text_pdf_required", await ErrorKindAsync(inspect));

        var prepareOptions = Json(new { financial_account_id = accountId, source_kind = "standard_bank_pdf", start_date = "2025-01-01", end_date = "2025-01-31", currency = "ZAR", confirm_zar = true, });
        var prepare = await SendAsync(MultipartPost(ReviewsPath, file, prepareOptions, session: session));
        Assert.Equal(HttpStatusCode.BadRequest, prepare.StatusCode);
        Assert.Equal("text_pdf_required", await ErrorKindAsync(prepare));

        Assert.Equal(0L, await CountRowsAsync("import_reviews"));
        Assert.Equal(0L, await CountRowsAsync("import_review_rows"));
        Assert.Equal(0L, await CountRowsAsync("statement_imports"));
        Assert.Equal(0L, await CountRowsAsync("transactions"));
        Assert.Equal(0L, await CountRowsAsync("import_commit_receipts"));
    }

    [Fact]
    public async Task PdfInvalidCandidateIsSkippedByDefault()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var review = await PrepareAsync(
            session,
            accountId,
            BuildPdfWithRecoverableInvalidRow(),
            new DateOnly(2025, 2, 1),
            new DateOnly(2025, 2, 28),
            sourceKind: "standard_bank_pdf");
        var summary = review.GetProperty("summary");
        var reviewId = summary.GetProperty("id").GetGuid();
        Assert.Equal(2, summary.GetProperty("total_rows").GetInt32());
        Assert.Equal(0, summary.GetProperty("invalid_unskipped_count").GetInt32());
        Assert.Equal(1, summary.GetProperty("skipped_count").GetInt32());
        var invalid = Assert.Single(Rows(review), row => row.GetProperty("validation_codes").GetArrayLength() > 0);
        Assert.True(invalid.GetProperty("skip").GetBoolean());

        var commit = await SendAsync(Post($"{ReviewsPath}/{reviewId}/commit", Json(CommitBody(review)), session: session));
        Assert.Equal(HttpStatusCode.Created, commit.StatusCode);
        Assert.Equal(1L, await CountRowsAsync("transactions"));
        Assert.Equal(1L, await CountRowsAsync("statement_imports"));
    }

    [Fact]
    public async Task PdfResponseDoesNotExposeBalances()
    {
        List<PdfText> texts = new List<PdfText>(StatementFixtureBuilder.HandAuthoredSmallPdfTexts())
        {
            new(100, 770, "Opening balance"),
            new(530, 770, "9,999.99"),
            new(100, 706, "Closing balance"),
            new(530, 706, "9,999.99"),
        };
        MinimalPdfBuilder pdf = new MinimalPdfBuilder();
        pdf.AddPage(texts);

        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var review = await PrepareAsync(
            session,
            accountId,
            pdf.Build(),
            new DateOnly(2025, 2, 1),
            new DateOnly(2025, 2, 28),
            sourceKind: "standard_bank_pdf");

        string reviewText = review.GetRawText();
        Assert.DoesNotContain("9,999.99", reviewText, StringComparison.Ordinal);
        Assert.DoesNotContain("\"balance\"", reviewText, StringComparison.Ordinal);
        Assert.Equal(3, review.GetProperty("summary").GetProperty("total_rows").GetInt32());
        Assert.Equal(0L, await CountRowsAsync("statement_imports"));
    }

    private static byte[] BuildPdfWithHeaderlessCanaryPage()
    {
        List<PdfText> second = new List<PdfText>
        {
            new(40, 780, "Statement period: 01 Jan 2025 to 31 Jan 2025"),
            new(40, 760, "BAD-DATE"),
            new(100, 760, "CanaryOmitted_7731"),
            new(300, 760, "-20.00"),
        };

        return StatementFixtureBuilder.BuildTwoPagePdf(StatementFixtureBuilder.HandAuthoredSmallPdfTexts(), second);
    }

    private static byte[] BuildPdfWithRecoverableInvalidRow()
    {
        List<PdfText> texts = new List<PdfText>
        {
            new(40, 800, "Date"),
            new(100, 800, "Description"),
            new(300, 800, "Payments"),
            new(400, 800, "Deposits"),
            new(470, 800, "Bank"),
            new(500, 800, "fees"),
            new(530, 800, "Balance"),
            new(40, 760, "01 Feb 2025"),
            new(100, 760, "Valid merchant"),
            new(300, 760, "10.00"),
            new(100, 742, "Invalid merchant"),
            new(300, 742, "20.00"),
        };
        MinimalPdfBuilder pdf = new MinimalPdfBuilder();
        pdf.AddPage(texts);

        return pdf.Build();
    }

    [Fact]
    public async Task PdfMetadataPreambleIsRejectedWithoutEffects()
    {
        await AssertPdfRejectionHasNoEffectsAsync("PRIVATE_ACCOUNT_7731", BuildPdfWithMetadataPreamble(), "unsupported_layout");
    }

    [Fact]
    public async Task PdfConflictingHeaderBalanceIsRejectedWithoutEffects()
    {
        await AssertPdfRejectionHasNoEffectsAsync("9,999.99", BuildPdfWithConflictingHeaderBalance(), "unsupported_layout");
    }

    [Fact]
    public async Task PdfNegativeXRowIsRejectedWithoutEffects()
    {
        await AssertPdfRejectionHasNoEffectsAsync("UNMAPPED_CANARY_4421", BuildPdfWithNegativeXRow(), "unsupported_layout");
    }

    [Fact]
    public async Task PdfNegativeXTotalIsRejectedWithoutEffects()
    {
        await AssertPdfRejectionHasNoEffectsAsync("UNMAPPED_CANARY_4421", BuildPdfWithNegativeXTotal(), "unsupported_layout");
    }

    [Fact]
    public async Task PdfZeroDayCandidateIsSkippedByDefault()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var review = await PrepareAsync(session, accountId, BuildPdfWithZeroDayRow(), new DateOnly(2025, 2, 1), new DateOnly(2025, 2, 28), sourceKind: "standard_bank_pdf");
        var summary = review.GetProperty("summary");
        var reviewId = summary.GetProperty("id").GetGuid();
        Assert.Equal(2, summary.GetProperty("total_rows").GetInt32());
        Assert.Equal(0, summary.GetProperty("invalid_unskipped_count").GetInt32());
        Assert.Equal(1, summary.GetProperty("skipped_count").GetInt32());
        var invalid = Assert.Single(Rows(review), row => row.GetProperty("validation_codes").GetArrayLength() > 0);
        Assert.True(invalid.GetProperty("skip").GetBoolean());

        var commit = await SendAsync(Post($"{ReviewsPath}/{reviewId}/commit", Json(CommitBody(review)), session: session));
        Assert.Equal(HttpStatusCode.Created, commit.StatusCode);
        Assert.Equal(1L, await CountRowsAsync("transactions"));
        Assert.Equal(1L, await CountRowsAsync("statement_imports"));
    }

    [Fact]
    public async Task PdfDisqualifiedTotalIsSkippedByDefault()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var review = await PrepareAsync(session, accountId, BuildPdfWithTotalBeforeSummary(), new DateOnly(2025, 2, 1), new DateOnly(2025, 2, 28), sourceKind: "standard_bank_pdf");
        var summary = review.GetProperty("summary");
        var reviewId = summary.GetProperty("id").GetGuid();
        Assert.Equal(4, summary.GetProperty("total_rows").GetInt32());
        Assert.Equal(0, summary.GetProperty("invalid_unskipped_count").GetInt32());
        Assert.Equal(1, summary.GetProperty("skipped_count").GetInt32());
        var invalid = Assert.Single(Rows(review), row => row.GetProperty("validation_codes").GetArrayLength() > 0);
        Assert.True(invalid.GetProperty("skip").GetBoolean());

        var commit = await SendAsync(Post($"{ReviewsPath}/{reviewId}/commit", Json(CommitBody(review)), session: session));
        Assert.Equal(HttpStatusCode.Created, commit.StatusCode);
        Assert.Equal(3L, await CountRowsAsync("transactions"));
        Assert.Equal(1L, await CountRowsAsync("statement_imports"));
    }

    private async Task AssertPdfRejectionHasNoEffectsAsync(string canary, byte[] file, string reason)
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var importVersion = await ScalarAsync($"SELECT import_version FROM financial_accounts WHERE id = '{accountId}'");
        var accountCount = await CountRowsAsync("financial_accounts");

        var inspectOptions = Json(new { financial_account_id = accountId, source_kind = "standard_bank_pdf", });
        var inspect = await SendAsync(MultipartPost(InspectPath, file, inspectOptions, session: session));
        Assert.Equal(HttpStatusCode.BadRequest, inspect.StatusCode);
        var inspectText = await inspect.Content.ReadAsStringAsync();
        Assert.Equal(reason, await ErrorKindAsync(inspect));
        Assert.DoesNotContain(canary, inspectText, StringComparison.Ordinal);
        Assert.DoesNotContain("\"preview\"", inspectText, StringComparison.Ordinal);
        Assert.DoesNotContain("\"summary\"", inspectText, StringComparison.Ordinal);
        Assert.Equal(importVersion, await ScalarAsync($"SELECT import_version FROM financial_accounts WHERE id = '{accountId}'"));
        Assert.Equal(accountCount, await CountRowsAsync("financial_accounts"));
        await AssertNoImportEffectsAsync();
        Assert.False(Factory.LogCapture.Contains(canary));

        var prepareOptions = Json(new { financial_account_id = accountId, source_kind = "standard_bank_pdf", start_date = "2025-02-01", end_date = "2025-02-28", currency = "ZAR", confirm_zar = true, });
        var prepare = await SendAsync(MultipartPost(ReviewsPath, file, prepareOptions, session: session));
        Assert.Equal(HttpStatusCode.BadRequest, prepare.StatusCode);
        var prepareText = await prepare.Content.ReadAsStringAsync();
        Assert.Equal(reason, await ErrorKindAsync(prepare));
        Assert.DoesNotContain(canary, prepareText, StringComparison.Ordinal);
        Assert.DoesNotContain("\"summary\"", prepareText, StringComparison.Ordinal);
        Assert.Equal(importVersion, await ScalarAsync($"SELECT import_version FROM financial_accounts WHERE id = '{accountId}'"));
        Assert.Equal(accountCount, await CountRowsAsync("financial_accounts"));
        await AssertNoImportEffectsAsync();
        Assert.False(Factory.LogCapture.Contains(canary));
    }

    [Fact]
    public async Task GroupDecisionRejectsRatherThanDiscardingCategoryIntent()
    {
        var (session, customerId) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var categoriesBody = await BodyAsync(await SendAsync(Get("/v1/finance/categories", session: session)));
        var groceriesId = categoriesBody.GetProperty("categories").EnumerateArray().First(item => item.GetProperty("display_name").GetString() == "Groceries").GetProperty("id").GetGuid();
        var csv = "one\ntwo\nthree\nfour\nfive\nsix\n" + "Date,Amount,Balance,Description\n" + "2025/01/02,-10.00,0.00,Identical coffee\n" + "2025/01/02,-10.00,0.00,Identical coffee\n";
        var review = await PrepareAsync(session, accountId, Encoding.UTF8.GetBytes(csv), new DateOnly(2025, 1, 1), new DateOnly(2025, 1, 31));
        var reviewId = review.GetProperty("summary").GetProperty("id").GetGuid();
        var row = Rows(review).First();

        var mixed = await SendAsync(Patch(
            $"{ReviewsPath}/{reviewId}",
            Json(new
            {
                expected_review_version = Version(review),
                decisions = new[]
                {
                    new
                    {
                        row_id = row.GetProperty("row_id").GetGuid(),
                        within_file_group = row.GetProperty("within_file_group").GetString(),
                        within_file_action = "keep_all",
                        selected_category_id = groceriesId,
                    },
                },
            }),
            session: session));
        Assert.Equal(HttpStatusCode.BadRequest, mixed.StatusCode);
        Assert.Equal("invalid_request", await ErrorKindAsync(mixed));
        var unchanged = await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{reviewId}", session: session)));
        Assert.Equal(Version(review), Version(unchanged));
        Assert.All(Rows(unchanged), current =>
        {
            Assert.Equal("pending", current.GetProperty("within_file_state").GetString());
            Assert.False(current.GetProperty("category_decided").GetBoolean());
        });
    }

    [Fact]
    public async Task ReviewPreselectsHistoryCategoryAndCommitRecordsProvenance()
    {
        var (session, customerId) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var categoriesBody = await BodyAsync(await SendAsync(Get("/v1/finance/categories", session: session)));
        var categoryList = categoriesBody.GetProperty("categories").EnumerateArray().ToArray();
        var groceriesId = categoryList.First(item => item.GetProperty("display_name").GetString() == "Groceries").GetProperty("id").GetGuid();
        var travelId = categoryList.First(item => item.GetProperty("display_name").GetString() == "Travel").GetProperty("id").GetGuid();
        var systemId = categoryList.First(item => item.GetProperty("is_system").GetBoolean()).GetProperty("id").GetGuid();
        var header = "one\ntwo\nthree\nfour\nfive\nsix\nDate,Amount,Balance,Description\n";

        var first = await PrepareAsync(
            session,
            accountId,
            Encoding.UTF8.GetBytes(header + "2025/01/02,-10.00,0.00,Synthetic merchant historical\n"),
            new DateOnly(2025, 1, 1),
            new DateOnly(2025, 1, 31));
        var firstCommit = await SendAsync(Post($"{ReviewsPath}/{first.GetProperty("summary").GetProperty("id").GetGuid()}/commit", Json(CommitBody(first)), session: session));
        Assert.Equal(HttpStatusCode.Created, firstCommit.StatusCode);

        var historicalId = Guid.Parse((await StringScalarAsync($"SELECT id::text FROM transactions WHERE customer_id = '{customerId}' AND description = 'Synthetic merchant historical'"))!);
        var categorize = await SendAsync(Patch(
            $"/v1/finance/transactions/{historicalId}",
            Json(new { expected_version = 1, changes = new { category_id = groceriesId } }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, categorize.StatusCode);
        Assert.True(bool.Parse((await StringScalarAsync($"SELECT category_confirmed::text FROM transactions WHERE id = '{historicalId}'"))!));

        var second = await PrepareAsync(
            session,
            accountId,
            Encoding.UTF8.GetBytes(header +
                "2025/02/01,-11.00,0.00,Synthetic merchant alpha\n" +
                "2025/02/02,-12.00,0.00,Synthetic merchant beta\n" +
                "2025/02/03,-13.00,0.00,Synthetic merchant gamma\n"),
            new DateOnly(2025, 2, 1),
            new DateOnly(2025, 2, 28));
        var secondSummary = second.GetProperty("summary");
        Assert.Equal(3, secondSummary.GetProperty("categorised_count").GetInt32());
        var secondRows = Rows(second);
        Assert.All(secondRows, row =>
        {
            Assert.Equal(groceriesId, row.GetProperty("suggested_category_id").GetGuid());
            Assert.Equal(groceriesId, row.GetProperty("selected_category_id").GetGuid());
            Assert.False(row.GetProperty("category_decided").GetBoolean());
            JsonElement evidence = row.GetProperty("suggested_category_evidence");
            Assert.Equal("history", evidence.GetProperty("kind").GetString());
            Assert.Equal(1, evidence.GetProperty("used_count").GetInt32());
            Assert.Equal(1, evidence.GetProperty("total_count").GetInt32());
        });

        var alpha = secondRows.Single(row => row.GetProperty("description").GetString() == "Synthetic merchant alpha");
        var beta = secondRows.Single(row => row.GetProperty("description").GetString() == "Synthetic merchant beta");
        var gamma = secondRows.Single(row => row.GetProperty("description").GetString() == "Synthetic merchant gamma");
        var patched = await SendAsync(Patch(
            $"{ReviewsPath}/{secondSummary.GetProperty("id").GetGuid()}",
            Json(new
            {
                expected_review_version = Version(second),
                decisions = new[]
                {
                    new { row_id = beta.GetProperty("row_id").GetGuid(), selected_category_id = (Guid?)travelId },
                    new { row_id = gamma.GetProperty("row_id").GetGuid(), selected_category_id = (Guid?)null },
                },
            }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, patched.StatusCode);
        var patchedBody = await BodyAsync(patched);
        Assert.Equal(2, patchedBody.GetProperty("categorised_count").GetInt32());

        var decidedAlpha = await BodyAsync(await SendAsync(Patch(
            $"{ReviewsPath}/{secondSummary.GetProperty("id").GetGuid()}",
            Json(new
            {
                expected_review_version = Version(patchedBody),
                decisions = new[] { new { row_id = alpha.GetProperty("row_id").GetGuid(), selected_category_id = (Guid?)travelId } },
            }),
            session: session)));
        Assert.Equal(2, decidedAlpha.GetProperty("categorised_count").GetInt32());

        var resetAlpha = await BodyAsync(await SendAsync(Patch(
            $"{ReviewsPath}/{secondSummary.GetProperty("id").GetGuid()}",
            Json(new
            {
                expected_review_version = Version(decidedAlpha),
                decisions = new[] { new { row_id = alpha.GetProperty("row_id").GetGuid(), reset_category_to_suggestion = true } },
            }),
            session: session)));
        Assert.Equal(2, resetAlpha.GetProperty("categorised_count").GetInt32());

        var unavailable = await SendAsync(Patch(
            $"{ReviewsPath}/{secondSummary.GetProperty("id").GetGuid()}",
            Json(new
            {
                expected_review_version = Version(resetAlpha),
                decisions = new[] { new { row_id = alpha.GetProperty("row_id").GetGuid(), selected_category_id = systemId } },
            }),
            session: session));
        Assert.Equal(HttpStatusCode.Conflict, unavailable.StatusCode);
        Assert.Equal("category_unavailable", await ErrorKindAsync(unavailable));

        var foreign = await SendAsync(Patch(
            $"{ReviewsPath}/{secondSummary.GetProperty("id").GetGuid()}",
            Json(new
            {
                expected_review_version = Version(resetAlpha),
                decisions = new[] { new { row_id = alpha.GetProperty("row_id").GetGuid(), selected_category_id = Guid.NewGuid() } },
            }),
            session: session));
        Assert.Equal(HttpStatusCode.Conflict, foreign.StatusCode);
        Assert.Equal("category_unavailable", await ErrorKindAsync(foreign));

        var refreshedSummary = await BodyAsync(await SendAsync(Post(
            $"{ReviewsPath}/{secondSummary.GetProperty("id").GetGuid()}/refresh",
            Json(new { expected_review_version = Version(resetAlpha) }),
            session: session)));
        Assert.Equal(2, refreshedSummary.GetProperty("categorised_count").GetInt32());
        var refreshed = await BodyAsync(await SendAsync(Get(
            $"{ReviewsPath}/{secondSummary.GetProperty("id").GetGuid()}",
            session: session)));
        var refreshedRows = Rows(refreshed);
        var refreshedAlpha = refreshedRows.Single(row => row.GetProperty("description").GetString() == "Synthetic merchant alpha");
        var refreshedBeta = refreshedRows.Single(row => row.GetProperty("description").GetString() == "Synthetic merchant beta");
        var refreshedGamma = refreshedRows.Single(row => row.GetProperty("description").GetString() == "Synthetic merchant gamma");
        Assert.Equal(groceriesId, refreshedAlpha.GetProperty("selected_category_id").GetGuid());
        Assert.False(refreshedAlpha.GetProperty("category_decided").GetBoolean());
        Assert.Equal(travelId, refreshedBeta.GetProperty("selected_category_id").GetGuid());
        Assert.True(refreshedBeta.GetProperty("category_decided").GetBoolean());
        Assert.True(refreshedGamma.GetProperty("selected_category_id").ValueKind == JsonValueKind.Null);
        Assert.True(refreshedGamma.GetProperty("category_decided").GetBoolean());

        var commit = await SendAsync(Post($"{ReviewsPath}/{secondSummary.GetProperty("id").GetGuid()}/commit", Json(CommitBody(refreshed)), session: session));
        Assert.Equal(HttpStatusCode.Created, commit.StatusCode);

        Assert.Equal(groceriesId, Guid.Parse((await StringScalarAsync($"SELECT category_id::text FROM transactions WHERE description = 'Synthetic merchant alpha'"))!));
        Assert.False(bool.Parse((await StringScalarAsync($"SELECT category_confirmed::text FROM transactions WHERE description = 'Synthetic merchant alpha'"))!));
        Assert.Equal(travelId, Guid.Parse((await StringScalarAsync($"SELECT category_id::text FROM transactions WHERE description = 'Synthetic merchant beta'"))!));
        Assert.True(bool.Parse((await StringScalarAsync($"SELECT category_confirmed::text FROM transactions WHERE description = 'Synthetic merchant beta'"))!));
        Assert.Equal(systemId, Guid.Parse((await StringScalarAsync($"SELECT category_id::text FROM transactions WHERE description = 'Synthetic merchant gamma'"))!));
        Assert.True(bool.Parse((await StringScalarAsync($"SELECT category_confirmed::text FROM transactions WHERE description = 'Synthetic merchant gamma'"))!));
    }

    [Fact]
    public async Task ReviewCategorySuggestionUsesSimilarConfirmedMerchantHistory()
    {
        var (session, customerId) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var categoriesBody = await BodyAsync(await SendAsync(Get("/v1/finance/categories", session: session)));
        Guid groceriesId = categoriesBody.GetProperty("categories").EnumerateArray()
            .First(item => item.GetProperty("display_name").GetString() == "Groceries")
            .GetProperty("id").GetGuid();
        var header = "one\ntwo\nthree\nfour\nfive\nsix\nDate,Amount,Balance,Description\n";

        Guid statementId = Guid.NewGuid();
        await ExecuteSqlAsync($"""
            INSERT INTO statement_imports (
                id, customer_id, financial_account_id, source_type, statement_label,
                statement_fingerprint, start_date, end_date, created_at, updated_at)
            VALUES (
                '{statementId}', '{customerId}', '{accountId}', 'csv', 'History',
                'similar-history-fingerprint', DATE '2024-01-01', DATE '2024-01-31', NOW(), NOW());
            INSERT INTO transactions (
                id, customer_id, financial_account_id, statement_import_id, transaction_date,
                description, normalized_description, amount, category_id, category_confirmed,
                source_type, source_row_number, identity_key, occurrence_index, created_at, updated_at)
            VALUES
                ('{Guid.NewGuid()}', '{customerId}', '{accountId}', '{statementId}', DATE '2024-01-05',
                 'WOOLWORTHS 410586*6466 22 AUG', 'woolworths 410586*6466 22 aug', -10.00, '{groceriesId}', TRUE,
                 'csv', 1, 'similar-history-woolworths', 1, NOW(), NOW()),
                ('{Guid.NewGuid()}', '{customerId}', '{accountId}', '{statementId}', DATE '2024-01-06',
                 'SUPERSPAR MENLYN MA', 'superspar menlyn ma', -12.00, '{groceriesId}', TRUE,
                 'csv', 2, 'similar-history-spar', 1, NOW(), NOW());
            """);

        var review = await PrepareAsync(
            session,
            accountId,
            Encoding.UTF8.GetBytes(header +
                "2025/02/01,-11.00,0.00,WOOLWORTHS FOOD MENLYN\n" +
                "2025/02/02,-13.00,0.00,SPAR DELY ROAD\n"),
            new DateOnly(2025, 2, 1),
            new DateOnly(2025, 2, 28));

        var reviewRows = Rows(review);
        Assert.Equal(2, reviewRows.Length);
        Assert.All(reviewRows, row =>
        {
            Assert.Equal(groceriesId, row.GetProperty("suggested_category_id").GetGuid());
            Assert.Equal(groceriesId, row.GetProperty("selected_category_id").GetGuid());
            Assert.False(row.GetProperty("category_decided").GetBoolean());
            JsonElement evidence = row.GetProperty("suggested_category_evidence");
            Assert.Equal("history", evidence.GetProperty("kind").GetString());
            Assert.Equal(1, evidence.GetProperty("used_count").GetInt32());
            Assert.Equal(1, evidence.GetProperty("total_count").GetInt32());
        });
        Assert.Equal(2, review.GetProperty("summary").GetProperty("categorised_count").GetInt32());
    }

    [Fact]
    public async Task UnconfirmedCategoryHistoryDoesNotFeedSuggestionsUntilConfirmed()
    {
        var (session, customerId) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var categoriesBody = await BodyAsync(await SendAsync(Get("/v1/finance/categories", session: session)));
        var groceriesId = categoriesBody.GetProperty("categories").EnumerateArray().First(item => item.GetProperty("display_name").GetString() == "Groceries").GetProperty("id").GetGuid();
        var header = "one\ntwo\nthree\nfour\nfive\nsix\nDate,Amount,Balance,Description\n";

        Guid statementId = Guid.NewGuid();
        Guid historicalId = Guid.NewGuid();
        await ExecuteSqlAsync($"""
            INSERT INTO statement_imports (
                id, customer_id, financial_account_id, source_type, statement_label,
                statement_fingerprint, start_date, end_date, created_at, updated_at)
            VALUES (
                '{statementId}', '{customerId}', '{accountId}', 'csv', 'History',
                'history-fingerprint', DATE '2024-01-01', DATE '2024-01-31', NOW(), NOW());
            INSERT INTO transactions (
                id, customer_id, financial_account_id, statement_import_id, transaction_date,
                description, normalized_description, amount, category_id, category_confirmed,
                source_type, source_row_number, identity_key, occurrence_index, created_at, updated_at)
            VALUES (
                '{historicalId}', '{customerId}', '{accountId}', '{statementId}', DATE '2024-01-05',
                'Unconfirmed merchant seed', 'unconfirmed merchant seed', -10.00, '{groceriesId}', FALSE,
                'csv', 1, 'unconfirmed-history', 1, NOW(), NOW());
            """);

        var first = await PrepareAsync(
            session,
            accountId,
            Encoding.UTF8.GetBytes(header + "2025/03/01,-11.00,0.00,Unconfirmed merchant later\n"),
            new DateOnly(2025, 3, 1),
            new DateOnly(2025, 3, 31));
        var firstRow = Rows(first).Single();
        Assert.True(firstRow.GetProperty("suggested_category_id").ValueKind == JsonValueKind.Null);
        Assert.True(firstRow.GetProperty("selected_category_id").ValueKind == JsonValueKind.Null);
        Assert.False(firstRow.GetProperty("category_decided").GetBoolean());
        Assert.Equal(0, first.GetProperty("summary").GetProperty("categorised_count").GetInt32());

        var unconfirmedDetail = await BodyAsync(await SendAsync(Get($"/v1/finance/transactions/{historicalId}", session: session)));
        Assert.True(unconfirmedDetail.GetProperty("suggested_category").ValueKind == JsonValueKind.Null);

        var abandon = await SendAsync(Post(
            $"{ReviewsPath}/{first.GetProperty("summary").GetProperty("id").GetGuid()}/abandon",
            Json(new { expected_review_version = Version(first) }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, abandon.StatusCode);

        var confirmHistorical = await SendAsync(Patch(
            $"/v1/finance/transactions/{historicalId}",
            Json(new { expected_version = 1, changes = new { confirm_category = true } }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, confirmHistorical.StatusCode);
        var confirmedDetail = await BodyAsync(await SendAsync(Get($"/v1/finance/transactions/{historicalId}", session: session)));
        Assert.Equal(groceriesId, confirmedDetail.GetProperty("suggested_category").GetProperty("id").GetGuid());

        var second = await PrepareAsync(
            session,
            accountId,
            Encoding.UTF8.GetBytes(header + "2025/04/01,-12.00,0.00,Unconfirmed merchant newest\n"),
            new DateOnly(2025, 4, 1),
            new DateOnly(2025, 4, 30));
        var secondRow = Rows(second).Single();
        Assert.Equal(groceriesId, secondRow.GetProperty("suggested_category_id").GetGuid());
        Assert.Equal(groceriesId, secondRow.GetProperty("selected_category_id").GetGuid());
        Assert.False(secondRow.GetProperty("category_decided").GetBoolean());
        Assert.Equal(1, second.GetProperty("summary").GetProperty("categorised_count").GetInt32());
    }

    [Fact]
    public async Task RefreshPersistsChangedCategoryEvidenceAcrossReadsAndCommit()
    {
        var (session, customerId) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var categoriesBody = await BodyAsync(await SendAsync(Get("/v1/finance/categories", session: session)));
        var groceriesId = categoriesBody.GetProperty("categories").EnumerateArray().First(item => item.GetProperty("display_name").GetString() == "Groceries").GetProperty("id").GetGuid();
        var header = "one\ntwo\nthree\nfour\nfive\nsix\nDate,Amount,Balance,Description\n";

        var review = await PrepareAsync(
            session,
            accountId,
            Encoding.UTF8.GetBytes(header +
                "2025/02/01,-11.00,0.00,Synthetic merchant alpha\n" +
                "2025/02/02,-12.00,0.00,Synthetic merchant beta\n"),
            new DateOnly(2025, 2, 1),
            new DateOnly(2025, 2, 28));
        var reviewId = review.GetProperty("summary").GetProperty("id").GetGuid();
        Assert.All(Rows(review), row => Assert.True(row.GetProperty("suggested_category_id").ValueKind == JsonValueKind.Null));

        Guid statementId = Guid.NewGuid();
        Guid historicalId = Guid.NewGuid();
        await ExecuteSqlAsync($"""
            INSERT INTO statement_imports (
                id, customer_id, financial_account_id, source_type, statement_label,
                statement_fingerprint, start_date, end_date, created_at, updated_at)
            VALUES (
                '{statementId}', '{customerId}', '{accountId}', 'csv', 'History',
                'refresh-history-fingerprint', DATE '2024-01-01', DATE '2024-01-31', NOW(), NOW());
            INSERT INTO transactions (
                id, customer_id, financial_account_id, statement_import_id, transaction_date,
                description, normalized_description, amount, category_id, category_confirmed,
                source_type, source_row_number, identity_key, occurrence_index, created_at, updated_at)
            VALUES (
                '{historicalId}', '{customerId}', '{accountId}', '{statementId}', DATE '2024-01-05',
                'Synthetic merchant historical', 'synthetic merchant historical', -10.00, '{groceriesId}', TRUE,
                'csv', 1, 'refresh-history', 1, NOW(), NOW());
            """);

        var beta = Rows(review).Single(row => row.GetProperty("description").GetString() == "Synthetic merchant beta");
        var patched = await BodyAsync(await SendAsync(Patch(
            $"{ReviewsPath}/{reviewId}",
            Json(new
            {
                expected_review_version = Version(review),
                decisions = new[] { new { row_id = beta.GetProperty("row_id").GetGuid(), skip = true } },
            }),
            session: session)));
        Assert.Equal(0, patched.GetProperty("categorised_count").GetInt32());

        var afterPatch = await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{reviewId}", session: session)));
        Assert.All(Rows(afterPatch), row =>
        {
            Assert.Equal(groceriesId, row.GetProperty("suggested_category_id").GetGuid());
            Assert.True(row.GetProperty("selected_category_id").ValueKind == JsonValueKind.Null);
            Assert.False(row.GetProperty("category_decided").GetBoolean());
        });

        var populated = await BodyAsync(await SendAsync(Post(
            $"{ReviewsPath}/{reviewId}/refresh",
            Json(new { expected_review_version = Version(afterPatch) }),
            session: session)));
        Assert.Equal(1, populated.GetProperty("categorised_count").GetInt32());
        var afterPopulate = await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{reviewId}", session: session)));
        Assert.All(Rows(afterPopulate), row =>
        {
            Assert.Equal(groceriesId, row.GetProperty("selected_category_id").GetGuid());
            Assert.False(row.GetProperty("category_decided").GetBoolean());
        });

        await ExecuteSqlAsync($"UPDATE transactions SET category_confirmed = FALSE WHERE id = '{historicalId}'");
        var removed = await BodyAsync(await SendAsync(Post(
            $"{ReviewsPath}/{reviewId}/refresh",
            Json(new { expected_review_version = Version(afterPopulate) }),
            session: session)));
        Assert.Equal(0, removed.GetProperty("categorised_count").GetInt32());
        var afterRemove = await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{reviewId}", session: session)));
        Assert.All(Rows(afterRemove), row =>
        {
            Assert.True(row.GetProperty("selected_category_id").ValueKind == JsonValueKind.Null);
            Assert.False(row.GetProperty("category_decided").GetBoolean());
        });

        await ExecuteSqlAsync($"UPDATE transactions SET category_confirmed = TRUE WHERE id = '{historicalId}'");
        var restored = await BodyAsync(await SendAsync(Post(
            $"{ReviewsPath}/{reviewId}/refresh",
            Json(new { expected_review_version = Version(afterRemove) }),
            session: session)));
        Assert.Equal(1, restored.GetProperty("categorised_count").GetInt32());
        var finalReview = await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{reviewId}", session: session)));
        Assert.All(Rows(finalReview), row =>
        {
            Assert.Equal(groceriesId, row.GetProperty("selected_category_id").GetGuid());
            Assert.False(row.GetProperty("category_decided").GetBoolean());
        });

        var commit = await SendAsync(Post($"{ReviewsPath}/{reviewId}/commit", Json(CommitBody(finalReview)), session: session));
        Assert.Equal(HttpStatusCode.Created, commit.StatusCode);
        Assert.Equal(groceriesId, Guid.Parse((await StringScalarAsync("SELECT category_id::text FROM transactions WHERE description = 'Synthetic merchant alpha'"))!));
        Assert.False(bool.Parse((await StringScalarAsync("SELECT category_confirmed::text FROM transactions WHERE description = 'Synthetic merchant alpha'"))!));
        Assert.Equal(0L, await ScalarAsync("SELECT COUNT(*) FROM transactions WHERE description = 'Synthetic merchant beta'"));
    }

    [Fact]
    public async Task CommitRejectsArchivedSelectedCategoryAtomically()
    {
        var (session, customerId) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var categoriesBody = await BodyAsync(await SendAsync(Get("/v1/finance/categories", session: session)));
        var categoryList = categoriesBody.GetProperty("categories").EnumerateArray().ToArray();
        var groceriesId = categoryList.First(item => item.GetProperty("display_name").GetString() == "Groceries").GetProperty("id").GetGuid();
        var travelId = categoryList.First(item => item.GetProperty("display_name").GetString() == "Travel").GetProperty("id").GetGuid();
        var header = "one\ntwo\nthree\nfour\nfive\nsix\nDate,Amount,Balance,Description\n";

        Guid statementId = Guid.NewGuid();
        await ExecuteSqlAsync($"""
            INSERT INTO statement_imports (
                id, customer_id, financial_account_id, source_type, statement_label,
                statement_fingerprint, start_date, end_date, created_at, updated_at)
            VALUES (
                '{statementId}', '{customerId}', '{accountId}', 'csv', 'History',
                'archive-history-fingerprint', DATE '2024-01-01', DATE '2024-01-31', NOW(), NOW());
            INSERT INTO transactions (
                id, customer_id, financial_account_id, statement_import_id, transaction_date,
                description, normalized_description, amount, category_id, category_confirmed,
                source_type, source_row_number, identity_key, occurrence_index, created_at, updated_at)
            VALUES (
                '{Guid.NewGuid()}', '{customerId}', '{accountId}', '{statementId}', DATE '2024-01-05',
                'Category history merchant', 'category history merchant', -10.00, '{groceriesId}', TRUE,
                'csv', 1, 'archive-history', 1, NOW(), NOW());
            """);

        var review = await PrepareAsync(
            session,
            accountId,
            Encoding.UTF8.GetBytes(header + "2025/02/01,-11.00,0.00,Category history alpha\n"),
            new DateOnly(2025, 2, 1),
            new DateOnly(2025, 2, 28));
        var reviewId = review.GetProperty("summary").GetProperty("id").GetGuid();
        var row = Rows(review).Single();
        Assert.Equal(groceriesId, row.GetProperty("selected_category_id").GetGuid());

        var patched = await BodyAsync(await SendAsync(Patch(
            $"{ReviewsPath}/{reviewId}",
            Json(new
            {
                expected_review_version = Version(review),
                decisions = new[] { new { row_id = row.GetProperty("row_id").GetGuid(), selected_category_id = travelId } },
            }),
            session: session)));
        var archive = await SendAsync(Post($"/v1/finance/categories/{travelId}/archive", Json(new { }), session: session));
        Assert.Equal(HttpStatusCode.OK, archive.StatusCode);

        var commit = await SendAsync(Post($"{ReviewsPath}/{reviewId}/commit", Json(CommitBody(patched)), session: session));
        Assert.Equal(HttpStatusCode.Conflict, commit.StatusCode);
        Assert.Equal("category_unavailable", await ErrorKindAsync(commit));
        Assert.Equal(1L, await ScalarAsync($"SELECT COUNT(*) FROM transactions WHERE customer_id = '{customerId}'"));
        Assert.Equal(1L, await ScalarAsync($"SELECT COUNT(*) FROM statement_imports WHERE customer_id = '{customerId}'"));
        Assert.Equal(1L, await ScalarAsync($"SELECT COUNT(*) FROM import_reviews WHERE customer_id = '{customerId}' AND id = '{reviewId}'"));
    }

    private async Task<string> CustomerFinanceSnapshotAsync(Guid customerId, Guid accountId)
    {
        string transactions = (await StringScalarAsync($"""
            SELECT COALESCE(md5(string_agg(row_to_json(t)::text, '|' ORDER BY t.id)), 'empty')
            FROM transactions t WHERE t.customer_id = '{customerId}'
            """))!;
        string imports = (await StringScalarAsync($"""
            SELECT COALESCE(md5(string_agg(row_to_json(t)::text, '|' ORDER BY t.id)), 'empty')
            FROM statement_imports t WHERE t.customer_id = '{customerId}'
            """))!;
        string receipts = (await StringScalarAsync($"""
            SELECT COALESCE(md5(string_agg(row_to_json(t)::text, '|' ORDER BY t.id)), 'empty')
            FROM import_commit_receipts t WHERE t.customer_id = '{customerId}'
            """))!;
        string tagLinks = (await StringScalarAsync($"""
            SELECT COALESCE(md5(string_agg(row_to_json(t)::text, '|' ORDER BY t.transaction_id, t.merchant_tag_id)), 'empty')
            FROM transaction_merchant_tags t WHERE t.customer_id = '{customerId}'
            """))!;
        string reviews = (await StringScalarAsync($"""
            SELECT COALESCE(md5(string_agg(row_to_json(t)::text, '|' ORDER BY t.id)), 'empty')
            FROM import_reviews t WHERE t.customer_id = '{customerId}'
            """))!;
        string reviewRows = (await StringScalarAsync($"""
            SELECT COALESCE(md5(string_agg(row_to_json(t)::text, '|' ORDER BY t.row_id)), 'empty')
            FROM import_review_rows t WHERE t.customer_id = '{customerId}'
            """))!;
        string account = (await StringScalarAsync($"""
            SELECT md5(row_to_json(t)::text) FROM financial_accounts t WHERE t.id = '{accountId}'
            """))!;
        string categories = (await StringScalarAsync("""
            SELECT COALESCE(md5(string_agg(row_to_json(t)::text, '|' ORDER BY t.id)), 'empty')
            FROM categories t
            """))!;

        return string.Join("|", transactions, imports, receipts, tagLinks, reviews, reviewRows, account, categories);
    }

    private async Task AssertNoImportEffectsAsync()
    {
        Assert.Equal(0L, await CountRowsAsync("import_reviews"));
        Assert.Equal(0L, await CountRowsAsync("import_review_rows"));
        Assert.Equal(0L, await CountRowsAsync("statement_imports"));
        Assert.Equal(0L, await CountRowsAsync("transactions"));
        Assert.Equal(0L, await CountRowsAsync("import_commit_receipts"));
    }

    private static List<PdfText> PdfHeader() =>
    [
        new(40, 800, "Date"),
        new(100, 800, "Description"),
        new(300, 800, "Payments"),
        new(400, 800, "Deposits"),
        new(470, 800, "Bank"),
        new(500, 800, "fees"),
        new(530, 800, "Balance"),
    ];

    private static List<PdfText> PdfHeaderAt(double y, params double[] xs)
    {
        var labels = new[]
        {
            "Date", "Description", "Payments", "Deposits", "Bank", "fees", "Balance",
        };
        Assert.Equal(labels.Length, xs.Length);

        return labels.Select((label, index) => new PdfText(xs[index], y, label)).ToList();
    }

    private static void AddPdfPaymentRow(List<PdfText> texts,
                                         double y,
                                         string date,
                                         string description,
                                         string payment) =>
        texts.AddRange(
        [
            new PdfText(40, y, date),
            new PdfText(100, y, description),
            new PdfText(300, y, payment),
        ]);

    private static byte[] BuildPdfWithMetadataPreamble()
    {
        List<PdfText> texts = new List<PdfText>
        {
            new(40, 840, "Synthetic Bank"),
            new(40, 820, "Account: PRIVATE_ACCOUNT_7731"),
        };
        texts.AddRange(PdfHeader());
        AddPdfPaymentRow(texts, 760, "01 Feb 2025", "Valid row", "10.00");
        MinimalPdfBuilder pdf = new MinimalPdfBuilder();
        pdf.AddPage(texts);

        return pdf.Build();
    }

    private static byte[] BuildPdfWithConflictingHeaderBalance()
    {
        MinimalPdfBuilder pdf = new MinimalPdfBuilder();
        List<PdfText> first = new List<PdfText>(PdfHeader());
        AddPdfPaymentRow(first, 760, "01 Feb 2025", "First row", "10.00");
        pdf.AddPage(first);

        List<PdfText> middle = new List<PdfText>(PdfHeader());
        AddPdfPaymentRow(middle, 760, "02 Feb 2025", "Middle row", "20.00");
        middle.AddRange(PdfHeaderAt(700, 40, 100, 220, 300, 400, 430, 500));
        middle.AddRange([new PdfText(40, 680, "03 Feb 2025"), new PdfText(100, 680, "Balance only"), new PdfText(500, 680, "9,999.99"),]);
        pdf.AddPage(middle);

        List<PdfText> last = new List<PdfText>(PdfHeader());
        AddPdfPaymentRow(last, 760, "04 Feb 2025", "Last row", "40.00");
        pdf.AddPage(last);

        return pdf.Build();
    }

    private static byte[] BuildPdfWithNegativeXRow()
    {
        MinimalPdfBuilder pdf = new MinimalPdfBuilder();
        List<PdfText> first = new List<PdfText>(PdfHeader());
        AddPdfPaymentRow(first, 760, "01 Feb 2025", "First row", "10.00");
        pdf.AddPage(first);

        List<PdfText> last = new List<PdfText>(PdfHeader());
        AddPdfPaymentRow(last, 760, "02 Feb 2025", "Last row", "20.00");
        last.Add(new PdfText(-95, 760, "UNMAPPED_CANARY_4421"));
        pdf.AddPage(last);

        return pdf.Build();
    }

    private static byte[] BuildPdfWithNegativeXTotal()
    {
        MinimalPdfBuilder pdf = new MinimalPdfBuilder();
        List<PdfText> first = new List<PdfText>(PdfHeader());
        AddPdfPaymentRow(first, 760, "01 Feb 2025", "First row", "10.00");
        pdf.AddPage(first);

        List<PdfText> last = new List<PdfText>(StatementFixtureBuilder.HandAuthoredSmallPdfTexts())
        {
            new(100, 706, "Total payments"),
            new(300, 706, "1,234.56"),
            new(-95, 706, "UNMAPPED_CANARY_4421"),
        };
        pdf.AddPage(last);

        return pdf.Build();
    }

    private static byte[] BuildPdfWithZeroDayRow()
    {
        List<PdfText> texts = new List<PdfText>(PdfHeader());
        AddPdfPaymentRow(texts, 760, "01 Feb 2025", "Valid row", "10.00");
        AddPdfPaymentRow(texts, 742, "00 Feb 2025", "Zero day", "20.00");
        MinimalPdfBuilder pdf = new MinimalPdfBuilder();
        pdf.AddPage(texts);

        return pdf.Build();
    }

    private static byte[] BuildPdfWithTotalBeforeSummary()
    {
        MinimalPdfBuilder pdf = new MinimalPdfBuilder();
        List<PdfText> first = new List<PdfText>(StatementFixtureBuilder.HandAuthoredSmallPdfTexts())
        {
            new(100, 706, "Total payments"),
            new(300, 706, "1,234.56"),
        };
        pdf.AddPage(first);
        pdf.AddPage([new PdfText(40, 780, "Summary")]);

        return pdf.Build();
    }

    [Fact]
    public async Task PdfLegacyFixtureCreatesAReview()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var fixture = StatementFixtureBuilder.BuildStandardBankPdf(4, 49, 66);
        var review = await PrepareAsync(session, accountId, fixture.Bytes, new DateOnly(2025, 1, 1), new DateOnly(2025, 1, 31), sourceKind: "standard_bank_pdf");
        var summary = review.GetProperty("summary");
        Assert.Equal(49, summary.GetProperty("total_rows").GetInt32());
        Assert.Equal(42, summary.GetProperty("imported_count").GetInt32());
        Assert.Equal(0, summary.GetProperty("invalid_unskipped_count").GetInt32());
        Assert.Equal(7, summary.GetProperty("skipped_count").GetInt32());
        Assert.Equal(0, summary.GetProperty("suppressed_count").GetInt32());
    }

    [Fact]
    public async Task PdfProductionFixtureCreatesAReviewAndCommits()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var file = ProductionPdfFixture.Build(4);
        var inspect = await InspectAsync(session, accountId, file, "standard_bank_pdf");
        Assert.Equal("standard_bank_pdf", inspect.GetProperty("detected_source_kind").GetString());
        Assert.Equal(20, inspect.GetProperty("preview").GetArrayLength());
        Assert.True(inspect.GetProperty("preview_truncated").GetBoolean());
        Assert.True(inspect.GetProperty("can_prepare").GetBoolean());

        var review = await PrepareAsync(session, accountId, file, new DateOnly(2025, 1, 1), new DateOnly(2025, 1, 31), sourceKind: "standard_bank_pdf");
        var summary = review.GetProperty("summary");
        var reviewId = summary.GetProperty("id").GetGuid();
        Assert.Equal(49, summary.GetProperty("total_rows").GetInt32());
        Assert.Equal(49, summary.GetProperty("imported_count").GetInt32());

        var commit = await SendAsync(Post($"{ReviewsPath}/{reviewId}/commit", Json(CommitBody(review)), session: session));
        Assert.Equal(HttpStatusCode.Created, commit.StatusCode);
        Assert.Equal(49L, await CountRowsAsync("transactions"));
        Assert.Equal(1L, await CountRowsAsync("statement_imports"));
    }

    [Fact]
    public async Task PdfReviewAppliesCategoryDefaultsChangesClearsAndProvenance()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var categoriesBody = await BodyAsync(await SendAsync(Get("/v1/finance/categories", session: session)));
        var categoryList = categoriesBody.GetProperty("categories").EnumerateArray().ToArray();
        var groceriesId = categoryList.First(item => item.GetProperty("display_name").GetString() == "Groceries").GetProperty("id").GetGuid();
        var travelId = categoryList.First(item => item.GetProperty("display_name").GetString() == "Travel").GetProperty("id").GetGuid();
        var systemId = categoryList.First(item => item.GetProperty("is_system").GetBoolean()).GetProperty("id").GetGuid();
        var review = await PrepareAsync(session, accountId, ProductionPdfFixture.Build(4), new DateOnly(2025, 1, 1), new DateOnly(2025, 1, 31), sourceKind: "standard_bank_pdf");
        var summary = review.GetProperty("summary");
        var reviewId = summary.GetProperty("id").GetGuid();
        Assert.Equal(0, summary.GetProperty("categorised_count").GetInt32());
        var initialRows = Rows(review);
        Assert.All(initialRows, row =>
        {
            Assert.Equal(JsonValueKind.Null, row.GetProperty("selected_category_id").ValueKind);
            Assert.False(row.GetProperty("category_decided").GetBoolean());
        });

        var alpha = initialRows.Single(row => row.GetProperty("description").GetString() == "Synthetic row 1");
        var beta = initialRows.Single(row => row.GetProperty("description").GetString() == "Synthetic row 2");
        var patched = await BodyAsync(await SendAsync(Patch(
            $"{ReviewsPath}/{reviewId}",
            Json(new
            {
                expected_review_version = Version(review),
                decisions = new[]
                {
                    new { row_id = alpha.GetProperty("row_id").GetGuid(), selected_category_id = (Guid?)groceriesId },
                    new { row_id = beta.GetProperty("row_id").GetGuid(), selected_category_id = (Guid?)travelId },
                },
            }),
            session: session)));
        Assert.Equal(2, patched.GetProperty("categorised_count").GetInt32());

        var cleared = await BodyAsync(await SendAsync(Patch(
            $"{ReviewsPath}/{reviewId}",
            Json(new
            {
                expected_review_version = Version(patched),
                decisions = new[] { new { row_id = beta.GetProperty("row_id").GetGuid(), selected_category_id = (Guid?)null } },
            }),
            session: session)));
        Assert.Equal(1, cleared.GetProperty("categorised_count").GetInt32());

        var current = await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{reviewId}", session: session)));
        var currentRows = Rows(current);
        var currentAlpha = currentRows.Single(row => row.GetProperty("description").GetString() == "Synthetic row 1");
        var currentBeta = currentRows.Single(row => row.GetProperty("description").GetString() == "Synthetic row 2");
        var currentGamma = currentRows.Single(row => row.GetProperty("description").GetString() == "Synthetic row 3");
        Assert.Equal(groceriesId, currentAlpha.GetProperty("selected_category_id").GetGuid());
        Assert.True(currentAlpha.GetProperty("category_decided").GetBoolean());
        Assert.Equal(JsonValueKind.Null, currentBeta.GetProperty("selected_category_id").ValueKind);
        Assert.True(currentBeta.GetProperty("category_decided").GetBoolean());
        Assert.False(currentGamma.GetProperty("category_decided").GetBoolean());

        var unavailable = await SendAsync(Patch(
            $"{ReviewsPath}/{reviewId}",
            Json(new
            {
                expected_review_version = Version(current),
                decisions = new[] { new { row_id = currentAlpha.GetProperty("row_id").GetGuid(), selected_category_id = (Guid?)systemId } },
            }),
            session: session));
        Assert.Equal(HttpStatusCode.Conflict, unavailable.StatusCode);
        Assert.Equal("category_unavailable", await ErrorKindAsync(unavailable));

        var commit = await SendAsync(Post($"{ReviewsPath}/{reviewId}/commit", Json(CommitBody(current)), session: session));
        Assert.Equal(HttpStatusCode.Created, commit.StatusCode);
        Assert.Equal(groceriesId, Guid.Parse((await StringScalarAsync($"SELECT category_id::text FROM transactions WHERE description = 'Synthetic row 1'"))!));
        Assert.True(bool.Parse((await StringScalarAsync($"SELECT category_confirmed::text FROM transactions WHERE description = 'Synthetic row 1'"))!));
        Assert.Equal(systemId, Guid.Parse((await StringScalarAsync($"SELECT category_id::text FROM transactions WHERE description = 'Synthetic row 2'"))!));
        Assert.True(bool.Parse((await StringScalarAsync($"SELECT category_confirmed::text FROM transactions WHERE description = 'Synthetic row 2'"))!));
        Assert.Equal(systemId, Guid.Parse((await StringScalarAsync($"SELECT category_id::text FROM transactions WHERE description = 'Synthetic row 3'"))!));
        Assert.False(bool.Parse((await StringScalarAsync($"SELECT category_confirmed::text FROM transactions WHERE description = 'Synthetic row 3'"))!));
    }

    [Fact]
    public async Task PdfProductionInvalidRowsAreSkippedByDefaultAndCanBeUnskipped()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var review = await PrepareAsync(session, accountId, ProductionPdfFixture.Build(4, "mixed"), new DateOnly(2025, 1, 1), new DateOnly(2025, 1, 31), sourceKind: "standard_bank_pdf");
        var summary = review.GetProperty("summary");
        var reviewId = summary.GetProperty("id").GetGuid();
        Assert.Equal(49, summary.GetProperty("total_rows").GetInt32());
        Assert.Equal(0, summary.GetProperty("invalid_unskipped_count").GetInt32());
        Assert.Equal(25, summary.GetProperty("skipped_count").GetInt32());
        var invalidRows = Rows(review).Where(row => row.GetProperty("validation_codes").GetArrayLength() > 0).ToArray();
        Assert.Equal(25, invalidRows.Length);
        Assert.All(invalidRows, row => Assert.True(row.GetProperty("skip").GetBoolean()));

        var firstInvalid = invalidRows[0];
        var unskipped = await SendAsync(Patch(
            $"{ReviewsPath}/{reviewId}",
            Json(new
            {
                expected_review_version = Version(review),
                decisions = new[] { new { row_id = firstInvalid.GetProperty("row_id").GetGuid(), skip = false } },
            }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, unskipped.StatusCode);
        var unskippedBody = await BodyAsync(unskipped);
        Assert.Equal(1, unskippedBody.GetProperty("invalid_unskipped_count").GetInt32());
        var unskippedDetail = await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{reviewId}", session: session)));
        string[] rowsBefore = ImmutableRowSignatures(unskippedDetail);
        int versionBefore = Version(unskippedDetail);
        string hashBefore = Hash(unskippedDetail);
        long reviewRowsBefore = await CountRowsAsync("import_review_rows");

        var blocked = await SendAsync(Post($"{ReviewsPath}/{reviewId}/commit", Json(CommitBody(unskippedBody)), session: session));
        Assert.Equal(HttpStatusCode.BadRequest, blocked.StatusCode);
        Assert.Equal("invalid_rows", await ErrorKindAsync(blocked));

        var unchanged = await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{reviewId}", session: session)));
        Assert.Equal(versionBefore, Version(unchanged));
        Assert.Equal(hashBefore, Hash(unchanged));
        Assert.Equal(rowsBefore, ImmutableRowSignatures(unchanged));
        Assert.Equal(reviewRowsBefore, await CountRowsAsync("import_review_rows"));
        Assert.Equal(0L, await CountRowsAsync("transactions"));
        Assert.Equal(0L, await CountRowsAsync("statement_imports"));

        var patched = await SkipRowAsync(session, reviewId, unskippedBody, firstInvalid);
        Assert.Equal(0, Summary(patched).GetProperty("invalid_unskipped_count").GetInt32());
        Assert.Equal(25, Summary(patched).GetProperty("skipped_count").GetInt32());
        Assert.Equal(24, Summary(patched).GetProperty("imported_count").GetInt32());
        var commit = await SendAsync(Post($"{ReviewsPath}/{reviewId}/commit", Json(CommitBody(patched)), session: session));
        Assert.Equal(HttpStatusCode.Created, commit.StatusCode);
        Assert.Equal(24L, await CountRowsAsync("transactions"));
        Assert.Equal(1L, await CountRowsAsync("statement_imports"));
    }

    [Fact]
    public async Task PdfProductionBalancesAndMetadataAreNotExposed()
    {
        var (session, customerId) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var file = ProductionPdfFixture.Build(4, balance: ProductionPdfFixture.PrivacyBalance, privacyMetadata: true);
        var review = await PrepareAsync(session, accountId, file, new DateOnly(2025, 1, 1), new DateOnly(2025, 1, 31), sourceKind: "standard_bank_pdf");

        string reviewText = review.GetRawText();
        string[] canaries =
        [
            ProductionPdfFixture.PrivacyHolder,
            ProductionPdfFixture.PrivacyStreet,
            ProductionPdfFixture.PrivacySuburb,
            ProductionPdfFixture.PrivacyProduct,
            ProductionPdfFixture.PrivacyCity,
            ProductionPdfFixture.PrivacyOpeningBalance,
            ProductionPdfFixture.PrivacyAvailableBalance,
            ProductionPdfFixture.PrivacyPaymentsTotal,
            ProductionPdfFixture.PrivacyDepositsTotal,
            ProductionPdfFixture.PrivacyBalance,
        ];
        foreach (string canary in canaries)
        {
            Assert.DoesNotContain(canary, reviewText, StringComparison.Ordinal);
            Assert.False(Factory.LogCapture.Contains(canary));
        }

        Assert.DoesNotContain("\"balance\"", reviewText, StringComparison.Ordinal);
        Assert.Equal(49, review.GetProperty("summary").GetProperty("total_rows").GetInt32());
        long storedCanaries = await CountWhereAsync(
            "import_review_rows",
            $"customer_id = '{customerId}' AND raw_values::text LIKE '%CANARY%'");
        Assert.Equal(0L, storedCanaries);
        long storedBalanceCanary = await CountWhereAsync(
            "import_review_rows",
            $"customer_id = '{customerId}' AND raw_values::text LIKE '%{ProductionPdfFixture.PrivacyBalance}%'");
        Assert.Equal(0L, storedBalanceCanary);
    }

    [Fact]
    public void PdfProductionBalanceAndMetadataVariationsHaveEqualMappedRows()
    {
        var first = StandardBankPdfParser.Parse(
            ProductionPdfFixture.Build(4, balance: "1,000.00"),
            new DateOnly(2025, 1, 1),
            new DateOnly(2025, 1, 31),
            2000);
        var second = StandardBankPdfParser.Parse(
            ProductionPdfFixture.Build(4, balance: "9,999.99", privacyMetadata: true),
            new DateOnly(2025, 1, 1),
            new DateOnly(2025, 1, 31),
            2000);

        Assert.Equal(first.Rows.Count, second.Rows.Count);
        for (int index = 0; index < first.Rows.Count; index++)
        {
            var left = first.Rows[index];
            var right = second.Rows[index];
            Assert.Equal(left.TransactionDate, right.TransactionDate);
            Assert.Equal(left.Description, right.Description);
            Assert.Equal(left.AmountCents, right.AmountCents);
            Assert.Equal(left.RawValues["date"], right.RawValues["date"]);
            Assert.Equal(left.RawValues["description"], right.RawValues["description"]);
            Assert.Equal(left.RawValues["amount"], right.RawValues["amount"]);
            Assert.Equal(left.RawValues["flow_column"], right.RawValues["flow_column"]);
            Assert.NotEqual(left.RowId, right.RowId);
            Assert.Equal(left.SourceLine, right.SourceLine);
            Assert.Equal(left.SourceRowNumber, right.SourceRowNumber);
            Assert.Equal(
                StatementIdentity.ComputeIdentityKey(left.TransactionDate!.Value, left.AmountCents!.Value, left.NormalizedDescription),
                StatementIdentity.ComputeIdentityKey(right.TransactionDate!.Value, right.AmountCents!.Value, right.NormalizedDescription));
        }

        Assert.Equal(
            StatementIdentity.ComputeStatementFingerprint(first.Rows, first.ProposedStartDate!.Value, first.ProposedEndDate!.Value),
            StatementIdentity.ComputeStatementFingerprint(second.Rows, second.ProposedStartDate!.Value, second.ProposedEndDate!.Value));
    }

    [Fact]
    public async Task PdfReviewPreselectsConfirmedHistoryCategory()
    {
        var (session, customerId) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var categoriesBody = await BodyAsync(await SendAsync(Get("/v1/finance/categories", session: session)));
        var groceriesId = categoriesBody.GetProperty("categories").EnumerateArray()
            .First(item => item.GetProperty("display_name").GetString() == "Groceries").GetProperty("id").GetGuid();
        Guid statementId = Guid.NewGuid();
        Guid historicalId = Guid.NewGuid();
        await ExecuteSqlAsync($"""
            INSERT INTO statement_imports (
                id, customer_id, financial_account_id, source_type, statement_label,
                statement_fingerprint, start_date, end_date, created_at, updated_at)
            VALUES (
                '{statementId}', '{customerId}', '{accountId}', 'pdf', 'History',
                'pdf-history-fingerprint', DATE '2024-01-01', DATE '2024-01-31', NOW(), NOW());
            INSERT INTO transactions (
                id, customer_id, financial_account_id, statement_import_id, transaction_date,
                description, normalized_description, amount, category_id, category_confirmed,
                source_type, source_row_number, identity_key, occurrence_index, created_at, updated_at)
            VALUES (
                '{historicalId}', '{customerId}', '{accountId}', '{statementId}', DATE '2024-01-05',
                'Synthetic row 1', 'synthetic row 1', -10.00, '{groceriesId}', TRUE,
                'pdf', 1, 'pdf-history-row-1', 1, NOW(), NOW());
            """);

        var review = await PrepareAsync(
            session,
            accountId,
            ProductionPdfFixture.Build(4),
            new DateOnly(2025, 1, 1),
            new DateOnly(2025, 1, 31),
            sourceKind: "standard_bank_pdf");
        var row = Rows(review).Single(item => item.GetProperty("description").GetString() == "Synthetic row 1");
        Assert.Equal(groceriesId, row.GetProperty("suggested_category_id").GetGuid());
        Assert.Equal(groceriesId, row.GetProperty("selected_category_id").GetGuid());
        Assert.False(row.GetProperty("category_decided").GetBoolean());
    }

    [Fact]
    public async Task PdfInspectUsesTheProgramSharedAdmission()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        ParserAdmission admission = Factory.Services.GetRequiredService<ParserAdmission>();
        await admission.EnterAsync(CancellationToken.None);
        await admission.EnterAsync(CancellationToken.None);
        try
        {
            var file = ProductionPdfFixture.Build(4);
            var inspect = await SendAsync(MultipartPost(
                InspectPath,
                file,
                Json(new { financial_account_id = accountId, source_kind = "standard_bank_pdf", }),
                session: session));

            Assert.Equal(HttpStatusCode.TooManyRequests, inspect.StatusCode);
            Assert.Equal("import_busy", await ErrorKindAsync(inspect));
        }
        finally
        {
            admission.Exit();
            admission.Exit();
        }
    }

    private async Task<JsonElement> SkipRowAsync(string session, Guid reviewId, JsonElement review, JsonElement row)
    {
        var patched = await SendAsync(Patch(
            $"{ReviewsPath}/{reviewId}",
            Json(new
            {
                expected_review_version = Version(review),
                decisions = new[] { new { row_id = row.GetProperty("row_id").GetGuid(), skip = true } },
            }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, patched.StatusCode);

        return await BodyAsync(patched);
    }

    [Fact]
    public async Task WrappedProviderFailureNeverLogsFinancialSourceText()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var config = new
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
        };
        const string canary = "ProviderCanary_5527";
        var file = Encoding.UTF8.GetBytes("Date,Description,Amount\n" + $"2025-01-02,{canary} purchase,-10.00\n");
        var review = await PrepareAsync(session, accountId, file, new DateOnly(2025, 1, 1), new DateOnly(2025, 1, 31), sourceKind: "generic_csv", parserConfig: config);
        var reviewId = review.GetProperty("summary").GetProperty("id").GetGuid();
        long reviewRowsBefore = await CountRowsAsync("import_review_rows");
        Factory.LogCapture.Clear();

        await ExecuteSqlAsync("""
            CREATE OR REPLACE FUNCTION raise_import_canary() RETURNS trigger AS $$
            DECLARE found_text text;
            BEGIN
                SELECT description INTO found_text
                FROM import_review_rows
                WHERE customer_id = NEW.customer_id AND description LIKE 'ProviderCanary%'
                LIMIT 1;
                IF found_text IS NOT NULL THEN
                    RAISE EXCEPTION 'synthetic provider failure: %', found_text;
                END IF;
                RETURN NEW;
            END;
            $$ LANGUAGE plpgsql;
            DROP TRIGGER IF EXISTS raise_import_canary ON statement_imports;
            CREATE TRIGGER raise_import_canary BEFORE INSERT ON statement_imports
            FOR EACH ROW EXECUTE FUNCTION raise_import_canary();
            """);
        try
        {
            var failed = await SendAsync(Post($"{ReviewsPath}/{reviewId}/commit", Json(CommitBody(review)), session: session));
            Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
            Assert.Equal("internal_server_error", await ErrorKindAsync(failed));
        }
        finally
        {
            await ExecuteSqlAsync("""
                DROP TRIGGER IF EXISTS raise_import_canary ON statement_imports;
                DROP FUNCTION IF EXISTS raise_import_canary();
                """);
        }

        Assert.False(Factory.LogCapture.Contains(canary));
        Assert.False(Factory.LogCapture.Contains("synthetic provider failure"));
        Assert.Contains("finance_operation_failed", string.Join("\n", Factory.LogCapture.Snapshot()));
        Assert.Contains("sql_state=", string.Join("\n", Factory.LogCapture.Snapshot()));
        Assert.False(Factory.LogCapture.Contains("audit.import_committed"));
        Assert.Equal(0L, await CountRowsAsync("statement_imports"));
        Assert.Equal(0L, await CountRowsAsync("transactions"));
        Assert.Equal(0L, await CountRowsAsync("import_commit_receipts"));
        Assert.Equal(reviewRowsBefore, await CountRowsAsync("import_review_rows"));
        Assert.Equal(1L, await CountWhereAsync("import_reviews", $"id = '{reviewId}' AND status = 'Prepared'"));

        var retried = await SendAsync(Post($"{ReviewsPath}/{reviewId}/commit", Json(CommitBody(review)), session: session));
        Assert.Equal(HttpStatusCode.Created, retried.StatusCode);
    }

    [Fact]
    public async Task DeletedReceiptDoesNotProveTheExactCommitTuple()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var file = StatementFixtureBuilder.BuildFnbCsv(3, chequeAccount: false).Bytes;
        var review = await PrepareAsync(session, accountId, file, new DateOnly(2024, 1, 1), new DateOnly(2024, 1, 31));
        var reviewId = review.GetProperty("summary").GetProperty("id").GetGuid();

        var commit = await SendAsync(Post($"{ReviewsPath}/{reviewId}/commit", Json(CommitBody(review)), session: session));
        Assert.Equal(HttpStatusCode.Created, commit.StatusCode);
        var statementId = (await BodyAsync(commit)).GetProperty("statement").GetProperty("id").GetGuid();
        var detail = await BodyAsync(await SendAsync(Get($"{ImportsPath}/{statementId}", session: session)));
        int version = detail.GetProperty("statement").GetProperty("version").GetInt32();
        long expectedCount = detail.GetProperty("expected_transaction_count").GetInt64();
        var deleted = await SendAsync(DeleteJson($"{ImportsPath}/{statementId}", Json(new { expected_version = version, expected_transaction_count = expectedCount, confirm = true }), session: session));
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);

        var sameAttempt = await SendAsync(Post($"{ReviewsPath}/{reviewId}/commit", Json(CommitBody(review)), session: session));
        Assert.Equal(HttpStatusCode.Gone, sameAttempt.StatusCode);
        Assert.Equal("import_deleted", await ErrorKindAsync(sameAttempt));

        // The deleted marker is checked before the digit. A different tuple
        // receives the same answer, so the client must not treat it as proof
        // that this exact attempt was the one committed.
        var differentAttempt = await SendAsync(Post($"{ReviewsPath}/{reviewId}/commit", Json(new
        {
            expected_review_version = Version(review) + 1,
            confirmed_summary_hash = "different-hash",
        }), session: session));
        Assert.Equal(HttpStatusCode.Gone, differentAttempt.StatusCode);
        Assert.Equal("import_deleted", await ErrorKindAsync(differentAttempt));
        Assert.Equal(0L, await CountRowsAsync("statement_imports"));
        Assert.Equal(0L, await CountRowsAsync("transactions"));
    }

    [Fact]
    public async Task LegacyStatementDeletionReceiptUsesTheDatabaseClock()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var file = StatementFixtureBuilder.BuildFnbCsv(3, chequeAccount: false).Bytes;
        var review = await PrepareAsync(session, accountId, file, new DateOnly(2024, 1, 1), new DateOnly(2024, 1, 31));
        var reviewId = review.GetProperty("summary").GetProperty("id").GetGuid();
        var commit = await SendAsync(Post($"{ReviewsPath}/{reviewId}/commit", Json(CommitBody(review)), session: session));
        Assert.Equal(HttpStatusCode.Created, commit.StatusCode);
        var statementId = (await BodyAsync(commit)).GetProperty("statement").GetProperty("id").GetGuid();
        var detail = await BodyAsync(await SendAsync(Get($"{ImportsPath}/{statementId}", session: session)));
        int version = detail.GetProperty("statement").GetProperty("version").GetInt32();
        long expectedCount = detail.GetProperty("expected_transaction_count").GetInt64();

        // Legacy statements predate commit receipts, so deletion creates the
        // fallback Deleted receipt.
        await ExecuteSqlAsync($"DELETE FROM import_commit_receipts WHERE statement_import_id = '{statementId}'");
        await ExecuteSqlAsync("""
            CREATE OR REPLACE FUNCTION delay_statement_delete() RETURNS trigger AS $$
            BEGIN
                PERFORM pg_sleep(1.2);
                RETURN OLD;
            END;
            $$ LANGUAGE plpgsql;
            DROP TRIGGER IF EXISTS delay_statement_delete ON statement_imports;
            CREATE TRIGGER delay_statement_delete BEFORE DELETE ON statement_imports
            FOR EACH ROW EXECUTE FUNCTION delay_statement_delete();
            """);
        try
        {
            string before = (await StringScalarAsync("SELECT clock_timestamp()::text"))!;
            var deleted = await SendAsync(DeleteJson($"{ImportsPath}/{statementId}", Json(new { expected_version = version, expected_transaction_count = expectedCount, confirm = true }), session: session));
            string after = (await StringScalarAsync("SELECT clock_timestamp()::text"))!;
            Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);

            Assert.Equal(1L, await CountWhereAsync("import_commit_receipts", $"statement_import_id = '{statementId}' AND state = 'Deleted'"));
            Assert.Equal(1L, await CountWhereAsync("import_commit_receipts", $"statement_import_id = '{statementId}' AND created_at = updated_at"));
            Assert.Equal(1L, await CountWhereAsync(
                "import_commit_receipts",
                $"statement_import_id = '{statementId}' AND created_at >= TIMESTAMPTZ '{before}' AND created_at <= TIMESTAMPTZ '{after}'"));
            // The statement-delete trigger sleeps after the transaction began
            // and before the receipt is written. Database NOW() stays at
            // transaction start, so the receipt must be at least a second
            // older than the post-response clock; an application timestamp
            // captured at insert time would fail this.
            Assert.Equal(1L, await CountWhereAsync(
                "import_commit_receipts",
                $"statement_import_id = '{statementId}' AND created_at <= TIMESTAMPTZ '{after}' - INTERVAL '1 second'"));
        }
        finally
        {
            await ExecuteSqlAsync("""
                DROP TRIGGER IF EXISTS delay_statement_delete ON statement_imports;
                DROP FUNCTION IF EXISTS delay_statement_delete();
                """);
        }
    }


    private static IEnumerable<string> RowWarnings(JsonElement row) =>
        row.GetProperty("warnings").EnumerateArray().Select(item => item.GetString()!).ToArray();

    private static readonly string[] _fnbCardPrivacyCanaries =
    [
        "4000 0000 0000 0000",
        "4000 00** **** 0001",
        "4000 00** **** 0002",
        "SYNTHETIC CANARY HOLDER",
        "1 CANARY STREET",
        "CANARY-0099",
    ];

    private static readonly string[] _fnbChequePrivacyCanaries =
    [
        FnbChequePdfFixture.AccountCanary,
        FnbChequePdfFixture.HolderCanary,
        FnbChequePdfFixture.AddressCanary,
        FnbChequePdfFixture.ReferenceCanary,
        FnbChequePdfFixture.FooterCanary,
        "R999",
        "FNB VERIFICATION STAMP",
        "Verification Date",
    ];

    [Fact]
    public async Task FnbCreditCardAprilPdfRequiresDescriptionDecisionsAndPreservesDetail()
    {
        var (session, customerId) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session, "Credit card");
        var file = FnbCreditCardPdfFixture.BuildAprilLike();

        var inspect = await InspectAsync(session, accountId, file, "fnb_credit_card_pdf");
        Assert.Equal("fnb_credit_card_pdf", inspect.GetProperty("detected_source_kind").GetString());
        Assert.Equal(JsonValueKind.Null, inspect.GetProperty("proposed_start_date").ValueKind);
        Assert.Equal(JsonValueKind.Null, inspect.GetProperty("proposed_end_date").ValueKind);
        Assert.Equal(13, inspect.GetProperty("preview").GetArrayLength());
        Assert.True(inspect.GetProperty("can_prepare").GetBoolean());
        var decoratedInspect = await InspectAsync(session, accountId, FnbCreditCardPdfFixture.BuildAprilLike("right-margin"), "fnb_credit_card_pdf");
        Assert.Equal("fnb_credit_card_pdf", decoratedInspect.GetProperty("detected_source_kind").GetString());
        Assert.Equal(13, decoratedInspect.GetProperty("preview").GetArrayLength());
        Assert.True(decoratedInspect.GetProperty("can_prepare").GetBoolean());
        string inspectText = inspect.GetRawText();
        foreach (string canary in _fnbCardPrivacyCanaries)
        {
            Assert.DoesNotContain(canary, inspectText, StringComparison.Ordinal);
            Assert.False(Factory.LogCapture.Contains(canary));
        }

        var review = await PrepareAsync(session, accountId, file, new DateOnly(2026, 4, 1), new DateOnly(2026, 4, 7), "fnb_credit_card_pdf");
        var summary = review.GetProperty("summary");
        var reviewId = summary.GetProperty("id").GetGuid();
        Assert.Equal("fnb_credit_card_pdf", summary.GetProperty("source_kind").GetString());
        Assert.Equal(13, summary.GetProperty("total_rows").GetInt32());
        Assert.Equal(13, summary.GetProperty("imported_count").GetInt32());
        Assert.Equal(0, summary.GetProperty("skipped_count").GetInt32());
        Assert.Equal(0, summary.GetProperty("invalid_unskipped_count").GetInt32());
        Assert.Equal(5, summary.GetProperty("description_decision_count").GetInt32());

        JsonElement[] initialRows = Rows(review);
        Assert.Equal(13, initialRows.Length);
        Assert.Equal(9, initialRows.Count(row => row.GetProperty("amount").GetString()!.StartsWith("-", StringComparison.Ordinal)));
        Assert.Equal(4, initialRows.Count(row => !row.GetProperty("amount").GetString()!.StartsWith("-", StringComparison.Ordinal)));
        JsonElement[] cancellationPair = initialRows
            .Where(row => row.GetProperty("transaction_date").GetString() == "2026-04-07" &&
                          row.GetProperty("description").GetString()!.StartsWith("Synthetic Loan", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(2, cancellationPair.Length);
        Assert.Contains(cancellationPair, row => row.GetProperty("amount").GetString() == "5000.00");
        Assert.Contains(cancellationPair, row => row.GetProperty("amount").GetString() == "-5000.00");
        Assert.All(initialRows, row => Assert.Equal(0, row.GetProperty("validation_codes").GetArrayLength()));
        Assert.Equal(6, initialRows.Count(row => RowWarnings(row).Contains(ValidationCodes.DateBeforeCoverage)));
        Assert.Equal(5, initialRows.Count(row => RowWarnings(row).Contains(ValidationCodes.DescriptionUnavailable)));
        Assert.DoesNotContain(initialRows, row => row.GetProperty("description").GetString()!.Contains("Foreign", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(initialRows, row => row.GetProperty("amount").GetString() == "5.85");

        string reviewText = review.GetRawText();
        foreach (string canary in _fnbCardPrivacyCanaries)
        {
            Assert.DoesNotContain(canary, reviewText, StringComparison.Ordinal);
            Assert.False(Factory.LogCapture.Contains(canary));
        }
        Assert.Equal(0L, await CountWhereAsync(
            "import_review_rows",
            $"customer_id = '{customerId}' AND (raw_values::text LIKE '%CANARY%' OR description LIKE '%CANARY%' OR warnings::text LIKE '%CANARY%' OR raw_values::text LIKE '%4000 0000%' OR raw_values::text LIKE '%00**%')"));

        var blocked = await SendAsync(Post($"{ReviewsPath}/{reviewId}/commit", Json(CommitBody(review)), session: session));
        Assert.Equal(HttpStatusCode.BadRequest, blocked.StatusCode);
        Assert.Equal("description_decision_required", await ErrorKindAsync(blocked));
        Assert.Equal(0L, await CountRowsAsync("statement_imports"));
        Assert.Equal(0L, await CountRowsAsync("transactions"));

        var decisions = initialRows
            .Where(row => RowWarnings(row).Contains(ValidationCodes.DescriptionUnavailable))
            .Select(row => new { row_id = row.GetProperty("row_id").GetGuid(), keep_without_description = true })
            .ToArray();
        var patchedResponse = await SendAsync(Patch(
            $"{ReviewsPath}/{reviewId}",
            Json(new { expected_review_version = Version(review), decisions }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, patchedResponse.StatusCode);
        var patched = await BodyAsync(patchedResponse);
        Assert.Equal(0, patched.GetProperty("description_decision_count").GetInt32());
        var reread = await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{reviewId}", session: session)));
        Assert.All(
            Rows(reread).Where(row => RowWarnings(row).Contains(ValidationCodes.DescriptionUnavailable)),
            row => Assert.True(row.GetProperty("keep_without_description").GetBoolean()));

        object patchedCommit = CommitBody(patched);
        var commit = await SendAsync(Post($"{ReviewsPath}/{reviewId}/commit", Json(patchedCommit), session: session));
        Assert.Equal(HttpStatusCode.Created, commit.StatusCode);
        var committed = await BodyAsync(commit);
        Assert.Equal(13L, await CountRowsAsync("transactions"));
        Assert.Equal(1L, await CountRowsAsync("statement_imports"));
        Assert.Equal("fnb_credit_card_pdf", committed.GetProperty("statement").GetProperty("source_type").GetString());
        Assert.Equal("2026-04-01", committed.GetProperty("statement").GetProperty("start_date").GetString());
        Assert.Equal("2026-04-07", committed.GetProperty("statement").GetProperty("end_date").GetString());
        Assert.Equal(5L, await CountWhereAsync("transactions", $"customer_id = '{customerId}' AND transaction_date = DATE '2026-03-09'"));
        Assert.Equal(1L, await CountWhereAsync("transactions", $"customer_id = '{customerId}' AND transaction_date = DATE '2026-03-26'"));
        Assert.Equal("No description", await StringScalarAsync($"SELECT description FROM transactions WHERE customer_id = '{customerId}' AND transaction_date = DATE '2026-03-26'"));
        Assert.Equal("Synthetic Bill", await StringScalarAsync($"SELECT description FROM transactions WHERE customer_id = '{customerId}' AND transaction_date = DATE '2026-03-09' AND amount = -100.89 LIMIT 1"));
        string committedText = committed.GetRawText();
        foreach (string canary in _fnbCardPrivacyCanaries)
        {
            Assert.DoesNotContain(canary, committedText, StringComparison.Ordinal);
            Assert.False(Factory.LogCapture.Contains(canary));
        }

        var replay = await SendAsync(Post($"{ReviewsPath}/{reviewId}/commit", Json(patchedCommit), session: session));
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.True((await BodyAsync(replay)).GetProperty("replayed").GetBoolean());
        Assert.Equal(13L, await CountRowsAsync("transactions"));
        Assert.Equal(1L, await CountRowsAsync("statement_imports"));

        var repeatReview = await PrepareAsync(session, accountId, file, new DateOnly(2026, 4, 1), new DateOnly(2026, 4, 7), "fnb_credit_card_pdf");
        Assert.Equal(0, Summary(repeatReview).GetProperty("imported_count").GetInt32());
        Assert.Equal(13, Summary(repeatReview).GetProperty("suppressed_count").GetInt32());
        var repeatBlocked = await SendAsync(Post(
            $"{ReviewsPath}/{Summary(repeatReview).GetProperty("id").GetGuid()}/commit",
            Json(CommitBody(repeatReview)),
            session: session));
        Assert.Equal(HttpStatusCode.Conflict, repeatBlocked.StatusCode);
        Assert.Equal("statement_repeat", await ErrorKindAsync(repeatBlocked));
        Assert.Equal(13L, await CountRowsAsync("transactions"));
    }

    [Fact]
    public async Task FnbCreditCardEarlierDateStaysTrueAndDoesNotWidenCoverage()
    {
        var (session, customerId) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session, "Credit card");
        var file = FnbCreditCardPdfFixture.BuildMayLike();
        var confirmedStart = new DateOnly(2026, 4, 7);
        var confirmedEnd = new DateOnly(2026, 5, 7);

        var review = await PrepareAsync(session, accountId, file, confirmedStart, confirmedEnd, "fnb_credit_card_pdf");
        var summary = review.GetProperty("summary");
        Assert.Equal(29, summary.GetProperty("total_rows").GetInt32());
        Assert.Equal(29, summary.GetProperty("imported_count").GetInt32());
        Assert.Equal(1, summary.GetProperty("description_decision_count").GetInt32());

        JsonElement[] initialRows = Rows(review);
        var earlier = Assert.Single(initialRows, row => row.GetProperty("transaction_date").GetString() == "2026-04-06");
        Assert.Equal("-19.90", earlier.GetProperty("amount").GetString());
        Assert.Equal(0, earlier.GetProperty("validation_codes").GetArrayLength());
        Assert.Contains(ValidationCodes.DateBeforeCoverage, RowWarnings(earlier));
        Assert.Equal(1, initialRows.Count(row => RowWarnings(row).Contains(ValidationCodes.DateBeforeCoverage)));

        var decision = initialRows
            .Where(row => RowWarnings(row).Contains(ValidationCodes.DescriptionUnavailable))
            .Select(row => new { row_id = row.GetProperty("row_id").GetGuid(), keep_without_description = true })
            .ToArray();
        var patchedResponse = await SendAsync(Patch(
            $"{ReviewsPath}/{summary.GetProperty("id").GetGuid()}",
            Json(new { expected_review_version = Version(review), decisions = decision }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, patchedResponse.StatusCode);
        var patched = await BodyAsync(patchedResponse);
        var commit = await SendAsync(Post(
            $"{ReviewsPath}/{summary.GetProperty("id").GetGuid()}/commit",
            Json(CommitBody(patched)),
            session: session));
        Assert.Equal(HttpStatusCode.Created, commit.StatusCode);

        Assert.Equal(29L, await CountRowsAsync("transactions"));
        Assert.Equal(1L, await CountWhereAsync("transactions", $"customer_id = '{customerId}' AND transaction_date = DATE '2026-04-06'"));

        var transactionPage = await BodyAsync(await SendAsync(Post(
            "/v1/finance/transactions/query",
            Json(new
            {
                filters = new
                {
                    financial_account_id = accountId,
                    start_date = "2026-04-06",
                    end_date = "2026-04-06",
                },
            }),
            session: session)));
        var listed = Assert.Single(transactionPage.GetProperty("transactions").EnumerateArray());
        Assert.Equal("2026-04-06", listed.GetProperty("transaction_date").GetString());
        Assert.Equal("-19.90", listed.GetProperty("amount").GetString());

        var history = await BodyAsync(await SendAsync(Get($"{ImportsPath}?limit=10", session: session)));
        var historyItem = Assert.Single(
            history.GetProperty("items").EnumerateArray(),
            item => item.GetProperty("source_type").GetString() == "fnb_credit_card_pdf");
        Assert.Equal("2026-04-07", historyItem.GetProperty("start_date").GetString());
        Assert.Equal("2026-05-07", historyItem.GetProperty("end_date").GetString());

        var reportResponse = await SendAsync(Post(
            "/v1/finance/reports/query",
            Json(new
            {
                view = "overview",
                period = new { mode = "custom", start_date = "2026-04-06", end_date = "2026-04-06" },
                filters = (object?)null,
            }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, reportResponse.StatusCode);
        var report = await BodyAsync(reportResponse);
        var coverage = report.GetProperty("coverage").GetProperty("current");
        Assert.Equal(1, coverage.GetProperty("total_days").GetInt64());
        Assert.Equal(0, coverage.GetProperty("covered_days").GetInt64());
        Assert.Equal(1, coverage.GetProperty("gaps").GetProperty("total").GetInt64());
    }

    [Fact]
    public async Task FnbCreditCardUnreadableDescriptionRowMayBeSkippedInstead()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session, "Credit card");
        var review = await PrepareAsync(
            session,
            accountId,
            FnbCreditCardPdfFixture.BuildMayLike(),
            new DateOnly(2026, 4, 7),
            new DateOnly(2026, 5, 7),
            "fnb_credit_card_pdf");
        var summary = review.GetProperty("summary");
        var reviewId = summary.GetProperty("id").GetGuid();
        Assert.Equal(1, summary.GetProperty("description_decision_count").GetInt32());
        var unreadable = Assert.Single(Rows(review), row => RowWarnings(row).Contains(ValidationCodes.DescriptionUnavailable));

        var patchedResponse = await SendAsync(Patch(
            $"{ReviewsPath}/{reviewId}",
            Json(new
            {
                expected_review_version = Version(review),
                decisions = new[]
                {
                    new { row_id = unreadable.GetProperty("row_id").GetGuid(), skip = true },
                },
            }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, patchedResponse.StatusCode);
        var patched = await BodyAsync(patchedResponse);
        Assert.Equal(0, patched.GetProperty("description_decision_count").GetInt32());
        Assert.Equal(1, patched.GetProperty("skipped_count").GetInt32());

        var commit = await SendAsync(Post($"{ReviewsPath}/{reviewId}/commit", Json(CommitBody(patched)), session: session));
        Assert.Equal(HttpStatusCode.Created, commit.StatusCode);
        Assert.Equal(28L, await CountRowsAsync("transactions"));
    }

    [Fact]
    public async Task FnbCreditCardUnsupportedStatementsAreRefusedWithoutPersisting()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session, "Credit card");
        var options = Json(new
        {
            financial_account_id = accountId,
            source_kind = "fnb_credit_card_pdf",
            start_date = "2026-04-01",
            end_date = "2026-04-07",
            currency = "ZAR",
            confirm_zar = true,
        });

        var budget = await SendAsync(MultipartPost(ReviewsPath, FnbCreditCardPdfFixture.BuildAprilLike("budget-row"), options, session: session));
        Assert.Equal(HttpStatusCode.BadRequest, budget.StatusCode);
        Assert.Equal("budget_facility_unsupported", await ErrorKindAsync(budget));

        var budgetSummary = await SendAsync(MultipartPost(InspectPath, FnbCreditCardPdfFixture.BuildAprilLike("budget-summary"), Json(new { financial_account_id = accountId, source_kind = "fnb_credit_card_pdf", }), session: session));
        Assert.Equal(HttpStatusCode.BadRequest, budgetSummary.StatusCode);
        Assert.Equal("budget_facility_unsupported", await ErrorKindAsync(budgetSummary));

        foreach (string variant in new[] { "missing-page", "missing-transactions", "bad-card-total", "bad-closing" })
        {
            var refused = await SendAsync(MultipartPost(ReviewsPath, FnbCreditCardPdfFixture.BuildAprilLike(variant), options, session: session));
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Equal("unsupported_layout", await ErrorKindAsync(refused));
        }

        Assert.Equal(0L, await CountRowsAsync("import_reviews"));
        Assert.Equal(0L, await CountRowsAsync("statement_imports"));
        Assert.Equal(0L, await CountRowsAsync("transactions"));
    }

    [Fact]
    public async Task FnbChequeDecemberPdfRequiresDescriptionDecisionsAndPreservesDetail()
    {
        var (session, customerId) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session, "Cheque");
        var file = FnbChequePdfFixture.BuildDecemberLike();

        var inspect = await InspectAsync(session, accountId, file, "fnb_cheque_pdf");
        Assert.Equal("fnb_cheque_pdf", inspect.GetProperty("detected_source_kind").GetString());
        Assert.Equal("2025-12-11", inspect.GetProperty("proposed_start_date").GetString());
        Assert.Equal("2026-01-10", inspect.GetProperty("proposed_end_date").GetString());
        Assert.Equal("fnb_cheque", inspect.GetProperty("mapping").GetProperty("format").GetString());
        Assert.Equal(20, inspect.GetProperty("preview").GetArrayLength());
        Assert.True(inspect.GetProperty("preview_truncated").GetBoolean());
        Assert.True(inspect.GetProperty("can_prepare").GetBoolean());
        Assert.Empty(inspect.GetProperty("previous_imports").EnumerateArray());
        string inspectText = inspect.GetRawText();
        foreach (string canary in _fnbChequePrivacyCanaries)
        {
            Assert.DoesNotContain(canary, inspectText, StringComparison.Ordinal);
            Assert.False(Factory.LogCapture.Contains(canary));
        }

        var review = await PrepareAsync(
            session,
            accountId,
            file,
            new DateOnly(2025, 12, 11),
            new DateOnly(2026, 1, 10),
            "fnb_cheque_pdf");
        var summary = review.GetProperty("summary");
        var reviewId = summary.GetProperty("id").GetGuid();
        Assert.Equal("fnb_cheque_pdf", summary.GetProperty("source_kind").GetString());
        Assert.Equal(77, summary.GetProperty("total_rows").GetInt32());
        Assert.Equal(77, summary.GetProperty("imported_count").GetInt32());
        Assert.Equal(0, summary.GetProperty("skipped_count").GetInt32());
        Assert.Equal(0, summary.GetProperty("invalid_unskipped_count").GetInt32());
        Assert.Equal(4, summary.GetProperty("description_decision_count").GetInt32());

        JsonElement[] initialRows = Rows(review);
        Assert.Equal(77, initialRows.Length);
        Assert.Equal(72, initialRows.Count(row => row.GetProperty("amount").GetString()!.StartsWith("-", StringComparison.Ordinal)));
        Assert.Equal(5, initialRows.Count(row => !row.GetProperty("amount").GetString()!.StartsWith("-", StringComparison.Ordinal)));
        Assert.All(initialRows, row => Assert.Equal(0, row.GetProperty("validation_codes").GetArrayLength()));
        Assert.Equal(4, initialRows.Count(row => RowWarnings(row).Contains(ValidationCodes.DescriptionUnavailable)));
        Assert.Equal(3, initialRows.Count(row => row.GetProperty("description").GetString() == "No description"));
        var cardPurchase = Assert.Single(
            initialRows,
            row => RowWarnings(row).Contains(ValidationCodes.DescriptionUnavailable) &&
                   row.GetProperty("description").GetString()!.StartsWith("SYNTHCARD", StringComparison.Ordinal));
        Assert.Equal("2025-12-21", cardPurchase.GetProperty("transaction_date").GetString());
        Assert.Equal("SYNTHCARD 19 Dec", cardPurchase.GetProperty("description").GetString());
        Assert.Equal("-220.68", cardPurchase.GetProperty("amount").GetString());
        Assert.DoesNotContain(initialRows, row => row.GetProperty("description").GetString()!.Contains("Closing Balance", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(initialRows, row => row.GetProperty("description").GetString()!.Contains("Turnover", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(initialRows, row => row.GetProperty("description").GetString()!.Contains("No. Credit", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(initialRows, row => row.GetProperty("transaction_date").GetString() == "2025-12-12");
        Assert.Contains(initialRows, row => row.GetProperty("transaction_date").GetString() == "2026-01-10");
        Assert.DoesNotContain(initialRows, row => row.GetProperty("raw_values").TryGetProperty("balance", out _));

        string reviewText = review.GetRawText();
        foreach (string canary in _fnbChequePrivacyCanaries)
        {
            Assert.DoesNotContain(canary, reviewText, StringComparison.Ordinal);
            Assert.False(Factory.LogCapture.Contains(canary));
        }
        Assert.Equal(0L, await CountWhereAsync(
            "import_review_rows",
            $"customer_id = '{customerId}' AND (raw_values::text LIKE '%00000000000%' OR raw_values::text LIKE '%SYNTHETIC CANARY HOLDER%' OR raw_values::text LIKE '%SYNTHETIC-VODS-0001%' OR description LIKE '%00000000000%' OR description LIKE '%SYNTHETIC CANARY HOLDER%' OR warnings::text LIKE '%SYNTHETIC CANARY HOLDER%')"));

        var blocked = await SendAsync(Post($"{ReviewsPath}/{reviewId}/commit", Json(CommitBody(review)), session: session));
        Assert.Equal(HttpStatusCode.BadRequest, blocked.StatusCode);
        Assert.Equal("description_decision_required", await ErrorKindAsync(blocked));
        Assert.Equal(0L, await CountRowsAsync("statement_imports"));
        Assert.Equal(0L, await CountRowsAsync("transactions"));

        var decisions = initialRows
            .Where(row => RowWarnings(row).Contains(ValidationCodes.DescriptionUnavailable))
            .Select(row => new { row_id = row.GetProperty("row_id").GetGuid(), keep_without_description = true })
            .ToArray();
        var patchedResponse = await SendAsync(Patch(
            $"{ReviewsPath}/{reviewId}",
            Json(new { expected_review_version = Version(review), decisions }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, patchedResponse.StatusCode);
        var patched = await BodyAsync(patchedResponse);
        Assert.Equal(0, patched.GetProperty("description_decision_count").GetInt32());
        Assert.Equal(0, patched.GetProperty("skipped_count").GetInt32());

        object patchedCommit = CommitBody(patched);
        var commit = await SendAsync(Post($"{ReviewsPath}/{reviewId}/commit", Json(patchedCommit), session: session));
        Assert.Equal(HttpStatusCode.Created, commit.StatusCode);
        var committed = await BodyAsync(commit);
        Assert.Equal(77L, await CountRowsAsync("transactions"));
        Assert.Equal(1L, await CountRowsAsync("statement_imports"));
        Assert.Equal("fnb_cheque_pdf", committed.GetProperty("statement").GetProperty("source_type").GetString());
        Assert.Equal("2025-12-11", committed.GetProperty("statement").GetProperty("start_date").GetString());
        Assert.Equal("2026-01-10", committed.GetProperty("statement").GetProperty("end_date").GetString());
        Assert.Equal(3L, await CountWhereAsync("transactions", $"customer_id = '{customerId}' AND description = 'No description'"));
        Assert.Equal(1L, await CountWhereAsync(
            "transactions",
            $"customer_id = '{customerId}' AND transaction_date = DATE '2025-12-21' AND amount = -220.68 AND description = 'SYNTHCARD 19 Dec'"));
        Assert.Equal(2L, await CountWhereAsync(
            "transactions",
            $"customer_id = '{customerId}' AND transaction_date = DATE '2025-12-15' AND ABS(amount) = 69.00"));
        Assert.Equal(0L, await CountWhereAsync(
            "transactions",
            $"customer_id = '{customerId}' AND (description LIKE '%00000000000%' OR description LIKE '%CANARY%' OR description LIKE '%SYNTHETIC-VODS-0001%')"));
        string committedText = committed.GetRawText();
        foreach (string canary in _fnbChequePrivacyCanaries)
        {
            Assert.DoesNotContain(canary, committedText, StringComparison.Ordinal);
            Assert.False(Factory.LogCapture.Contains(canary));
        }

        var replay = await SendAsync(Post($"{ReviewsPath}/{reviewId}/commit", Json(patchedCommit), session: session));
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.True((await BodyAsync(replay)).GetProperty("replayed").GetBoolean());
        Assert.Equal(77L, await CountRowsAsync("transactions"));
        Assert.Equal(1L, await CountRowsAsync("statement_imports"));

        var repeatReview = await PrepareAsync(
            session,
            accountId,
            file,
            new DateOnly(2025, 12, 11),
            new DateOnly(2026, 1, 10),
            "fnb_cheque_pdf");
        Assert.Equal(0, Summary(repeatReview).GetProperty("imported_count").GetInt32());
        Assert.Equal(77, Summary(repeatReview).GetProperty("suppressed_count").GetInt32());
        var repeatBlocked = await SendAsync(Post(
            $"{ReviewsPath}/{Summary(repeatReview).GetProperty("id").GetGuid()}/commit",
            Json(CommitBody(repeatReview)),
            session: session));
        Assert.Equal(HttpStatusCode.Conflict, repeatBlocked.StatusCode);
        Assert.Equal("statement_repeat", await ErrorKindAsync(repeatBlocked));
        Assert.Equal(77L, await CountRowsAsync("transactions"));
    }

    [Fact]
    public async Task FnbChequeStampedAndUnstampedCopiesSuppressSameOccurrences()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session, "Cheque");
        var unstampedFile = FnbChequePdfFixture.Build(FnbChequePdfFixture.MaySpec(stamped: false));
        var stampedFile = FnbChequePdfFixture.Build(FnbChequePdfFixture.MaySpec(stamped: true));
        var start = new DateOnly(2026, 4, 11);
        var end = new DateOnly(2026, 5, 11);

        var firstReview = await PrepareAsync(session, accountId, unstampedFile, start, end, "fnb_cheque_pdf");
        Assert.Equal(75, Summary(firstReview).GetProperty("total_rows").GetInt32());
        var keepDecisions = Rows(firstReview)
            .Where(row => RowWarnings(row).Contains(ValidationCodes.DescriptionUnavailable))
            .Select(row => new { row_id = row.GetProperty("row_id").GetGuid(), keep_without_description = true })
            .ToArray();
        Assert.Equal(4, keepDecisions.Length);
        var firstPatchedResponse = await SendAsync(Patch(
            $"{ReviewsPath}/{Summary(firstReview).GetProperty("id").GetGuid()}",
            Json(new { expected_review_version = Version(firstReview), decisions = keepDecisions }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, firstPatchedResponse.StatusCode);
        var firstPatched = await BodyAsync(firstPatchedResponse);
        var firstCommit = await SendAsync(Post(
            $"{ReviewsPath}/{Summary(firstReview).GetProperty("id").GetGuid()}/commit",
            Json(CommitBody(firstPatched)),
            session: session));
        Assert.Equal(HttpStatusCode.Created, firstCommit.StatusCode);
        Assert.Equal(75L, await CountRowsAsync("transactions"));

        var stampedInspect = await InspectAsync(session, accountId, stampedFile, "fnb_cheque_pdf");
        Assert.Equal("2026-04-11", stampedInspect.GetProperty("proposed_start_date").GetString());
        Assert.Equal("2026-05-11", stampedInspect.GetProperty("proposed_end_date").GetString());
        var previous = Assert.Single(stampedInspect.GetProperty("previous_imports").EnumerateArray());
        Assert.Equal("fnb_cheque_pdf", previous.GetProperty("source_type").GetString());
        Assert.Equal("2026-04-11", previous.GetProperty("start_date").GetString());
        Assert.Equal("2026-05-11", previous.GetProperty("end_date").GetString());
        string stampInspectText = stampedInspect.GetRawText();
        foreach (string canary in _fnbChequePrivacyCanaries)
        {
            Assert.DoesNotContain(canary, stampInspectText, StringComparison.Ordinal);
            Assert.False(Factory.LogCapture.Contains(canary));
        }

        var stampedReview = await PrepareAsync(session, accountId, stampedFile, start, end, "fnb_cheque_pdf");
        Assert.Equal(0, Summary(stampedReview).GetProperty("imported_count").GetInt32());
        Assert.Equal(75, Summary(stampedReview).GetProperty("suppressed_count").GetInt32());
        Assert.Equal(0, Summary(stampedReview).GetProperty("description_decision_count").GetInt32());
        string stampedReviewText = stampedReview.GetRawText();
        foreach (string canary in _fnbChequePrivacyCanaries)
        {
            Assert.DoesNotContain(canary, stampedReviewText, StringComparison.Ordinal);
            Assert.False(Factory.LogCapture.Contains(canary));
        }
        var repeatBlocked = await SendAsync(Post(
            $"{ReviewsPath}/{Summary(stampedReview).GetProperty("id").GetGuid()}/commit",
            Json(CommitBody(stampedReview)),
            session: session));
        Assert.Equal(HttpStatusCode.Conflict, repeatBlocked.StatusCode);
        Assert.Equal("statement_repeat", await ErrorKindAsync(repeatBlocked));
        Assert.Equal(75L, await CountRowsAsync("transactions"));
        Assert.Equal(1L, await CountRowsAsync("statement_imports"));
    }

    [Fact]
    public async Task FnbChequeMissingDescriptionMatchIsFlaggedAsPossibleDuplicate()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session, "Cheque");
        var start = new DateOnly(2026, 4, 11);
        var end = new DateOnly(2026, 5, 11);
        var readable = new FnbChequePdfFixture.FnbChequeStatementSpec(
            start,
            end,
            end,
            [new FnbChequePdfFixture.FnbChequeRowSpec("01 May", "Synthetic Readable", null, -10_000)]);
        var first = await PrepareAsync(session, accountId, FnbChequePdfFixture.Build(readable), start, end, "fnb_cheque_pdf");
        var firstCommit = await SendAsync(Post(
            $"{ReviewsPath}/{Summary(first).GetProperty("id").GetGuid()}/commit",
            Json(CommitBody(first)),
            session: session));
        Assert.Equal(HttpStatusCode.Created, firstCommit.StatusCode);
        Assert.Equal(1L, await CountRowsAsync("transactions"));

        var unreadable = new FnbChequePdfFixture.FnbChequeStatementSpec(
            start,
            end,
            end,
            [new FnbChequePdfFixture.FnbChequeRowSpec("01 May", null, null, -10_000)]);
        var second = await PrepareAsync(session, accountId, FnbChequePdfFixture.Build(unreadable), start, end, "fnb_cheque_pdf");
        var summary = Summary(second);
        Assert.Equal(1, summary.GetProperty("imported_count").GetInt32());
        Assert.Equal(1, summary.GetProperty("description_decision_count").GetInt32());
        Assert.Equal(1, summary.GetProperty("possible_duplicate_count").GetInt32());
        var row = Assert.Single(Rows(second));
        Assert.Equal("none", row.GetProperty("duplicate_state").GetString());
        Assert.Equal("No description", row.GetProperty("description").GetString());
        Assert.Contains(ValidationCodes.DescriptionUnavailable, RowWarnings(row));
        Assert.True(row.GetProperty("near_candidates").GetArrayLength() > 0);
        Assert.Equal("existing", row.GetProperty("near_candidates")[0].GetProperty("source").GetString());
    }

    [Fact]
    public async Task FnbChequeRepeatedUnreadableRowsRequireExplicitDecisions()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session, "Cheque");
        var start = new DateOnly(2026, 4, 11);
        var end = new DateOnly(2026, 5, 11);
        var repeated = new FnbChequePdfFixture.FnbChequeStatementSpec(
            start,
            end,
            end,
            [
                new FnbChequePdfFixture.FnbChequeRowSpec("01 May", null, null, -1_000),
                new FnbChequePdfFixture.FnbChequeRowSpec("01 May", null, null, -1_000),
            ]);
        var review = await PrepareAsync(session, accountId, FnbChequePdfFixture.Build(repeated), start, end, "fnb_cheque_pdf");
        var reviewId = Summary(review).GetProperty("id").GetGuid();
        JsonElement[] rows = Rows(review);
        Assert.Equal(2, rows.Length);
        Assert.All(rows, row =>
        {
            Assert.Equal("pending", row.GetProperty("within_file_state").GetString());
            Assert.Contains(ValidationCodes.DescriptionUnavailable, RowWarnings(row));
        });

        var descriptionBlocked = await SendAsync(Post($"{ReviewsPath}/{reviewId}/commit", Json(CommitBody(review)), session: session));
        Assert.Equal(HttpStatusCode.BadRequest, descriptionBlocked.StatusCode);
        Assert.Equal("description_decision_required", await ErrorKindAsync(descriptionBlocked));

        var keepResponse = await SendAsync(Patch(
            $"{ReviewsPath}/{reviewId}",
            Json(new
            {
                expected_review_version = Version(review),
                decisions = rows.Select(row => new
                {
                    row_id = row.GetProperty("row_id").GetGuid(),
                    keep_without_description = true,
                }).ToArray(),
            }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, keepResponse.StatusCode);
        var kept = await BodyAsync(keepResponse);
        Assert.Equal(0, kept.GetProperty("description_decision_count").GetInt32());
        var repeatBlocked = await SendAsync(Post($"{ReviewsPath}/{reviewId}/commit", Json(CommitBody(kept)), session: session));
        Assert.Equal(HttpStatusCode.BadRequest, repeatBlocked.StatusCode);
        Assert.Equal("duplicate_decision_required", await ErrorKindAsync(repeatBlocked));

        var keepAllResponse = await SendAsync(Patch(
            $"{ReviewsPath}/{reviewId}",
            Json(new
            {
                expected_review_version = Version(kept),
                decisions = new[]
                {
                    new
                    {
                        row_id = rows[0].GetProperty("row_id").GetGuid(),
                        within_file_group = rows[0].GetProperty("within_file_group").GetString(),
                        within_file_action = "keep_all",
                    },
                },
            }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, keepAllResponse.StatusCode);
        var resolved = await BodyAsync(keepAllResponse);
        var commit = await SendAsync(Post($"{ReviewsPath}/{reviewId}/commit", Json(CommitBody(resolved)), session: session));
        Assert.Equal(HttpStatusCode.Created, commit.StatusCode);
        Assert.Equal(2, (await BodyAsync(commit)).GetProperty("statement").GetProperty("imported_count").GetInt32());
        Assert.Equal(2L, await CountRowsAsync("transactions"));
    }

    [Fact]
    public async Task FnbChequeUnsupportedStatementsAreRefusedWithoutPersisting()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session, "Cheque");
        var options = Json(new
        {
            financial_account_id = accountId,
            source_kind = "fnb_cheque_pdf",
            start_date = "2025-12-11",
            end_date = "2026-01-10",
            currency = "ZAR",
            confirm_zar = true,
        });

        foreach (string variant in new[]
        {
            "missing-page",
            "missing-transactions",
            "missing-period",
            "bad-date",
            "bad-amount",
            "bad-totals",
            "dropped-row",
            "wrong-product",
            "unknown-line",
        })
        {
            var refused = await SendAsync(MultipartPost(
                ReviewsPath,
                FnbChequePdfFixture.BuildDecemberLike(variant),
                options,
                session: session));
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Equal("unsupported_layout", await ErrorKindAsync(refused));
        }

        var inspectRefused = await SendAsync(MultipartPost(
            InspectPath,
            FnbChequePdfFixture.BuildDecemberLike("bad-totals"),
            Json(new { financial_account_id = accountId, source_kind = "fnb_cheque_pdf", }),
            session: session));
        Assert.Equal(HttpStatusCode.BadRequest, inspectRefused.StatusCode);
        Assert.Equal("unsupported_layout", await ErrorKindAsync(inspectRefused));

        Assert.Equal(0L, await CountRowsAsync("import_reviews"));
        Assert.Equal(0L, await CountRowsAsync("statement_imports"));
        Assert.Equal(0L, await CountRowsAsync("transactions"));
    }

    [Fact]
    public async Task FnbChequeDescriptionEntryResolvesBlockingRowAndCommitsEnteredText()
    {
        var (session, customerId) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session, "Cheque");
        var start = new DateOnly(2026, 4, 11);
        var end = new DateOnly(2026, 5, 11);
        var spec = new FnbChequePdfFixture.FnbChequeStatementSpec(
            start,
            end,
            end,
            [new FnbChequePdfFixture.FnbChequeRowSpec("01 May", null, null, -10_000)]);
        var review = await PrepareAsync(session, accountId, FnbChequePdfFixture.Build(spec), start, end, "fnb_cheque_pdf");
        var summary = Summary(review);
        var reviewId = summary.GetProperty("id").GetGuid();
        Assert.Equal(1, summary.GetProperty("description_decision_count").GetInt32());
        var initialRow = Assert.Single(Rows(review));
        Assert.Equal("No description", initialRow.GetProperty("description").GetString());
        Assert.Equal(JsonValueKind.Null, initialRow.GetProperty("entered_description").ValueKind);

        var blocked = await SendAsync(Post($"{ReviewsPath}/{reviewId}/commit", Json(CommitBody(review)), session: session));
        Assert.Equal(HttpStatusCode.BadRequest, blocked.StatusCode);
        Assert.Equal("description_decision_required", await ErrorKindAsync(blocked));

        var patchedResponse = await SendAsync(Patch(
            $"{ReviewsPath}/{reviewId}",
            Json(new
            {
                expected_review_version = Version(review),
                decisions = new[]
                {
                    new
                    {
                        row_id = initialRow.GetProperty("row_id").GetGuid(),
                        description = "  Synthetic \n  Shop  ",
                    },
                },
            }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, patchedResponse.StatusCode);
        var patched = await BodyAsync(patchedResponse);
        Assert.Equal(0, patched.GetProperty("description_decision_count").GetInt32());

        var reread = await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{reviewId}", session: session)));
        Assert.Equal(0, reread.GetProperty("summary").GetProperty("description_decision_count").GetInt32());
        var enteredRow = Assert.Single(Rows(reread));
        Assert.Equal("Synthetic Shop", enteredRow.GetProperty("description").GetString());
        Assert.Equal("Synthetic Shop", enteredRow.GetProperty("entered_description").GetString());
        Assert.Equal(string.Empty, enteredRow.GetProperty("raw_values").GetProperty("description").GetString());
        Assert.False(enteredRow.GetProperty("keep_without_description").GetBoolean());
        Assert.Contains(ValidationCodes.DescriptionUnavailable, RowWarnings(enteredRow));

        var commit = await SendAsync(Post($"{ReviewsPath}/{reviewId}/commit", Json(CommitBody(patched)), session: session));
        Assert.Equal(HttpStatusCode.Created, commit.StatusCode);
        Assert.Equal(1L, await CountRowsAsync("transactions"));
        Assert.Equal(
            "Synthetic Shop",
            await StringScalarAsync($"SELECT description FROM transactions WHERE customer_id = '{customerId}'"));
    }

    [Fact]
    public async Task FnbChequeDescriptionEntryCanBeClearedAndRestoresExtractedFallback()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session, "Cheque");
        var start = new DateOnly(2026, 4, 11);
        var end = new DateOnly(2026, 5, 11);
        var spec = new FnbChequePdfFixture.FnbChequeStatementSpec(
            start,
            end,
            end,
            [new FnbChequePdfFixture.FnbChequeRowSpec("02 May", null, "SYNTHCARD 02 May", -11_000)]);
        var review = await PrepareAsync(session, accountId, FnbChequePdfFixture.Build(spec), start, end, "fnb_cheque_pdf");
        var reviewId = Summary(review).GetProperty("id").GetGuid();
        var initialRow = Assert.Single(Rows(review));
        Assert.Equal("SYNTHCARD 02 May", initialRow.GetProperty("description").GetString());
        Assert.Equal(JsonValueKind.Null, initialRow.GetProperty("entered_description").ValueKind);

        var enteredResponse = await SendAsync(Patch(
            $"{ReviewsPath}/{reviewId}",
            Json(new
            {
                expected_review_version = Version(review),
                decisions = new[]
                {
                    new
                    {
                        row_id = initialRow.GetProperty("row_id").GetGuid(),
                        description = "Synthetic purchase",
                    },
                },
            }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, enteredResponse.StatusCode);
        var enteredSummary = await BodyAsync(enteredResponse);
        Assert.Equal(0, enteredSummary.GetProperty("description_decision_count").GetInt32());
        var enteredReread = await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{reviewId}", session: session)));
        var enteredRow = Assert.Single(Rows(enteredReread));
        Assert.Equal("Synthetic purchase", enteredRow.GetProperty("description").GetString());
        Assert.Equal("Synthetic purchase", enteredRow.GetProperty("entered_description").GetString());

        var clearedResponse = await SendAsync(Patch(
            $"{ReviewsPath}/{reviewId}",
            Json(new
            {
                expected_review_version = enteredSummary.GetProperty("version").GetInt32(),
                decisions = new[]
                {
                    new
                    {
                        row_id = initialRow.GetProperty("row_id").GetGuid(),
                        description = "   ",
                    },
                },
            }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, clearedResponse.StatusCode);
        var clearedSummary = await BodyAsync(clearedResponse);
        Assert.Equal(1, clearedSummary.GetProperty("description_decision_count").GetInt32());

        var clearedReread = await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{reviewId}", session: session)));
        Assert.Equal(1, clearedReread.GetProperty("summary").GetProperty("description_decision_count").GetInt32());
        var clearedRow = Assert.Single(Rows(clearedReread));
        Assert.Equal("SYNTHCARD 02 May", clearedRow.GetProperty("description").GetString());
        Assert.Equal(JsonValueKind.Null, clearedRow.GetProperty("entered_description").ValueKind);

        var blocked = await SendAsync(Post(
            $"{ReviewsPath}/{reviewId}/commit",
            Json(new
            {
                expected_review_version = clearedSummary.GetProperty("version").GetInt32(),
                confirmed_summary_hash = clearedSummary.GetProperty("summary_hash").GetString(),
            }),
            session: session));
        Assert.Equal(HttpStatusCode.BadRequest, blocked.StatusCode);
        Assert.Equal("description_decision_required", await ErrorKindAsync(blocked));
    }

    [Fact]
    public async Task DescriptionEntryRejectsUnaffectedRowsAndOverlongText()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session, "Cheque");
        var start = new DateOnly(2026, 4, 11);
        var end = new DateOnly(2026, 5, 11);
        var readable = new FnbChequePdfFixture.FnbChequeStatementSpec(
            start,
            end,
            end,
            [new FnbChequePdfFixture.FnbChequeRowSpec("03 May", "Synthetic Readable", null, -12_000)]);
        var readableReview = await PrepareAsync(session, accountId, FnbChequePdfFixture.Build(readable), start, end, "fnb_cheque_pdf");
        var readableRow = Assert.Single(Rows(readableReview));
        var rejected = await SendAsync(Patch(
            $"{ReviewsPath}/{Summary(readableReview).GetProperty("id").GetGuid()}",
            Json(new
            {
                expected_review_version = Version(readableReview),
                decisions = new[]
                {
                    new
                    {
                        row_id = readableRow.GetProperty("row_id").GetGuid(),
                        description = "Changed",
                    },
                },
            }),
            session: session));
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Equal("invalid_request", await ErrorKindAsync(rejected));

        var unreadable = new FnbChequePdfFixture.FnbChequeStatementSpec(
            start,
            end,
            end,
            [new FnbChequePdfFixture.FnbChequeRowSpec("04 May", null, null, -13_000)]);
        var unreadableReview = await PrepareAsync(session, accountId, FnbChequePdfFixture.Build(unreadable), start, end, "fnb_cheque_pdf");
        var unreadableRow = Assert.Single(Rows(unreadableReview));
        var overlong = await SendAsync(Patch(
            $"{ReviewsPath}/{Summary(unreadableReview).GetProperty("id").GetGuid()}",
            Json(new
            {
                expected_review_version = Version(unreadableReview),
                decisions = new[]
                {
                    new
                    {
                        row_id = unreadableRow.GetProperty("row_id").GetGuid(),
                        description = new string('a', 4_097),
                    },
                },
            }),
            session: session));
        Assert.Equal(HttpStatusCode.BadRequest, overlong.StatusCode);
        Assert.Equal("invalid_request", await ErrorKindAsync(overlong));
    }

    [Fact]
    public async Task ClearingAnEnteredDescriptionRestoresTrueBlankIdentityAndKeepsLiteralTextDistinct()
    {
        var (session, _) = await NewCustomerAsync();
        var blankAccount = await CreateAccountAsync(session, "Cheque blank");
        var literalAccount = await CreateAccountAsync(session, "Cheque literal");
        var neverEditedAccount = await CreateAccountAsync(session, "Cheque never edited");
        var start = new DateOnly(2026, 4, 11);
        var end = new DateOnly(2026, 5, 11);

        var blankSpec = new FnbChequePdfFixture.FnbChequeStatementSpec(
            start,
            end,
            end,
            [new FnbChequePdfFixture.FnbChequeRowSpec("01 May", null, null, -10_000)]);
        var blankReview = await PrepareAsync(session, blankAccount, FnbChequePdfFixture.Build(blankSpec), start, end, "fnb_cheque_pdf");
        var blankId = Summary(blankReview).GetProperty("id").GetGuid();
        var blankRow = Assert.Single(Rows(blankReview));
        Assert.Equal(string.Empty, blankRow.GetProperty("raw_values").GetProperty("description").GetString());

        var enter = await SendAsync(Patch(
            $"{ReviewsPath}/{blankId}",
            Json(new
            {
                expected_review_version = Version(blankReview),
                decisions = new[]
                {
                    new { row_id = blankRow.GetProperty("row_id").GetGuid(), description = "Temporary custom" },
                },
            }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, enter.StatusCode);
        var entered = await BodyAsync(enter);

        var clear = await SendAsync(Patch(
            $"{ReviewsPath}/{blankId}",
            Json(new
            {
                expected_review_version = entered.GetProperty("version").GetInt32(),
                decisions = new[]
                {
                    new
                    {
                        row_id = blankRow.GetProperty("row_id").GetGuid(),
                        description = "   ",
                        keep_without_description = true,
                    },
                },
            }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, clear.StatusCode);
        var cleared = await BodyAsync(clear);
        var clearedReview = await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{blankId}", session: session)));
        var clearedRow = Assert.Single(Rows(clearedReview));
        Assert.Equal("No description", clearedRow.GetProperty("description").GetString());
        Assert.Equal(JsonValueKind.Null, clearedRow.GetProperty("entered_description").ValueKind);
        Assert.True(clearedRow.GetProperty("keep_without_description").GetBoolean());
        Assert.Equal(0, cleared.GetProperty("description_decision_count").GetInt32());

        var blankCommit = await SendAsync(Post($"{ReviewsPath}/{blankId}/commit", Json(CommitBody(cleared)), session: session));
        Assert.Equal(HttpStatusCode.Created, blankCommit.StatusCode);
        string blankIdentity = (await StringScalarAsync("SELECT identity_key FROM transactions ORDER BY created_at DESC LIMIT 1"))!;
        Assert.Equal(string.Empty, await StringScalarAsync("SELECT normalized_description FROM transactions ORDER BY created_at DESC LIMIT 1"));
        Assert.Equal("No description", await StringScalarAsync("SELECT description FROM transactions ORDER BY created_at DESC LIMIT 1"));

        var literalSpec = new FnbChequePdfFixture.FnbChequeStatementSpec(
            start,
            end,
            end,
            [new FnbChequePdfFixture.FnbChequeRowSpec("01 May", null, "No description", -10_000)]);
        var literalReview = await PrepareAsync(session, literalAccount, FnbChequePdfFixture.Build(literalSpec), start, end, "fnb_cheque_pdf");
        var literalId = Summary(literalReview).GetProperty("id").GetGuid();
        var literalRow = Assert.Single(Rows(literalReview));
        Assert.Equal("No description", literalRow.GetProperty("description").GetString());
        Assert.Equal("No description", literalRow.GetProperty("raw_values").GetProperty("description").GetString());

        var literalEnter = await SendAsync(Patch(
            $"{ReviewsPath}/{literalId}",
            Json(new
            {
                expected_review_version = Version(literalReview),
                decisions = new[]
                {
                    new { row_id = literalRow.GetProperty("row_id").GetGuid(), description = "Temporary custom" },
                },
            }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, literalEnter.StatusCode);
        var literalEntered = await BodyAsync(literalEnter);
        var literalClear = await SendAsync(Patch(
            $"{ReviewsPath}/{literalId}",
            Json(new
            {
                expected_review_version = literalEntered.GetProperty("version").GetInt32(),
                decisions = new[]
                {
                    new
                    {
                        row_id = literalRow.GetProperty("row_id").GetGuid(),
                        description = "   ",
                        keep_without_description = true,
                    },
                },
            }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, literalClear.StatusCode);
        var literalCleared = await BodyAsync(literalClear);
        var literalCommit = await SendAsync(Post($"{ReviewsPath}/{literalId}/commit", Json(CommitBody(literalCleared)), session: session));
        Assert.Equal(HttpStatusCode.Created, literalCommit.StatusCode);
        Assert.Equal("No description", await StringScalarAsync("SELECT description FROM transactions ORDER BY created_at DESC LIMIT 1"));
        Assert.Equal("no description", await StringScalarAsync("SELECT normalized_description FROM transactions ORDER BY created_at DESC LIMIT 1"));
        string literalIdentity = (await StringScalarAsync("SELECT identity_key FROM transactions ORDER BY created_at DESC LIMIT 1"))!;
        Assert.NotEqual(blankIdentity, literalIdentity);

        var neverSpec = new FnbChequePdfFixture.FnbChequeStatementSpec(
            start,
            end,
            end,
            [new FnbChequePdfFixture.FnbChequeRowSpec("01 May", null, null, -10_000)]);
        var neverReview = await PrepareAsync(session, neverEditedAccount, FnbChequePdfFixture.Build(neverSpec), start, end, "fnb_cheque_pdf");
        var neverRow = Assert.Single(Rows(neverReview));
        var neverKeep = await SendAsync(Patch(
            $"{ReviewsPath}/{Summary(neverReview).GetProperty("id").GetGuid()}",
            Json(new
            {
                expected_review_version = Version(neverReview),
                decisions = new[]
                {
                    new { row_id = neverRow.GetProperty("row_id").GetGuid(), keep_without_description = true },
                },
            }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, neverKeep.StatusCode);
        var neverKept = await BodyAsync(neverKeep);
        var neverCommit = await SendAsync(Post(
            $"{ReviewsPath}/{Summary(neverReview).GetProperty("id").GetGuid()}/commit",
            Json(CommitBody(neverKept)),
            session: session));
        Assert.Equal(HttpStatusCode.Created, neverCommit.StatusCode);
        string neverIdentity = (await StringScalarAsync("SELECT identity_key FROM transactions ORDER BY created_at DESC LIMIT 1"))!;
        Assert.Equal(blankIdentity, neverIdentity);
        Assert.Equal(string.Empty, await StringScalarAsync("SELECT normalized_description FROM transactions ORDER BY created_at DESC LIMIT 1"));
    }

    [Fact]
    public async Task FnbChequeUnreadableFirstThenReadableRequiresExplicitResolution()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session, "Cheque");
        var start = new DateOnly(2026, 4, 11);
        var end = new DateOnly(2026, 5, 11);
        var firstSpec = new FnbChequePdfFixture.FnbChequeStatementSpec(
            start,
            end,
            end,
            [
                new FnbChequePdfFixture.FnbChequeRowSpec("01 May", null, "SYNTHCARD 01 May", -10_000),
                new FnbChequePdfFixture.FnbChequeRowSpec("02 May", "Synthetic Keep", null, -20_000),
            ]);
        var first = await PrepareAsync(session, accountId, FnbChequePdfFixture.Build(firstSpec), start, end, "fnb_cheque_pdf");
        var firstRows = Rows(first);
        var firstUnreadable = firstRows.Single(row => RowWarnings(row).Contains(ValidationCodes.DescriptionUnavailable));
        var firstKeep = await SendAsync(Patch(
            $"{ReviewsPath}/{Summary(first).GetProperty("id").GetGuid()}",
            Json(new
            {
                expected_review_version = Version(first),
                decisions = new[]
                {
                    new { row_id = firstUnreadable.GetProperty("row_id").GetGuid(), keep_without_description = true },
                },
            }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, firstKeep.StatusCode);
        var firstKept = await BodyAsync(firstKeep);
        var firstCommit = await SendAsync(Post($"{ReviewsPath}/{Summary(first).GetProperty("id").GetGuid()}/commit", Json(CommitBody(firstKept)), session: session));
        Assert.Equal(HttpStatusCode.Created, firstCommit.StatusCode);
        Assert.Equal(2L, await CountRowsAsync("transactions"));

        var secondSpec = new FnbChequePdfFixture.FnbChequeStatementSpec(
            start,
            end,
            end,
            [
                new FnbChequePdfFixture.FnbChequeRowSpec("01 May", "Synthetic Readable Now", null, -10_000),
                new FnbChequePdfFixture.FnbChequeRowSpec("03 May", "Synthetic Other Row", null, -30_000),
            ]);
        var second = await PrepareAsync(session, accountId, FnbChequePdfFixture.Build(secondSpec), start, end, "fnb_cheque_pdf");
        var secondSummary = Summary(second);
        Assert.Equal(1, secondSummary.GetProperty("ambiguous_match_pending_count").GetInt32());
        var target = Rows(second).Single(row => row.GetProperty("description").GetString() == "Synthetic Readable Now");
        Assert.Contains("ambiguous_description_match", target.GetProperty("duplicate_reasons").EnumerateArray().Select(item => item.GetString()));
        Assert.Contains(true, target.GetProperty("near_candidates").EnumerateArray().Select(item => item.GetProperty("existing_description_unavailable").GetBoolean()));
        var secondId = secondSummary.GetProperty("id").GetGuid();
        var blocked = await SendAsync(Post($"{ReviewsPath}/{secondId}/commit", Json(CommitBody(second)), session: session));
        Assert.Equal(HttpStatusCode.BadRequest, blocked.StatusCode);
        Assert.Equal("duplicate_decision_required", await ErrorKindAsync(blocked));
        Assert.Equal(2L, await CountRowsAsync("transactions"));
        Assert.Equal(1L, await CountRowsAsync("statement_imports"));

        var skipResponse = await SendAsync(Patch(
            $"{ReviewsPath}/{secondId}",
            Json(new
            {
                expected_review_version = Version(second),
                decisions = new[]
                {
                    new { row_id = target.GetProperty("row_id").GetGuid(), skip = true },
                },
            }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, skipResponse.StatusCode);
        var skipped = await BodyAsync(skipResponse);
        Assert.Equal(0, skipped.GetProperty("ambiguous_match_pending_count").GetInt32());
        var commit = await SendAsync(Post($"{ReviewsPath}/{secondId}/commit", Json(CommitBody(skipped)), session: session));
        Assert.Equal(HttpStatusCode.Created, commit.StatusCode);
        Assert.Equal(3L, await CountRowsAsync("transactions"));
        Assert.Equal(2L, await CountRowsAsync("statement_imports"));
    }

    [Fact]
    public async Task FnbChequeReadableFirstThenUnreadableRequiresResolutionIncludingSecondaryOnly()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session, "Cheque");
        var start = new DateOnly(2026, 4, 11);
        var end = new DateOnly(2026, 5, 11);
        var firstSpec = new FnbChequePdfFixture.FnbChequeStatementSpec(
            start,
            end,
            end,
            [new FnbChequePdfFixture.FnbChequeRowSpec("01 May", "Synthetic Readable Original", null, -10_000)]);
        var first = await PrepareAsync(session, accountId, FnbChequePdfFixture.Build(firstSpec), start, end, "fnb_cheque_pdf");
        var firstCommit = await SendAsync(Post($"{ReviewsPath}/{Summary(first).GetProperty("id").GetGuid()}/commit", Json(CommitBody(first)), session: session));
        Assert.Equal(HttpStatusCode.Created, firstCommit.StatusCode);
        Assert.Equal(1L, await CountRowsAsync("transactions"));

        var secondSpec = new FnbChequePdfFixture.FnbChequeStatementSpec(
            start,
            end,
            end,
            [new FnbChequePdfFixture.FnbChequeRowSpec("01 May", null, null, -10_000)]);
        var second = await PrepareAsync(session, accountId, FnbChequePdfFixture.Build(secondSpec), start, end, "fnb_cheque_pdf");
        var secondSummary = Summary(second);
        Assert.Equal(1, secondSummary.GetProperty("ambiguous_match_pending_count").GetInt32());
        var secondId = secondSummary.GetProperty("id").GetGuid();
        var row = Assert.Single(Rows(second));
        Assert.Contains("ambiguous_description_match", row.GetProperty("duplicate_reasons").EnumerateArray().Select(item => item.GetString()));

        var keepResponse = await SendAsync(Patch(
            $"{ReviewsPath}/{secondId}",
            Json(new
            {
                expected_review_version = Version(second),
                decisions = new[]
                {
                    new { row_id = row.GetProperty("row_id").GetGuid(), keep_without_description = true },
                },
            }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, keepResponse.StatusCode);
        var kept = await BodyAsync(keepResponse);
        Assert.Equal(1, kept.GetProperty("ambiguous_match_pending_count").GetInt32());
        var blocked = await SendAsync(Post($"{ReviewsPath}/{secondId}/commit", Json(CommitBody(kept)), session: session));
        Assert.Equal(HttpStatusCode.BadRequest, blocked.StatusCode);
        Assert.Equal("duplicate_decision_required", await ErrorKindAsync(blocked));
        Assert.Equal(1L, await CountRowsAsync("transactions"));

        var includeResponse = await SendAsync(Patch(
            $"{ReviewsPath}/{secondId}",
            Json(new
            {
                expected_review_version = kept.GetProperty("version").GetInt32(),
                decisions = new[]
                {
                    new { row_id = row.GetProperty("row_id").GetGuid(), @override = true },
                },
            }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, includeResponse.StatusCode);
        var included = await BodyAsync(includeResponse);
        Assert.Equal(0, included.GetProperty("ambiguous_match_pending_count").GetInt32());
        var commit = await SendAsync(Post($"{ReviewsPath}/{secondId}/commit", Json(CommitBody(included)), session: session));
        Assert.Equal(HttpStatusCode.Created, commit.StatusCode);
        Assert.Equal(2L, await CountRowsAsync("transactions"));
    }

    [Fact]
    public async Task FnbChequeReadableCopyCanReplaceExistingCustomDescription()
    {
        var (session, customerId) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session, "Cheque");
        var start = new DateOnly(2026, 4, 11);
        var end = new DateOnly(2026, 5, 11);
        var firstSpec = new FnbChequePdfFixture.FnbChequeStatementSpec(
            start,
            end,
            end,
            [new FnbChequePdfFixture.FnbChequeRowSpec("01 May", null, "SYNTHCARD 01 May", -10_000)]);
        var first = await PrepareAsync(session, accountId, FnbChequePdfFixture.Build(firstSpec), start, end, "fnb_cheque_pdf");
        var firstRow = Assert.Single(Rows(first));
        var keep = await SendAsync(Patch(
            $"{ReviewsPath}/{Summary(first).GetProperty("id").GetGuid()}",
            Json(new
            {
                expected_review_version = Version(first),
                decisions = new[]
                {
                    new { row_id = firstRow.GetProperty("row_id").GetGuid(), keep_without_description = true },
                },
            }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, keep.StatusCode);
        var kept = await BodyAsync(keep);
        var firstCommit = await SendAsync(Post($"{ReviewsPath}/{Summary(first).GetProperty("id").GetGuid()}/commit", Json(CommitBody(kept)), session: session));
        Assert.Equal(HttpStatusCode.Created, firstCommit.StatusCode);
        Guid existingTransactionId = Guid.Parse((await StringScalarAsync("SELECT id::text FROM transactions LIMIT 1"))!);
        string categoryBefore = (await StringScalarAsync("SELECT category_id::text FROM transactions LIMIT 1"))!;
        var tagResponse = await SendAsync(Post("/v1/finance/merchant-tags", Json(new { display_name = "Preserved tag" }), session: session));
        Assert.Equal(HttpStatusCode.Created, tagResponse.StatusCode);
        Guid tagId = (await BodyAsync(tagResponse)).GetProperty("id").GetGuid();
        await ExecuteSqlAsync($"""
            INSERT INTO transaction_merchant_tags (customer_id, transaction_id, merchant_tag_id, assigned_at)
            VALUES ('{customerId}', '{existingTransactionId}', '{tagId}', NOW());
            """);
        string oldIdentity = (await StringScalarAsync("SELECT identity_key FROM transactions LIMIT 1"))!;
        Assert.Equal("synthcard 01 may", await StringScalarAsync("SELECT normalized_description FROM transactions LIMIT 1"));

        var secondSpec = new FnbChequePdfFixture.FnbChequeStatementSpec(
            start,
            end,
            end,
            [new FnbChequePdfFixture.FnbChequeRowSpec("01 May", "Synthetic Readable Now", null, -10_000)]);
        var second = await PrepareAsync(session, accountId, FnbChequePdfFixture.Build(secondSpec), start, end, "fnb_cheque_pdf");
        var secondId = Summary(second).GetProperty("id").GetGuid();
        var row = Assert.Single(Rows(second));
        var candidate = row.GetProperty("near_candidates").EnumerateArray()
            .Single(item => item.GetProperty("source").GetString() == "existing");
        Assert.True(candidate.GetProperty("existing_description_unavailable").GetBoolean());

        var replaceResponse = await SendAsync(Patch(
            $"{ReviewsPath}/{secondId}",
            Json(new
            {
                expected_review_version = Version(second),
                decisions = new[]
                {
                    new
                    {
                        row_id = row.GetProperty("row_id").GetGuid(),
                        replace_existing_description = true,
                        replace_transaction_id = candidate.GetProperty("candidate_id").GetGuid(),
                    },
                },
            }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, replaceResponse.StatusCode);
        var replaced = await BodyAsync(replaceResponse);
        Assert.Equal(0, replaced.GetProperty("ambiguous_match_pending_count").GetInt32());
        var commit = await SendAsync(Post($"{ReviewsPath}/{secondId}/commit", Json(CommitBody(replaced)), session: session));
        Assert.Equal(HttpStatusCode.Created, commit.StatusCode);
        Assert.Equal(1L, await CountRowsAsync("transactions"));
        Assert.Equal("Synthetic Readable Now", await StringScalarAsync("SELECT description FROM transactions LIMIT 1"));
        Assert.Equal("synthetic readable now", await StringScalarAsync("SELECT normalized_description FROM transactions LIMIT 1"));
        Assert.Equal("false", await StringScalarAsync("SELECT description_unavailable::text FROM transactions LIMIT 1"));
        Assert.NotEqual(oldIdentity, (await StringScalarAsync("SELECT identity_key FROM transactions LIMIT 1"))!);
        Assert.Equal(categoryBefore, await StringScalarAsync("SELECT category_id::text FROM transactions LIMIT 1"));
        Assert.Equal(1L, await CountWhereAsync("transaction_merchant_tags", $"transaction_id = '{existingTransactionId}' AND merchant_tag_id = '{tagId}'"));

        var replay = await SendAsync(Post($"{ReviewsPath}/{secondId}/commit", Json(CommitBody(replaced)), session: session));
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.True((await BodyAsync(replay)).GetProperty("replayed").GetBoolean());
        Assert.Equal(1L, await CountRowsAsync("transactions"));
    }

    [Fact]
    public async Task FnbChequeReadableNearMatchesStayWarningsAndDoNotBlock()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session, "Cheque");
        var start = new DateOnly(2026, 4, 11);
        var end = new DateOnly(2026, 5, 11);
        var firstSpec = new FnbChequePdfFixture.FnbChequeStatementSpec(
            start,
            end,
            end,
            [new FnbChequePdfFixture.FnbChequeRowSpec("01 May", "Synthetic Readable Alpha", null, -10_000)]);
        var first = await PrepareAsync(session, accountId, FnbChequePdfFixture.Build(firstSpec), start, end, "fnb_cheque_pdf");
        var firstCommit = await SendAsync(Post($"{ReviewsPath}/{Summary(first).GetProperty("id").GetGuid()}/commit", Json(CommitBody(first)), session: session));
        Assert.Equal(HttpStatusCode.Created, firstCommit.StatusCode);

        var secondSpec = new FnbChequePdfFixture.FnbChequeStatementSpec(
            start,
            end,
            end,
            [new FnbChequePdfFixture.FnbChequeRowSpec("01 May", "Synthetic Readable Beta", null, -10_000)]);
        var second = await PrepareAsync(session, accountId, FnbChequePdfFixture.Build(secondSpec), start, end, "fnb_cheque_pdf");
        Assert.Equal(0, Summary(second).GetProperty("ambiguous_match_pending_count").GetInt32());
        Assert.Equal(1, Summary(second).GetProperty("possible_duplicate_count").GetInt32());
        var commit = await SendAsync(Post($"{ReviewsPath}/{Summary(second).GetProperty("id").GetGuid()}/commit", Json(CommitBody(second)), session: session));
        Assert.Equal(HttpStatusCode.Created, commit.StatusCode);
        Assert.Equal(2L, await CountRowsAsync("transactions"));
    }

    [Fact]
    public async Task FnbChequeReplacementRequiresMatchingProfileAndExactCandidate()
    {
        var (session, customerId) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session, "Cheque mixed");
        var categories = await BodyAsync(await SendAsync(Get("/v1/finance/categories", session: session)));
        Guid categoryId = categories.GetProperty("categories").EnumerateArray()
            .First(item => item.GetProperty("display_name").GetString() == "Groceries")
            .GetProperty("id").GetGuid();
        Guid cardStatementId = Guid.NewGuid();
        Guid chequeStatementId = Guid.NewGuid();
        Guid cardTransactionId = Guid.NewGuid();
        Guid chequeTransactionId = Guid.NewGuid();
        await ExecuteSqlAsync($"""
            INSERT INTO statement_imports (
                id, customer_id, financial_account_id, source_type, statement_label,
                statement_fingerprint, start_date, end_date, created_at, updated_at)
            VALUES
                ('{cardStatementId}', '{customerId}', '{accountId}', 'fnb_credit_card_pdf', 'Card seed',
                 'seed-card-fingerprint', DATE '2026-04-11', DATE '2026-05-11', NOW(), NOW()),
                ('{chequeStatementId}', '{customerId}', '{accountId}', 'fnb_cheque_pdf', 'Cheque seed',
                 'seed-cheque-fingerprint', DATE '2026-04-11', DATE '2026-05-11', NOW(), NOW());
            INSERT INTO transactions (
                id, customer_id, financial_account_id, statement_import_id, transaction_date,
                description, normalized_description, amount, category_id, source_type,
                source_row_number, identity_key, occurrence_index, description_unavailable,
                description_provenance, created_at, updated_at)
            VALUES
                ('{cardTransactionId}', '{customerId}', '{accountId}', '{cardStatementId}', DATE '2026-05-01',
                 'SYNTHCARD CARD 01 May', 'synthcard card 01 may', -100.00, '{categoryId}', 'fnb_credit_card_pdf',
                 1, 'seed-card-identity', 1, TRUE, 'unavailable', NOW(), NOW()),
                ('{chequeTransactionId}', '{customerId}', '{accountId}', '{chequeStatementId}', DATE '2026-05-01',
                 'SYNTHCARD CHEQUE 01 May', 'synthcard cheque 01 may', -100.00, '{categoryId}', 'fnb_cheque_pdf',
                 1, 'seed-cheque-identity', 1, TRUE, 'unavailable', NOW(), NOW());
            """);

        var start = new DateOnly(2026, 4, 11);
        var end = new DateOnly(2026, 5, 11);
        var spec = new FnbChequePdfFixture.FnbChequeStatementSpec(
            start,
            end,
            end,
            [new FnbChequePdfFixture.FnbChequeRowSpec("01 May", "Synthetic Readable Now", null, -10_000)]);
        var review = await PrepareAsync(session, accountId, FnbChequePdfFixture.Build(spec), start, end, "fnb_cheque_pdf");
        var reviewId = Summary(review).GetProperty("id").GetGuid();
        var row = Assert.Single(Rows(review));
        JsonElement[] candidates = row.GetProperty("near_candidates").EnumerateArray().ToArray();
        JsonElement cardCandidate = candidates.Single(candidate =>
            candidate.GetProperty("description").GetString() == "SYNTHCARD CARD 01 May");
        JsonElement chequeCandidate = candidates.Single(candidate =>
            candidate.GetProperty("description").GetString() == "SYNTHCARD CHEQUE 01 May");
        Assert.DoesNotContain("ambiguous_description_match", cardCandidate.GetProperty("reasons").EnumerateArray().Select(item => item.GetString()));
        Assert.Contains("ambiguous_description_match", chequeCandidate.GetProperty("reasons").EnumerateArray().Select(item => item.GetString()));

        var wrong = await SendAsync(Patch(
            $"{ReviewsPath}/{reviewId}",
            Json(new
            {
                expected_review_version = Version(review),
                decisions = new[]
                {
                    new
                    {
                        row_id = row.GetProperty("row_id").GetGuid(),
                        replace_existing_description = true,
                        replace_transaction_id = cardCandidate.GetProperty("candidate_id").GetGuid(),
                    },
                },
            }),
            session: session));
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        Assert.Equal("invalid_request", await ErrorKindAsync(wrong));
        Assert.Equal("SYNTHCARD CARD 01 May", await StringScalarAsync($"SELECT description FROM transactions WHERE id = '{cardTransactionId}'"));
        var afterWrong = await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{reviewId}", session: session)));
        Assert.Equal(JsonValueKind.Null, Assert.Single(Rows(afterWrong)).GetProperty("replace_transaction_id").ValueKind);

        var correct = await SendAsync(Patch(
            $"{ReviewsPath}/{reviewId}",
            Json(new
            {
                expected_review_version = Version(review),
                decisions = new[]
                {
                    new
                    {
                        row_id = row.GetProperty("row_id").GetGuid(),
                        replace_existing_description = true,
                        replace_transaction_id = chequeCandidate.GetProperty("candidate_id").GetGuid(),
                    },
                },
            }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, correct.StatusCode);
        var replaced = await BodyAsync(correct);
        var commit = await SendAsync(Post($"{ReviewsPath}/{reviewId}/commit", Json(CommitBody(replaced)), session: session));
        Assert.Equal(HttpStatusCode.Created, commit.StatusCode);
        Assert.Equal(2L, await CountRowsAsync("transactions"));
        Assert.Equal("SYNTHCARD CARD 01 May", await StringScalarAsync($"SELECT description FROM transactions WHERE id = '{cardTransactionId}'"));
        Assert.Equal("true", await StringScalarAsync($"SELECT description_unavailable::text FROM transactions WHERE id = '{cardTransactionId}'"));
        Assert.Equal("Synthetic Readable Now", await StringScalarAsync($"SELECT description FROM transactions WHERE id = '{chequeTransactionId}'"));
        Assert.Equal("false", await StringScalarAsync($"SELECT description_unavailable::text FROM transactions WHERE id = '{chequeTransactionId}'"));
    }

    [Fact]
    public async Task RefreshClearsReplacementAfterTargetDeletion()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session, "Cheque refresh deleted");
        var start = new DateOnly(2026, 4, 11);
        var end = new DateOnly(2026, 5, 11);
        var firstSpec = new FnbChequePdfFixture.FnbChequeStatementSpec(
            start,
            end,
            end,
            [new FnbChequePdfFixture.FnbChequeRowSpec("01 May", null, null, -10_000)]);
        var first = await PrepareAsync(session, accountId, FnbChequePdfFixture.Build(firstSpec), start, end, "fnb_cheque_pdf");
        var firstId = Summary(first).GetProperty("id").GetGuid();
        var firstRow = Assert.Single(Rows(first));
        var keep = await SendAsync(Patch(
            $"{ReviewsPath}/{firstId}",
            Json(new
            {
                expected_review_version = Version(first),
                decisions = new[]
                {
                    new { row_id = firstRow.GetProperty("row_id").GetGuid(), keep_without_description = true },
                },
            }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, keep.StatusCode);
        var kept = await BodyAsync(keep);
        var firstCommit = await SendAsync(Post($"{ReviewsPath}/{firstId}/commit", Json(CommitBody(kept)), session: session));
        Assert.Equal(HttpStatusCode.Created, firstCommit.StatusCode);
        Guid targetId = Guid.Parse((await StringScalarAsync("SELECT id::text FROM transactions LIMIT 1"))!);

        var secondSpec = new FnbChequePdfFixture.FnbChequeStatementSpec(
            start,
            end,
            end,
            [new FnbChequePdfFixture.FnbChequeRowSpec("01 May", "Synthetic Readable Now", null, -10_000)]);
        var second = await PrepareAsync(session, accountId, FnbChequePdfFixture.Build(secondSpec), start, end, "fnb_cheque_pdf");
        var secondId = Summary(second).GetProperty("id").GetGuid();
        var secondRow = Assert.Single(Rows(second));
        var select = await SendAsync(Patch(
            $"{ReviewsPath}/{secondId}",
            Json(new
            {
                expected_review_version = Version(second),
                decisions = new[]
                {
                    new
                    {
                        row_id = secondRow.GetProperty("row_id").GetGuid(),
                        replace_existing_description = true,
                        replace_transaction_id = targetId,
                    },
                },
            }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, select.StatusCode);
        var selected = await BodyAsync(select);
        await ExecuteSqlAsync($"DELETE FROM transactions WHERE id = '{targetId}'");

        var refresh = await SendAsync(Post(
            $"{ReviewsPath}/{secondId}/refresh",
            Json(new { expected_review_version = selected.GetProperty("version").GetInt32() }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, refresh.StatusCode);
        var refreshed = await BodyAsync(refresh);
        Assert.Equal(0, refreshed.GetProperty("ambiguous_match_pending_count").GetInt32());
        var reread = await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{secondId}", session: session)));
        var refreshedRow = Assert.Single(Rows(reread));
        Assert.Equal(JsonValueKind.Null, refreshedRow.GetProperty("replace_transaction_id").ValueKind);
        var commit = await SendAsync(Post($"{ReviewsPath}/{secondId}/commit", Json(CommitBody(refreshed)), session: session));
        Assert.Equal(HttpStatusCode.Created, commit.StatusCode);
        Assert.Equal(1L, await CountRowsAsync("transactions"));
    }

    [Fact]
    public async Task RefreshClearsReplacementAfterCompetingReplacement()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session, "Cheque refresh competing");
        var start = new DateOnly(2026, 4, 11);
        var end = new DateOnly(2026, 5, 11);
        var firstSpec = new FnbChequePdfFixture.FnbChequeStatementSpec(
            start,
            end,
            end,
            [new FnbChequePdfFixture.FnbChequeRowSpec("01 May", null, null, -10_000)]);
        var first = await PrepareAsync(session, accountId, FnbChequePdfFixture.Build(firstSpec), start, end, "fnb_cheque_pdf");
        var firstId = Summary(first).GetProperty("id").GetGuid();
        var firstRow = Assert.Single(Rows(first));
        var keep = await SendAsync(Patch(
            $"{ReviewsPath}/{firstId}",
            Json(new
            {
                expected_review_version = Version(first),
                decisions = new[]
                {
                    new { row_id = firstRow.GetProperty("row_id").GetGuid(), keep_without_description = true },
                },
            }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, keep.StatusCode);
        var kept = await BodyAsync(keep);
        var firstCommit = await SendAsync(Post($"{ReviewsPath}/{firstId}/commit", Json(CommitBody(kept)), session: session));
        Assert.Equal(HttpStatusCode.Created, firstCommit.StatusCode);
        Guid targetId = Guid.Parse((await StringScalarAsync("SELECT id::text FROM transactions LIMIT 1"))!);

        var readableSpec = new FnbChequePdfFixture.FnbChequeStatementSpec(
            start,
            end,
            end,
            [new FnbChequePdfFixture.FnbChequeRowSpec("01 May", "Synthetic Readable Now", null, -10_000)]);
        var reviewA = await PrepareAsync(session, accountId, FnbChequePdfFixture.Build(readableSpec), start, end, "fnb_cheque_pdf");
        var reviewB = await PrepareAsync(session, accountId, FnbChequePdfFixture.Build(readableSpec), start, end, "fnb_cheque_pdf");
        var idA = Summary(reviewA).GetProperty("id").GetGuid();
        var idB = Summary(reviewB).GetProperty("id").GetGuid();
        var rowA = Assert.Single(Rows(reviewA));
        var rowB = Assert.Single(Rows(reviewB));
        var selectA = await SendAsync(Patch(
            $"{ReviewsPath}/{idA}",
            Json(new
            {
                expected_review_version = Version(reviewA),
                decisions = new[]
                {
                    new
                    {
                        row_id = rowA.GetProperty("row_id").GetGuid(),
                        replace_existing_description = true,
                        replace_transaction_id = targetId,
                    },
                },
            }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, selectA.StatusCode);
        var selectedA = await BodyAsync(selectA);
        var selectB = await SendAsync(Patch(
            $"{ReviewsPath}/{idB}",
            Json(new
            {
                expected_review_version = Version(reviewB),
                decisions = new[]
                {
                    new
                    {
                        row_id = rowB.GetProperty("row_id").GetGuid(),
                        replace_existing_description = true,
                        replace_transaction_id = targetId,
                    },
                },
            }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, selectB.StatusCode);
        var selectedB = await BodyAsync(selectB);
        var commitA = await SendAsync(Post($"{ReviewsPath}/{idA}/commit", Json(CommitBody(selectedA)), session: session));
        Assert.Equal(HttpStatusCode.Created, commitA.StatusCode);
        Assert.Equal("Synthetic Readable Now", await StringScalarAsync($"SELECT description FROM transactions WHERE id = '{targetId}'"));

        var refreshB = await SendAsync(Post(
            $"{ReviewsPath}/{idB}/refresh",
            Json(new { expected_review_version = selectedB.GetProperty("version").GetInt32() }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, refreshB.StatusCode);
        var refreshedB = await BodyAsync(refreshB);
        Assert.Equal(0, refreshedB.GetProperty("ambiguous_match_pending_count").GetInt32());
        var rereadB = await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{idB}", session: session)));
        var rowBAfter = Assert.Single(Rows(rereadB));
        Assert.Equal(JsonValueKind.Null, rowBAfter.GetProperty("replace_transaction_id").ValueKind);
        Assert.Equal("suppressed", rowBAfter.GetProperty("duplicate_state").GetString());
        Assert.Equal("Synthetic Readable Now", await StringScalarAsync($"SELECT description FROM transactions WHERE id = '{targetId}'"));
        Assert.Equal(1L, await CountRowsAsync("transactions"));
    }

    [Fact]
    public async Task UpgradedOldFnbReviewRequiresReclassificationBeforeCommitAndReplaysReceipt()
    {
        var (session, _) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session, "Cheque upgrade");
        var start = new DateOnly(2026, 4, 11);
        var end = new DateOnly(2026, 5, 11);
        var firstSpec = new FnbChequePdfFixture.FnbChequeStatementSpec(
            start,
            end,
            end,
            [new FnbChequePdfFixture.FnbChequeRowSpec("01 May", null, "SYNTHCARD 01 May", -10_000)]);
        var first = await PrepareAsync(session, accountId, FnbChequePdfFixture.Build(firstSpec), start, end, "fnb_cheque_pdf");
        var firstId = Summary(first).GetProperty("id").GetGuid();
        var firstRow = Assert.Single(Rows(first));
        var keep = await SendAsync(Patch(
            $"{ReviewsPath}/{firstId}",
            Json(new
            {
                expected_review_version = Version(first),
                decisions = new[]
                {
                    new { row_id = firstRow.GetProperty("row_id").GetGuid(), keep_without_description = true },
                },
            }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, keep.StatusCode);
        var kept = await BodyAsync(keep);
        var firstCommit = await SendAsync(Post($"{ReviewsPath}/{firstId}/commit", Json(CommitBody(kept)), session: session));
        Assert.Equal(HttpStatusCode.Created, firstCommit.StatusCode);

        var secondSpec = new FnbChequePdfFixture.FnbChequeStatementSpec(
            start,
            end,
            end,
            [new FnbChequePdfFixture.FnbChequeRowSpec("01 May", "Synthetic Readable Now", null, -10_000)]);
        var second = await PrepareAsync(session, accountId, FnbChequePdfFixture.Build(secondSpec), start, end, "fnb_cheque_pdf");
        var secondId = Summary(second).GetProperty("id").GetGuid();
        var secondRow = Assert.Single(Rows(second));
        await ExecuteSqlAsync($"""
            UPDATE import_review_rows
            SET near_candidates = '[]'::jsonb,
                near_candidate_total = 0,
                duplicate_reasons = '[]'::jsonb
            WHERE row_id = '{secondRow.GetProperty("row_id").GetGuid()}';
            UPDATE import_reviews
            SET possible_duplicate_count = 0
            WHERE id = '{secondId}';
            """);
        await using (var connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(TestEnvironment.RequireTestDatabaseUrl()))
        {
            await PersistenceTestSupport.ExecuteAsync(connection, FnbAmbiguityUpgradeSql.UpgradeSql);
        }

        var upgraded = await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{secondId}", session: session)));
        var upgradedRow = Assert.Single(Rows(upgraded));
        Assert.Contains("ambiguous_description_match", upgradedRow.GetProperty("duplicate_reasons").EnumerateArray().Select(item => item.GetString()));
        Assert.Equal(1, upgraded.GetProperty("summary").GetProperty("ambiguous_match_pending_count").GetInt32());
        var blocked = await SendAsync(Post($"{ReviewsPath}/{secondId}/commit", Json(CommitBody(upgraded)), session: session));
        Assert.Equal(HttpStatusCode.BadRequest, blocked.StatusCode);
        Assert.Equal("duplicate_decision_required", await ErrorKindAsync(blocked));
        Assert.Equal(1L, await CountRowsAsync("transactions"));
        Assert.Equal(1L, await CountRowsAsync("statement_imports"));

        var includeResponse = await SendAsync(Patch(
            $"{ReviewsPath}/{secondId}",
            Json(new
            {
                expected_review_version = upgraded.GetProperty("summary").GetProperty("version").GetInt32(),
                decisions = new[]
                {
                    new { row_id = upgradedRow.GetProperty("row_id").GetGuid(), @override = true },
                },
            }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, includeResponse.StatusCode);
        var included = await BodyAsync(includeResponse);
        var commit = await SendAsync(Post($"{ReviewsPath}/{secondId}/commit", Json(CommitBody(included)), session: session));
        Assert.Equal(HttpStatusCode.Created, commit.StatusCode);
        Assert.Equal(2L, await CountRowsAsync("transactions"));
        var replay = await SendAsync(Post($"{ReviewsPath}/{secondId}/commit", Json(CommitBody(included)), session: session));
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.True((await BodyAsync(replay)).GetProperty("replayed").GetBoolean());
        Assert.Equal(2L, await CountRowsAsync("transactions"));
    }

    [Fact]
    public async Task ReplacementRejectsUnknownOrReadableHistoricalDescriptions()
    {
        var (session, customerId) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session, "Cheque provenance");
        var categories = await BodyAsync(await SendAsync(Get("/v1/finance/categories", session: session)));
        Guid categoryId = categories.GetProperty("categories").EnumerateArray()
            .First(item => item.GetProperty("display_name").GetString() == "Groceries")
            .GetProperty("id").GetGuid();
        Guid statementId = Guid.NewGuid();
        Guid unknownId = Guid.NewGuid();
        Guid readableId = Guid.NewGuid();
        await ExecuteSqlAsync($"""
            INSERT INTO statement_imports (
                id, customer_id, financial_account_id, source_type, statement_label,
                statement_fingerprint, start_date, end_date, created_at, updated_at)
            VALUES (
                '{statementId}', '{customerId}', '{accountId}', 'fnb_cheque_pdf', 'Legacy provenance',
                'legacy-provenance-fingerprint', DATE '2026-04-11', DATE '2026-05-11', NOW(), NOW());
            INSERT INTO transactions (
                id, customer_id, financial_account_id, statement_import_id, transaction_date,
                description, normalized_description, amount, category_id, source_type,
                source_row_number, identity_key, occurrence_index, description_unavailable,
                description_provenance, created_at, updated_at)
            VALUES
                ('{unknownId}', '{customerId}', '{accountId}', '{statementId}', DATE '2026-05-01',
                 'Legacy Unknown Custom', 'legacy unknown custom', -100.00, '{categoryId}', 'fnb_cheque_pdf',
                 1, 'unknown-provenance-identity', 1, TRUE, 'unknown', NOW(), NOW()),
                ('{readableId}', '{customerId}', '{accountId}', '{statementId}', DATE '2026-05-01',
                 'Synthetic Readable Historical', 'synthetic readable historical', -100.00, '{categoryId}', 'fnb_cheque_pdf',
                 2, 'readable-provenance-identity', 1, FALSE, 'readable', NOW(), NOW());
            """);

        var start = new DateOnly(2026, 4, 11);
        var end = new DateOnly(2026, 5, 11);
        var spec = new FnbChequePdfFixture.FnbChequeStatementSpec(
            start,
            end,
            end,
            [new FnbChequePdfFixture.FnbChequeRowSpec("01 May", "Synthetic Readable Now", null, -10_000)]);
        var review = await PrepareAsync(session, accountId, FnbChequePdfFixture.Build(spec), start, end, "fnb_cheque_pdf");
        var reviewId = Summary(review).GetProperty("id").GetGuid();
        var row = Assert.Single(Rows(review));
        Assert.Contains("ambiguous_description_match", row.GetProperty("duplicate_reasons").EnumerateArray().Select(item => item.GetString()));
        JsonElement[] candidates = row.GetProperty("near_candidates").EnumerateArray().ToArray();
        JsonElement unknown = candidates.Single(candidate => candidate.GetProperty("description").GetString() == "Legacy Unknown Custom");
        Assert.True(unknown.GetProperty("existing_description_unavailable").GetBoolean());
        Assert.False(unknown.GetProperty("existing_description_replaceable").GetBoolean());
        Assert.Contains("ambiguous_description_match", unknown.GetProperty("reasons").EnumerateArray().Select(item => item.GetString()));
        JsonElement readableCandidate = candidates.Single(candidate =>
            candidate.GetProperty("description").GetString() == "Synthetic Readable Historical");
        Assert.False(readableCandidate.GetProperty("existing_description_replaceable").GetBoolean());
        Assert.DoesNotContain("ambiguous_description_match", readableCandidate.GetProperty("reasons").EnumerateArray().Select(item => item.GetString()));

        foreach (Guid target in new[] { unknownId, readableId })
        {
            var rejected = await SendAsync(Patch(
                $"{ReviewsPath}/{reviewId}",
                Json(new
                {
                    expected_review_version = Version(review),
                    decisions = new[]
                    {
                        new
                        {
                            row_id = row.GetProperty("row_id").GetGuid(),
                            replace_existing_description = true,
                            replace_transaction_id = target,
                        },
                    },
                }),
                session: session));
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            Assert.Equal("invalid_request", await ErrorKindAsync(rejected));
        }

        var reread = await BodyAsync(await SendAsync(Get($"{ReviewsPath}/{reviewId}", session: session)));
        Assert.Equal(JsonValueKind.Null, Assert.Single(Rows(reread)).GetProperty("replace_transaction_id").ValueKind);
        Assert.Equal("Legacy Unknown Custom", await StringScalarAsync($"SELECT description FROM transactions WHERE id = '{unknownId}'"));
        Assert.Equal("unknown-provenance-identity", await StringScalarAsync($"SELECT identity_key FROM transactions WHERE id = '{unknownId}'"));
        Assert.Equal("Synthetic Readable Historical", await StringScalarAsync($"SELECT description FROM transactions WHERE id = '{readableId}'"));
        Assert.Equal("readable-provenance-identity", await StringScalarAsync($"SELECT identity_key FROM transactions WHERE id = '{readableId}'"));
    }
}
