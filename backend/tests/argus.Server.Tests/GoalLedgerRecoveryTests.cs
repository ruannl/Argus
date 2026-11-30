using System.Net;
using System.Text.Json;
using argus.Server.Goals;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace argus.Server.Tests;

/// <summary>
/// Deterministic pre-commit goal/ledger failures. The injected exception fires
/// after EF has sent its change but before the transaction commits, so the
/// store must leave the saved row untouched and emit no success audit.
/// </summary>
public sealed class GoalLedgerRecoveryTests : IAsyncLifetime
{
    private readonly ThrowingGoalFaultInjector _faults = new();
    private readonly KitFactory _factory;
    private readonly HttpClient _client;

    public GoalLedgerRecoveryTests()
    {
        _factory = new KitFactory(null, null, null, _faults);
        _client = _factory.CreateClient();
    }

    public async Task InitializeAsync() => await ResetDatabaseAsync();

    public Task DisposeAsync()
    {
        _client.Dispose();
        _factory.Dispose();
        _faults.Operation = null;

        return Task.CompletedTask;
    }

    private async Task ResetDatabaseAsync()
    {
        var db = _factory.CreateDb();
        await using var connection = await db.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "TRUNCATE savings_goal_entries, savings_goals, salary_cycle_starts, salary_cycle_state CASCADE";
        await command.ExecuteNonQueryAsync();
        _factory.Mailer.Clear();
        _factory.LogCapture.Clear();
        _factory.Services.GetRequiredService<argus.Server.Security.RateLimiter>().ResetForTests();
    }

    private static string GoalJson(Guid id, string kind = "reserve") =>
        JsonSerializer.Serialize(new
        {
            id = id.ToString(),
            goal_kind = kind,
            name = "Holiday",
            target_amount = "10000.00",
            target_date = (string?)null,
            opening = new
            {
                set_aside_amount = kind == "planned_expense" ? "6000.00" : "3000.00",
                paid_amount = kind == "planned_expense" ? "4000.00" : "0.00",
                occurred_on = "2026-01-01",
            },
        });

    private static string EntryJson(Guid id, string kind, string amount, long expectedVersion, string? source = null, bool? retained = null) =>
        JsonSerializer.Serialize(new
        {
            id = id.ToString(),
            kind,
            amount,
            source,
            refund_retained = retained,
            occurred_on = "2026-02-01",
            note = (string?)null,
            expected_version = expectedVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
        });

    private async Task<string> NewCustomerAsync()
    {
        string email = $"goal-fault-{Guid.NewGuid():N}@example.test";
        var register = await _client.SendAsync(PublicRequest("/v1/register", new { email, password = "kit-isolation-passphrase-7Qv2!mango-cobalt" }));
        Assert.Equal(HttpStatusCode.Accepted, register.StatusCode);
        string token = _factory.Mailer.LastToken("verification", email)!;
        var verify = await _client.SendAsync(PublicRequest("/v1/verify", new { token }));
        Assert.Equal(HttpStatusCode.OK, verify.StatusCode);
        var login = await _client.SendAsync(PublicRequest("/v1/login", new { email, password = "kit-isolation-passphrase-7Qv2!mango-cobalt" }));
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        using JsonDocument document = JsonDocument.Parse(await login.Content.ReadAsStringAsync());

        return document.RootElement.GetProperty("token").GetString()!;
    }

    private static HttpRequestMessage PublicRequest(string path, object body)
    {
        HttpRequestMessage request = new(HttpMethod.Post, path)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json"),
        };
        AddHeaders(request);

        return request;
    }

    private static void AddHeaders(HttpRequestMessage request, string? session = null)
    {
        request.Headers.Add($"X-{Brand.ProductToken}-Application-Secret", TestEnvironment.ApiSecret);
        if (session is not null)
        {
            request.Headers.Add($"X-{Brand.ProductToken}-Session", session);
        }
    }

    private static HttpRequestMessage Send(HttpMethod method, string path, string json, string session)
    {
        HttpRequestMessage request = new(method, path)
        {
            Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
        };
        AddHeaders(request, session);

        return request;
    }

    private async Task<(string Session, Guid Id)> CreateGoalAsync(string kind = "reserve")
    {
        string session = await NewCustomerAsync();
        Guid id = Guid.NewGuid();
        HttpResponseMessage response = await _client.SendAsync(Send(HttpMethod.Post, "/v1/finance/goals", GoalJson(id, kind), session));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        return (session, id);
    }

    [Fact]
    public async Task InjectedCreateFaultLeavesNoGoalOrLedgerAndNoSuccessAudit()
    {
        string session = await NewCustomerAsync();
        Guid id = Guid.NewGuid();
        _faults.Operation = "create";

        HttpResponseMessage response = await _client.SendAsync(Send(HttpMethod.Post, "/v1/finance/goals", GoalJson(id), session));

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.DoesNotContain("audit.goal_created", string.Join('\n', _factory.LogCapture.Snapshot()), StringComparison.Ordinal);
        Assert.Equal(0L, await ScalarAsync("SELECT COUNT(*) FROM savings_goals"));
        Assert.Equal(0L, await ScalarAsync("SELECT COUNT(*) FROM savings_goal_entries"));
    }

    [Fact]
    public async Task InjectedEntryFaultKeepsTheLedgerAndRevisionUnchanged()
    {
        (string session, Guid id) = await CreateGoalAsync("planned_expense");
        _faults.Operation = "entry";

        HttpResponseMessage response = await _client.SendAsync(Send(
            HttpMethod.Post,
            $"/v1/finance/goals/{id}/entries",
            EntryJson(Guid.NewGuid(), "contribution", "1000.00", 1),
            session));

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.DoesNotContain("audit.goal_entry_recorded", string.Join('\n', _factory.LogCapture.Snapshot()), StringComparison.Ordinal);
        Assert.Equal(1L, await ScalarAsync("SELECT version FROM savings_goals"));
        Assert.Equal(2L, await ScalarAsync("SELECT COUNT(*) FROM savings_goal_entries"));
    }

    [Fact]
    public async Task InjectedReversalFaultLeavesTheOriginalUnreversed()
    {
        (string session, Guid id) = await CreateGoalAsync();
        _faults.Operation = null;
        Guid entryId = Guid.NewGuid();
        Assert.Equal(HttpStatusCode.Created, (await _client.SendAsync(Send(
            HttpMethod.Post,
            $"/v1/finance/goals/{id}/entries",
            EntryJson(entryId, "contribution", "1000.00", 1),
            session))).StatusCode);

        _faults.Operation = "reversal";
        HttpResponseMessage reversal = await _client.SendAsync(Send(
            HttpMethod.Post,
            $"/v1/finance/goals/{id}/entries/{entryId}/reverse",
            JsonSerializer.Serialize(new
            {
                id = Guid.NewGuid().ToString(),
                occurred_on = "2026-03-01",
                note = (string?)null,
                expected_version = "2",
            }),
            session));

        Assert.Equal(HttpStatusCode.InternalServerError, reversal.StatusCode);
        Assert.Equal(0L, await ScalarAsync("SELECT COUNT(*) FROM savings_goal_entries WHERE kind = 'reversal'"));
        Assert.Equal(2L, await ScalarAsync("SELECT version FROM savings_goals"));
    }

    [Fact]
    public async Task InjectedArchiveFaultLeavesTheGoalActive()
    {
        (string session, Guid id) = await CreateGoalAsync();
        _faults.Operation = "archive";
        HttpRequestMessage archive = Send(
            HttpMethod.Post,
            $"/v1/finance/goals/{id}/archive",
            JsonSerializer.Serialize(new { expected_version = "1" }),
            session);

        Assert.Equal(HttpStatusCode.InternalServerError, (await _client.SendAsync(archive)).StatusCode);
        Assert.Equal(0L, await ScalarAsync("SELECT COUNT(*) FROM savings_goals WHERE is_archived"));
        Assert.Equal(1L, await ScalarAsync("SELECT version FROM savings_goals"));
    }

    [Fact]
    public async Task AppendWaitsForAHeldGoalLockAndWritesOnce()
    {
        (string session, Guid id) = await CreateGoalAsync();

        var db = _factory.CreateDb();
        await using NpgsqlConnection connection = await db.OpenAsync();
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync();
        await using (NpgsqlCommand command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "SELECT id FROM savings_goals WHERE id = @id FOR UPDATE";
            command.Parameters.AddWithValue("id", id);
            await command.ExecuteScalarAsync();
        }

        Guid entryId = Guid.NewGuid();
        Task<HttpResponseMessage> append = _client.SendAsync(Send(
            HttpMethod.Post,
            $"/v1/finance/goals/{id}/entries",
            EntryJson(entryId, "contribution", "1000.00", 1),
            session));
        await WaitForBlockedGoalWriterAsync(1);
        Assert.False(append.IsCompleted);

        await transaction.RollbackAsync();
        HttpResponseMessage response = await append;

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(2L, await ScalarAsync("SELECT COUNT(*) FROM savings_goal_entries"));
    }

    [Fact]
    public async Task DelayedAppendIsNotVisibleToAReadAndRetryIsNotDuplicated()
    {
        (string session, Guid id) = await CreateGoalAsync();

        var db = _factory.CreateDb();
        await using NpgsqlConnection connection = await db.OpenAsync();
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync();
        await using (NpgsqlCommand command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "SELECT id FROM savings_goals WHERE id = @id FOR UPDATE";
            command.Parameters.AddWithValue("id", id);
            await command.ExecuteScalarAsync();
        }

        Guid entryId = Guid.NewGuid();
        Task<HttpResponseMessage> append = _client.SendAsync(Send(
            HttpMethod.Post,
            $"/v1/finance/goals/{id}/entries",
            EntryJson(entryId, "contribution", "1000.00", 1),
            session));
        await WaitForBlockedGoalWriterAsync(1);
        Assert.False(append.IsCompleted);

        HttpRequestMessage readRequest = new(HttpMethod.Get, $"/v1/finance/goals/{id}");
        AddHeaders(readRequest, session);
        HttpResponseMessage read = await _client.SendAsync(readRequest);
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        using (JsonDocument readBody = JsonDocument.Parse(await read.Content.ReadAsStringAsync()))
        {
            Assert.Equal("1", readBody.RootElement.GetProperty("version").GetString());
        }

        Task<HttpResponseMessage> retry = _client.SendAsync(Send(
            HttpMethod.Post,
            $"/v1/finance/goals/{id}/entries",
            EntryJson(entryId, "contribution", "1000.00", 1),
            session));
        await WaitForBlockedGoalWriterAsync(2);

        await transaction.RollbackAsync();
        HttpResponseMessage[] responses = await Task.WhenAll(append, retry);

        Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Created);
        Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Conflict);
        Assert.Equal(2L, await ScalarAsync("SELECT COUNT(*) FROM savings_goal_entries"));
    }

    [Fact]
    public async Task ReverseWaitsForAHeldGoalLockAndWritesOnce()
    {
        (string session, Guid id) = await CreateGoalAsync();
        Guid entryId = Guid.NewGuid();
        Assert.Equal(HttpStatusCode.Created, (await _client.SendAsync(Send(
            HttpMethod.Post,
            $"/v1/finance/goals/{id}/entries",
            EntryJson(entryId, "contribution", "1000.00", 1),
            session))).StatusCode);

        var db = _factory.CreateDb();
        await using NpgsqlConnection connection = await db.OpenAsync();
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync();
        await using (NpgsqlCommand command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "SELECT id FROM savings_goals WHERE id = @id FOR UPDATE";
            command.Parameters.AddWithValue("id", id);
            await command.ExecuteScalarAsync();
        }

        Task<HttpResponseMessage> reversal = _client.SendAsync(Send(
            HttpMethod.Post,
            $"/v1/finance/goals/{id}/entries/{entryId}/reverse",
            JsonSerializer.Serialize(new
            {
                id = Guid.NewGuid().ToString(),
                occurred_on = "2026-03-01",
                note = (string?)null,
                expected_version = "2",
            }),
            session));
        await WaitForBlockedGoalWriterAsync(1);
        Assert.False(reversal.IsCompleted);

        await transaction.RollbackAsync();
        HttpResponseMessage response = await reversal;

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(1L, await ScalarAsync("SELECT COUNT(*) FROM savings_goal_entries WHERE kind = 'reversal'"));
    }

    [Fact]
    public async Task ConcurrentAppendsAtOneRevisionHaveOneWinner()
    {
        (string session, Guid id) = await CreateGoalAsync();
        Task<HttpResponseMessage> first = _client.SendAsync(Send(
            HttpMethod.Post,
            $"/v1/finance/goals/{id}/entries",
            EntryJson(Guid.NewGuid(), "contribution", "1000.00", 1),
            session));
        Task<HttpResponseMessage> second = _client.SendAsync(Send(
            HttpMethod.Post,
            $"/v1/finance/goals/{id}/entries",
            EntryJson(Guid.NewGuid(), "contribution", "1000.00", 1),
            session));

        HttpResponseMessage[] responses = await Task.WhenAll(first, second);

        Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Created);
        Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Conflict);
        Assert.Equal(2L, await ScalarAsync("SELECT COUNT(*) FROM savings_goal_entries"));
    }

    // This is a committed-write replay, not a dropped response: it proves the
    // duplicate-identity refusal, not that the browser lost the first response.
    [Fact]
    public async Task CommittedAppendRetriedWithTheSameIdentityIsNotDuplicated()
    {
        (string session, Guid id) = await CreateGoalAsync();
        Guid entryId = Guid.NewGuid();
        Assert.Equal(HttpStatusCode.Created, (await _client.SendAsync(Send(
            HttpMethod.Post,
            $"/v1/finance/goals/{id}/entries",
            EntryJson(entryId, "contribution", "1000.00", 1),
            session))).StatusCode);

        HttpResponseMessage retry = await _client.SendAsync(Send(
            HttpMethod.Post,
            $"/v1/finance/goals/{id}/entries",
            EntryJson(entryId, "contribution", "1000.00", 2),
            session));

        Assert.Equal(HttpStatusCode.Conflict, retry.StatusCode);
        Assert.Contains("entry_exists", await retry.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(2L, await ScalarAsync("SELECT COUNT(*) FROM savings_goal_entries"));
    }

    private async Task WaitForBlockedGoalWriterAsync(int expected)
    {
        var db = _factory.CreateDb();
        await using NpgsqlConnection connection = await db.OpenAsync();
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            await using NpgsqlCommand command = connection.CreateCommand();
            command.CommandText = """
                SELECT COUNT(*) FROM pg_stat_activity
                WHERE datname = current_database()
                  AND wait_event_type = 'Lock'
                  AND state <> 'idle'
                  AND query ILIKE '%savings_goals%'
                """;
            long blocked = Convert.ToInt64(await command.ExecuteScalarAsync());
            if (blocked >= expected)
            {
                return;
            }
            await Task.Delay(25);
        }

        throw new TimeoutException($"Only {expected} goal writer(s) did not reach the database lock.");
    }

    private async Task<long> ScalarAsync(string sql)
    {
        var db = _factory.CreateDb();
        await using var connection = await db.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;

        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private sealed class ThrowingGoalFaultInjector : IGoalFaultInjector
    {
        public string? Operation { get; set; }

        public void BeforeCommit(string operation, Guid customerId, Guid goalId)
        {
            if (string.Equals(operation, Operation, StringComparison.Ordinal))
            {
                throw new GoalInjectedFaultException(operation);
            }
        }
    }
}
