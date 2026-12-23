using System.Data.Common;
using System.Net;
using System.Text.Json;
using argus.Server.Budgets;
using argus.Server.Data;
using argus.Server.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace argus.Server.Tests;

/// <summary>
/// Deterministic budget failure and overlap evidence: the injected fault fires
/// after EF has sent the changes but before the transaction commits, a blocking
/// injector holds the exclusive customer lock while a competing destructive
/// category action waits, and the scope observer records the effective
/// isolation level and workspace timeouts of each budget path.
/// </summary>
public sealed class BudgetFaultTests : BudgetTestBase
{
    private static readonly RecordingBudgetFaultInjector _injector = new();

    public BudgetFaultTests() : base(new KitFactory(null, null, null, null, _injector))
    {
    }

    public override async Task DisposeAsync()
    {
        _injector.Reset();
        await base.DisposeAsync();
        Factory.Dispose();
    }

    [Fact]
    public async Task InjectedBeforeCommitFaultLeavesThePlanAndRevisionUnchanged()
    {
        var (session, customerId) = await NewCustomerAsync();
        Guid groceries = await CategoryIdAsync(session, "Groceries");

        _injector.Configure(throwExceptionFor: "save");
        HttpResponseMessage failed = await PatchBudgetAsync(session, Json(new
        {
            expected_revision = "0",
            changes = new[] { new { category_id = groceries, planned_amount = "5000.00" } },
        }));
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Equal("internal_server_error", await ErrorKindAsync(failed));
        Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM budget_plan_state WHERE customer_id = '{customerId}'"));
        Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM category_budget_plans WHERE customer_id = '{customerId}'"));
        Assert.DoesNotContain(
            "audit.finance_budget_plan_saved",
            string.Join('\n', Factory.LogCapture.Snapshot()),
            StringComparison.Ordinal);

        _injector.Reset();
        HttpResponseMessage saved = await PatchBudgetAsync(session, Json(new
        {
            expected_revision = "0",
            changes = new[] { new { category_id = groceries, planned_amount = "5000.00" } },
        }));
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Equal("1", (await BodyAsync(saved)).GetProperty("revision").GetString());
        Assert.Equal(1L, await ScalarAsync($"SELECT revision FROM budget_plan_state WHERE customer_id = '{customerId}'"));
        Assert.Equal("5000.00", await StringScalarAsync($"SELECT planned_amount::text FROM category_budget_plans WHERE customer_id = '{customerId}' AND category_id = '{groceries}'"));
    }

    [Fact]
    public async Task BudgetPathsOpenTheBoundedScopesTheDesignSpecifies()
    {
        var (session, _) = await NewCustomerAsync();
        Guid groceries = await CategoryIdAsync(session, "Groceries");

        Assert.Equal(HttpStatusCode.OK, (await GetBudgetsAsync(session)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ImpactAsync(session, groceries)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PatchBudgetAsync(session, Json(new
        {
            expected_revision = "0",
            changes = new[] { new { category_id = groceries, planned_amount = "1000.00" } },
        }))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await QueryBudgetAsync(session)).StatusCode);

        ScopeObservation[] scopes = _injector.Scopes;
        Assert.Equal(
            new[] { "plan_read", "impact_read", "plan_save", "budget_compare" },
            scopes.Select(scope => scope.Operation).ToArray());
        foreach (ScopeObservation scope in scopes)
        {
            string expectedIsolation = scope.Operation == "plan_save" ? "read committed" : "repeatable read";
            Assert.Equal(expectedIsolation, scope.Isolation);
            Assert.Equal($"{TransactionLimits.StatementTimeoutSeconds}s", scope.StatementTimeout);
            Assert.Equal($"{TransactionLimits.LockTimeoutSeconds}s", scope.LockTimeout);
        }
    }

    [Fact]
    public async Task OrdinaryHostFaultsAreNoStoreSanitizedAndAuditFree()
    {
        var (session, customerId) = await NewCustomerAsync();
        Guid groceries = await CategoryIdAsync(session, "Groceries");
        Factory.LogCapture.Clear();

        _injector.Configure(throwExceptionFor: "save", exception: new InvalidOperationException("canary-ordinary-name Budget row 5217.00"));
        HttpResponseMessage failed = await PatchBudgetAsync(session, Json(new
        {
            expected_revision = "0",
            changes = new[] { new { category_id = groceries, planned_amount = "5217.00" } },
        }));

        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Equal("{\"error\":\"internal_server_error\"}", await failed.Content.ReadAsStringAsync());
        Assert.Equal("no-store", Assert.Single(failed.Headers.GetValues("Cache-Control")));
        string logs = string.Join('\n', Factory.LogCapture.Snapshot());
        Assert.Contains("finance_operation_failed operation=budgets_patch", logs, StringComparison.Ordinal);
        Assert.Contains("error_class=InvalidOperationException", logs, StringComparison.Ordinal);
        Assert.DoesNotContain("canary-ordinary-name", logs, StringComparison.Ordinal);
        Assert.DoesNotContain("5217", logs, StringComparison.Ordinal);
        Assert.DoesNotContain("audit.finance_budget_plan_saved", logs, StringComparison.Ordinal);
        Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM category_budget_plans WHERE customer_id = '{customerId}'"));

        HttpResponseMessage denied = await SendAsync(Get(BudgetsPath, session: session, origin: "https://evil.test"));
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(string.Empty, await denied.Content.ReadAsStringAsync());
        Assert.Equal("no-store", Assert.Single(denied.Headers.GetValues("Cache-Control")));
    }

    [Fact]
    public async Task WrappedPostgresFaultsAreNoStoreSanitizedAndAuditFree()
    {
        var (session, customerId) = await NewCustomerAsync();
        Guid groceries = await CategoryIdAsync(session, "Groceries");
        PostgresException postgres = await CapturePostgresExceptionAsync();
        Factory.LogCapture.Clear();

        _injector.Configure(throwExceptionFor: "save", exception: new InvalidOperationException("canary-wrapped-name Budget row 6318.00", postgres));
        HttpResponseMessage failed = await PatchBudgetAsync(session, Json(new
        {
            expected_revision = "0",
            changes = new[] { new { category_id = groceries, planned_amount = "6318.00" } },
        }));

        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Equal("{\"error\":\"internal_server_error\"}", await failed.Content.ReadAsStringAsync());
        Assert.Equal("no-store", Assert.Single(failed.Headers.GetValues("Cache-Control")));
        string logs = string.Join('\n', Factory.LogCapture.Snapshot());
        Assert.Contains("finance_operation_failed operation=budgets_patch", logs, StringComparison.Ordinal);
        Assert.Contains("error_class=postgres", logs, StringComparison.Ordinal);
        Assert.Contains($"sql_state={PostgresErrorCodes.DivisionByZero}", logs, StringComparison.Ordinal);
        Assert.DoesNotContain("canary-wrapped-name", logs, StringComparison.Ordinal);
        Assert.DoesNotContain("6318", logs, StringComparison.Ordinal);
        Assert.DoesNotContain("division by zero", logs, StringComparison.Ordinal);
        Assert.DoesNotContain("audit.finance_budget_plan_saved", logs, StringComparison.Ordinal);
        Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM category_budget_plans WHERE customer_id = '{customerId}'"));
    }

    [Fact]
    public async Task WrappedCompareFaultIsNoStoreAndSanitized()
    {
        var (session, _) = await NewCustomerAsync();
        _ = await ListCategoriesAsync(session);
        PostgresException postgres = await CapturePostgresExceptionAsync();
        Factory.LogCapture.Clear();

        _injector.Configure(
            throwExceptionFor: "budget_compare",
            exception: new InvalidOperationException("canary-compare-name Budget row 7412.00", postgres));
        HttpResponseMessage failed = await QueryBudgetAsync(session);

        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Equal("{\"error\":\"internal_server_error\"}", await failed.Content.ReadAsStringAsync());
        Assert.Equal("no-store", Assert.Single(failed.Headers.GetValues("Cache-Control")));
        string logs = string.Join('\n', Factory.LogCapture.Snapshot());
        Assert.Contains("error_class=postgres", logs, StringComparison.Ordinal);
        Assert.Contains($"sql_state={PostgresErrorCodes.DivisionByZero}", logs, StringComparison.Ordinal);
        Assert.DoesNotContain("canary-compare-name", logs, StringComparison.Ordinal);
        Assert.DoesNotContain("7412", logs, StringComparison.Ordinal);
        Assert.DoesNotContain("division by zero", logs, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WrappedCategoryFaultIsNoStoreAndSanitized()
    {
        var (session, customerId) = await NewCustomerAsync();
        Guid groceries = await CategoryIdAsync(session, "Groceries");
        Assert.Equal(HttpStatusCode.OK, (await PatchBudgetAsync(session, Json(new
        {
            expected_revision = "0",
            changes = new[] { new { category_id = groceries, planned_amount = "5000.00" } },
        }))).StatusCode);
        string confirmation = await ImpactConfirmationAsync(session, groceries);
        PostgresException postgres = await CapturePostgresExceptionAsync();
        Factory.LogCapture.Clear();

        _injector.Configure(
            throwExceptionFor: "category_update",
            exception: new InvalidOperationException("canary-category-name 8523.00", postgres));
        HttpResponseMessage failed = await PatchCategoryAsync(session, groceries,
            new { display_name = "Groceries", kind = "Income", confirm_kind_change = true }, confirmation);

        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Equal("{\"error\":\"internal_server_error\"}", await failed.Content.ReadAsStringAsync());
        Assert.Equal("no-store", Assert.Single(failed.Headers.GetValues("Cache-Control")));
        string logs = string.Join('\n', Factory.LogCapture.Snapshot());
        Assert.Contains("finance_operation_failed operation=categories_update", logs, StringComparison.Ordinal);
        Assert.Contains("error_class=postgres", logs, StringComparison.Ordinal);
        Assert.DoesNotContain("canary-category-name", logs, StringComparison.Ordinal);
        Assert.DoesNotContain("8523", logs, StringComparison.Ordinal);
        Assert.DoesNotContain("audit.finance_category_updated", logs, StringComparison.Ordinal);
        Assert.Equal("5000.00", await PlanAmountAsync(customerId, groceries));
        Assert.Equal("Expense", await CategoryKindAsync(customerId, groceries));
    }

    [Fact]
    public async Task SaveHoldingTheCustomerLockRejectsAStaleKindChange()
    {
        var (session, customerId) = await NewCustomerAsync();
        Guid groceries = await CategoryIdAsync(session, "Groceries");
        Assert.Equal(HttpStatusCode.OK, (await PatchBudgetAsync(session, Json(new
        {
            expected_revision = "0",
            changes = new[] { new { category_id = groceries, planned_amount = "5000.00" } },
        }))).StatusCode);
        string confirmation = await ImpactConfirmationAsync(session, groceries);

        _injector.Configure(blockOperation: "save");
        Task<HttpResponseMessage> save = PatchBudgetAsync(session, Json(new
        {
            expected_revision = "1",
            changes = new[] { new { category_id = groceries, planned_amount = "6000.00" } },
        }));
        Assert.True(_injector.Entered.Wait(TimeSpan.FromSeconds(20)), "the saving request never reached its commit barrier");

        Task<HttpResponseMessage> kindChange = PatchCategoryAsync(session, groceries,
            new { display_name = "Groceries", kind = "Income", confirm_kind_change = true }, confirmation);
        await AssertBlockedByAsync(kindChange, _injector.BackendPid("plan_save"));

        _injector.Release.Set();
        HttpResponseMessage saved = await save;
        HttpResponseMessage changed = await kindChange;

        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, changed.StatusCode);
        Assert.Equal(BudgetErrorCodes.ImpactChanged, await ErrorKindAsync(changed));
        Assert.Equal("Expense", await CategoryKindAsync(customerId, groceries));
        Assert.Equal("6000.00", await PlanAmountAsync(customerId, groceries));
        Assert.Equal(2L, await StateRevisionAsync(customerId));
        Assert.Equal(2L, await PlanChangedRevisionAsync(customerId, groceries));
    }

    [Fact]
    public async Task KindChangeHoldingTheCustomerLockRejectsAStaleSave()
    {
        var (session, customerId) = await NewCustomerAsync();
        Guid groceries = await CategoryIdAsync(session, "Groceries");
        Assert.Equal(HttpStatusCode.OK, (await PatchBudgetAsync(session, Json(new
        {
            expected_revision = "0",
            changes = new[] { new { category_id = groceries, planned_amount = "5000.00" } },
        }))).StatusCode);
        string confirmation = await ImpactConfirmationAsync(session, groceries);

        _injector.Configure(blockOperation: "category_update");
        Task<HttpResponseMessage> kindChange = PatchCategoryAsync(session, groceries,
            new { display_name = "Groceries", kind = "Income", confirm_kind_change = true }, confirmation);
        Assert.True(_injector.Entered.Wait(TimeSpan.FromSeconds(20)), "the category change never reached its commit barrier");

        Task<HttpResponseMessage> save = PatchBudgetAsync(session, Json(new
        {
            expected_revision = "1",
            changes = new[] { new { category_id = groceries, planned_amount = "6000.00" } },
        }));
        await AssertBlockedByAsync(save, _injector.BackendPid("category_scope"));

        _injector.Release.Set();
        HttpResponseMessage changed = await kindChange;
        HttpResponseMessage saved = await save;

        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, saved.StatusCode);
        Assert.Equal(BudgetErrorCodes.VersionConflict, await ErrorKindAsync(saved));
        Assert.Equal("Income", await CategoryKindAsync(customerId, groceries));
        Assert.Equal(0L, await PlanRowCountAsync(customerId));
        Assert.Equal(2L, await StateRevisionAsync(customerId));
    }

    [Fact]
    public async Task DeleteHoldingTheCustomerLockRejectsAStaleSave()
    {
        var (session, customerId) = await NewCustomerAsync();
        Guid groceries = await CategoryIdAsync(session, "Groceries");
        Guid account = await CreateAccountAsync(session, "Delete overlap");
        Guid transaction = await InsertTransactionAsync(customerId, account, groceries, -450.00m);
        Assert.Equal(HttpStatusCode.OK, (await PatchBudgetAsync(session, Json(new
        {
            expected_revision = "0",
            changes = new[] { new { category_id = groceries, planned_amount = "5000.00" } },
        }))).StatusCode);
        string confirmation = await ImpactConfirmationAsync(session, groceries);

        _injector.Configure(blockOperation: "category_delete");
        Task<HttpResponseMessage> delete = DeleteCategoryAsync(session, groceries, confirmation);
        Assert.True(_injector.Entered.Wait(TimeSpan.FromSeconds(20)), "the delete never reached its commit barrier");

        Task<HttpResponseMessage> save = PatchBudgetAsync(session, Json(new
        {
            expected_revision = "1",
            changes = new[] { new { category_id = groceries, planned_amount = "6000.00" } },
        }));
        await AssertBlockedByAsync(save, _injector.BackendPid("category_scope"));

        _injector.Release.Set();
        HttpResponseMessage deleted = await delete;
        HttpResponseMessage saved = await save;

        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        JsonElement deletedBody = await BodyAsync(deleted);
        Assert.Equal(1, deletedBody.GetProperty("reassigned_transaction_count").GetInt32());
        Assert.Equal("5000.00", deletedBody.GetProperty("removed_planned_amount").GetString());
        // The category no longer exists once the delete commits, so the late
        // save is refused generically instead of recreating a plan for it.
        Assert.Equal(HttpStatusCode.NotFound, saved.StatusCode);
        Assert.Equal(BudgetErrorCodes.NotFound, await ErrorKindAsync(saved));
        Assert.Equal(0L, await PlanRowCountAsync(customerId));
        Assert.Equal(2L, await StateRevisionAsync(customerId));
        Assert.Equal(1L, await ScalarAsync($"SELECT COUNT(*) FROM transactions WHERE customer_id = '{customerId}' AND id = '{transaction}'"));
        Assert.NotEqual(groceries, await TransactionCategoryAsync(transaction));
    }

    [Fact]
    public async Task CategoryFaultRollsBackThePlanRemovalRevisionAndCategoryChangeTogether()
    {
        var (session, customerId) = await NewCustomerAsync();
        Guid groceries = await CategoryIdAsync(session, "Groceries");
        Guid account = await CreateAccountAsync(session, "Rollback overlap");
        Guid transaction = await InsertTransactionAsync(customerId, account, groceries, -250.00m);
        Assert.Equal(HttpStatusCode.OK, (await PatchBudgetAsync(session, Json(new
        {
            expected_revision = "0",
            changes = new[] { new { category_id = groceries, planned_amount = "5000.00" } },
        }))).StatusCode);
        string confirmation = await ImpactConfirmationAsync(session, groceries);
        Guid groupId = Guid.NewGuid();
        await ExecuteSqlAsync($"""
            INSERT INTO category_groups (id, customer_id, display_name, normalized_name, created_at, updated_at)
            VALUES ('{groupId}', '{customerId}', 'Fault transport', 'fault transport', NOW(), NOW());
            INSERT INTO category_group_memberships (customer_id, category_id, category_kind, group_id, updated_at)
            VALUES ('{customerId}', '{groceries}', 'Expense', '{groupId}', NOW());
            INSERT INTO category_group_state (customer_id, revision, updated_at)
            VALUES ('{customerId}', 1, NOW())
            ON CONFLICT (customer_id) DO UPDATE SET revision = 1, updated_at = NOW();
            """);
        Factory.LogCapture.Clear();

        _injector.Configure(throwExceptionFor: "category_update");
        HttpResponseMessage failed = await PatchCategoryAsync(session, groceries,
            new { display_name = "Groceries", kind = "Income", confirm_kind_change = true }, confirmation);

        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Equal("no-store", Assert.Single(failed.Headers.GetValues("Cache-Control")));
        Assert.Equal("Expense", await CategoryKindAsync(customerId, groceries));
        Assert.Equal("5000.00", await PlanAmountAsync(customerId, groceries));
        Assert.Equal(1L, (await PlanChangedRevisionAsync(customerId, groceries))!.Value);
        Assert.Equal(1L, await StateRevisionAsync(customerId));
        Assert.Equal(1L, await ScalarAsync($"SELECT COUNT(*) FROM category_group_memberships WHERE customer_id = '{customerId}' AND category_id = '{groceries}' AND group_id = '{groupId}'"));
        Assert.Equal(1L, await ScalarAsync($"SELECT revision FROM category_group_state WHERE customer_id = '{customerId}'"));
        Assert.Equal(groceries, await TransactionCategoryAsync(transaction));
        string logs = string.Join('\n', Factory.LogCapture.Snapshot());
        Assert.DoesNotContain("audit.finance_category_updated", logs, StringComparison.Ordinal);
        Assert.DoesNotContain("Fault transport", logs, StringComparison.Ordinal);

        _injector.Reset();
        HttpResponseMessage retried = await PatchCategoryAsync(session, groceries,
            new { display_name = "Groceries", kind = "Income", confirm_kind_change = true }, confirmation);
        Assert.Equal(HttpStatusCode.OK, retried.StatusCode);
        Assert.Equal("Income", await CategoryKindAsync(customerId, groceries));
        Assert.Equal(0L, await PlanRowCountAsync(customerId));
        Assert.Equal(2L, await StateRevisionAsync(customerId));
        Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM category_group_memberships WHERE customer_id = '{customerId}' AND category_id = '{groceries}'"));
        Assert.Equal(2L, await ScalarAsync($"SELECT revision FROM category_group_state WHERE customer_id = '{customerId}'"));
    }

    /// <summary>
    /// A competing request must still be waiting on the held customer lock. One
    /// bounded pause is enough: a request that finished early failed the
    /// serialization contract regardless of the status it returned.
    /// </summary>
    private async Task AssertBlockedByAsync(Task<HttpResponseMessage> competing, long blockerPid)
    {
        Assert.False(competing.IsCompleted, "the competing request completed before it reached the customer lock");
        bool waiting = false;
        for (int attempt = 0; attempt < 100 && !waiting; attempt += 1)
        {
            waiting = await ScalarAsync($"""
                SELECT COUNT(*) FROM pg_stat_activity
                WHERE {blockerPid} = ANY(pg_blocking_pids(pid)) AND state = 'active'
                """) > 0;
            if (!waiting)
            {
                await Task.Delay(50);
            }
        }

        Assert.True(waiting, "the competing request was not observed waiting behind the held customer lock");
    }

    private async Task<PostgresException> CapturePostgresExceptionAsync()
    {
        var db = Factory.CreateDb();
        await using NpgsqlConnection connection = await db.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 / 0";
        try
        {
            await command.ExecuteScalarAsync();
        }
        catch (PostgresException exception)
        {
            return exception;
        }

        throw new InvalidOperationException("the expected division-by-zero error was not raised");
    }

    private sealed record ScopeObservation(string Operation,
                                           string Isolation,
                                           string StatementTimeout,
                                           string LockTimeout,
                                           long BackendPid);

    private sealed class RecordingBudgetFaultInjector : IBudgetFaultInjector
    {
        private readonly object _gate = new();
        private readonly List<ScopeObservation> _scopes = [];
        private string? _throwOperation;
        private string? _blockOperation;
        private Exception? _pendingException;

        public ManualResetEventSlim Entered { get; } = new(false);

        public ManualResetEventSlim Release { get; } = new(false);

        public ScopeObservation[] Scopes
        {
            get
            {
                lock (_gate)
                {
                    return _scopes.ToArray();
                }
            }
        }

        public long BackendPid(string operation)
        {
            lock (_gate)
            {
                return _scopes.Last(scope => scope.Operation == operation).BackendPid;
            }
        }

        public void Configure(string? throwExceptionFor = null,
                              Exception? exception = null,
                              string? blockOperation = null)
        {
            lock (_gate)
            {
                _throwOperation = throwExceptionFor;
                _pendingException = throwExceptionFor is null
                    ? null
                    : exception ?? new BudgetInjectedFaultException(throwExceptionFor);
                _blockOperation = blockOperation;
            }
        }

        public void Reset()
        {
            lock (_gate)
            {
                _scopes.Clear();
                _throwOperation = null;
                _blockOperation = null;
                _pendingException = null;
            }
            Entered.Reset();
            Release.Reset();
        }

        public void BeforeCommit(string operation, Guid customerId)
        {
            Exception? pending;
            bool block;
            lock (_gate)
            {
                pending = string.Equals(_throwOperation, operation, StringComparison.Ordinal)
                    ? _pendingException
                    : null;
                block = string.Equals(_blockOperation, operation, StringComparison.Ordinal);
            }

            if (pending is not null)
            {
                throw pending;
            }

            if (!block)
            {
                return;
            }

            Entered.Set();
            if (!Release.Wait(TimeSpan.FromSeconds(30)))
            {
                throw new TimeoutException("the test did not release the budget commit barrier");
            }
        }

        public void ScopeOpened(string operation, ArgusDbContext context)
        {
            IDbContextTransaction transaction =
                context.Database.CurrentTransaction ?? throw new InvalidOperationException("budget scope opened without a transaction");
            using DbCommand command = context.Database.GetDbConnection().CreateCommand();
            command.Transaction = transaction.GetDbTransaction();
            command.CommandText = """
                SELECT current_setting('transaction_isolation'),
                       current_setting('statement_timeout'),
                       current_setting('lock_timeout'),
                       pg_backend_pid()
                """;
            using DbDataReader reader = command.ExecuteReader();
            if (!reader.Read())
            {
                throw new InvalidOperationException("budget scope settings could not be read");
            }
            lock (_gate)
            {
                _scopes.Add(new ScopeObservation(
                    operation,
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetInt32(3)));
            }
        }
    }
}
