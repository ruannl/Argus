using argus.Server.Data;
using argus.Server.Security;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace argus.Server.Tests;

/// <summary>
/// Database-boundary isolation evidence. These tests connect through the same
/// restricted login as the normal host and deliberately omit application
/// ownership predicates. They are not HTTP tests.
/// </summary>
public sealed class DatabaseCustomerIsolationTests
{
    private static readonly string[] _protectedTables =
    [
        "financial_accounts",
        "categories",
        "merchant_tags",
        "merchant_aliases",
        "statement_imports",
        "statement_reconciliations",
        "transactions",
        "transaction_merchant_tags",
        "import_quota_locks",
        "import_reviews",
        "import_review_rows",
        "import_commit_receipts",
        "transaction_operations",
        "transaction_operation_items",
        "salary_cycle_state",
        "salary_cycle_starts",
        "savings_goals",
        "savings_goal_entries",
        "budget_plan_state",
        "category_budget_plans",
        "category_groups",
        "category_group_memberships",
        "category_group_state",
    ];

    [Fact]
    public async Task ReconciliationRequiresOwnedEndpointsAndUniqueConsistentDecisions()
    {
        await using IsolationFixture fixture = await IsolationFixture.CreateAsync();
        Guid customer = fixture.CustomerA;
        Guid account = fixture.AccountA;
        Guid first = Guid.NewGuid();
        Guid second = Guid.NewGuid();
        Task<int> Write(string sql) => fixture.RawMutationAsync(fixture.AuthorityA, sql);
        async Task Reject(string sql, string state) => Assert.Equal(state, (await fixture.RawExecuteAsync(fixture.AuthorityA, sql)).SqlState);
        string Link(Guid support, int slot, Guid target) => $"""
            INSERT INTO statement_reconciliations (customer_id, financial_account_id, supporting_import_id, source_slot, decision, target_transaction_id, supporting_date)
            VALUES ('{customer}', '{account}', '{support}', {slot}, 'match', '{target}', DATE '2025-01-06')
            """;
        foreach (Guid support in new[] { first, second })
        {
            Assert.Equal(1, await Write($"""
                INSERT INTO statement_imports (id, customer_id, financial_account_id, source_type, statement_label, statement_fingerprint, start_date, end_date, created_at, updated_at)
                VALUES ('{support}', '{customer}', '{account}', 'standard_bank_pdf', 'Evidence', '{support}', DATE '2025-01-01', DATE '2025-01-31', NOW(), NOW())
                """));
            Assert.Equal(1, await Write(Link(support, 1, fixture.TransactionA)));
        }
        await Reject(Link(first, 2, fixture.TransactionA), PostgresErrorCodes.UniqueViolation);
        await Reject(Link(first, 2, fixture.TransactionB), PostgresErrorCodes.ForeignKeyViolation);
        await Reject(Link(fixture.StatementB, 1, fixture.TransactionA), PostgresErrorCodes.ForeignKeyViolation);
        Guid otherAccount = Guid.NewGuid();
        Guid otherSupport = Guid.NewGuid();
        Assert.Equal(2, await Write($"""
            INSERT INTO financial_accounts (id, customer_id, display_name, created_at, updated_at)
            VALUES ('{otherAccount}', '{customer}', 'Second account', NOW(), NOW());
            INSERT INTO statement_imports (id, customer_id, financial_account_id, source_type, statement_label, statement_fingerprint, start_date, end_date, created_at, updated_at)
            VALUES ('{otherSupport}', '{customer}', '{otherAccount}', 'standard_bank_pdf', 'Other account', 'other', DATE '2025-01-01', DATE '2025-01-31', NOW(), NOW())
            """));
        await Reject(Link(otherSupport, 1, fixture.TransactionA), PostgresErrorCodes.ForeignKeyViolation);
        await Reject(Link(otherSupport, 1, fixture.TransactionA).Replace(account.ToString(), otherAccount.ToString()), PostgresErrorCodes.ForeignKeyViolation);
        await Reject(Link(first, 3, fixture.TransactionA).Replace(customer.ToString(), fixture.CustomerB.ToString()), PostgresErrorCodes.InsufficientPrivilege);
        await Reject(Link(first, 0, fixture.TransactionA), PostgresErrorCodes.CheckViolation);
        await Reject(Link(first, 2, fixture.TransactionA).Replace("'match'", "'separate'"), PostgresErrorCodes.CheckViolation);
        string noTarget = $"INSERT INTO statement_reconciliations (customer_id, financial_account_id, supporting_import_id, source_slot, decision) VALUES ('{customer}', '{account}', '{first}', 2, 'match')";
        await Reject(noTarget, PostgresErrorCodes.CheckViolation);
        await Reject(noTarget.Replace("'match'", "'other'"), PostgresErrorCodes.CheckViolation);
        Assert.Equal(1, await Write(noTarget.Replace("'match'", "'separate'")));
        await Reject(noTarget.Replace("'match'", "'skip'"), PostgresErrorCodes.UniqueViolation);
        await Reject("UPDATE statement_reconciliations SET source_slot = 4", PostgresErrorCodes.InsufficientPrivilege);
        await Reject("UPDATE statement_imports SET reconciliation_counts = NULL", PostgresErrorCodes.InsufficientPrivilege);
        Assert.Equal(1, await Write($"DELETE FROM statement_imports WHERE id = '{first}'"));
        Assert.Equal(1, await fixture.ScopeCountAsync(fixture.AuthorityA, "transactions"));
        Assert.Equal(2, await fixture.ScopeCountAsync(fixture.AuthorityA, "statement_reconciliations"));
        Assert.Equal(1, await Write($"DELETE FROM statement_imports WHERE id = '{fixture.StatementA}'"));
        Assert.Equal(0, await fixture.ScopeCountAsync(fixture.AuthorityA, "statement_reconciliations"));
        Assert.Equal(2, await fixture.ScopeCountAsync(fixture.AuthorityA, "statement_imports"));
    }

    [Fact]
    public async Task UnfilteredSelectsSeeOnlyTheAuthenticatedCustomer()
    {
        await using IsolationFixture fixture = await IsolationFixture.CreateAsync();
        foreach (string table in _protectedTables)
        {
            Assert.Equal(1, await fixture.ScopeCountAsync(fixture.AuthorityA, table));
            Assert.Equal(1, await fixture.ScopeCountAsync(fixture.AuthorityB, table));
        }
    }

    [Fact]
    public async Task MissingInvalidAndForeignAuthoritySeeNoProtectedRows()
    {
        await using IsolationFixture fixture = await IsolationFixture.CreateAsync();
        foreach (string table in _protectedTables)
        {
            Assert.Equal(0, await fixture.RawCountAsync(null, table));
            Assert.Equal(0, await fixture.RawCountAsync(new FinanceAuthority(fixture.CustomerC, Tokens.HashToken(Tokens.NewToken())), table));
            Assert.Equal(0, await fixture.RawCountAsync(new FinanceAuthority(Guid.NewGuid(), fixture.SessionAHash), table));
        }
    }

    [Fact]
    public async Task OmittedFilterUpdatesAndDeletesAffectOnlyOwnRows()
    {
        await using IsolationFixture fixture = await IsolationFixture.CreateAsync();
        var mutations = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["financial_accounts"] = "UPDATE financial_accounts SET display_name = 'isolation-probe'",
            ["categories"] = "UPDATE categories SET display_name = 'isolation-probe'",
            ["merchant_tags"] = "UPDATE merchant_tags SET display_name = 'isolation-probe'",
            ["merchant_aliases"] = "UPDATE merchant_aliases SET display_alias = 'isolation-probe'",
            ["statement_imports"] = "UPDATE statement_imports SET is_hidden = NOT is_hidden",
            ["statement_reconciliations"] = "DELETE FROM statement_reconciliations",
            ["transactions"] = "UPDATE transactions SET is_hidden_by_user = NOT is_hidden_by_user",
            ["transaction_merchant_tags"] = "DELETE FROM transaction_merchant_tags",
            ["import_quota_locks"] = "UPDATE import_quota_locks SET locked_at = clock_timestamp()",
            ["import_reviews"] = "UPDATE import_reviews SET status = 'Abandoned'",
            ["import_review_rows"] = "UPDATE import_review_rows SET skip = NOT skip",
            ["import_commit_receipts"] = "UPDATE import_commit_receipts SET updated_at = clock_timestamp()",
            ["transaction_operations"] = "UPDATE transaction_operations SET updated_at = clock_timestamp()",
            ["transaction_operation_items"] = "DELETE FROM transaction_operation_items",
            ["salary_cycle_state"] = "UPDATE salary_cycle_state SET revision = revision + 1",
            ["salary_cycle_starts"] = "DELETE FROM salary_cycle_starts",
            ["savings_goals"] = "UPDATE savings_goals SET name = 'isolation-probe'",
            ["budget_plan_state"] = "UPDATE budget_plan_state SET revision = revision + 1",
            ["category_budget_plans"] = "UPDATE category_budget_plans SET planned_amount = planned_amount + 1",
            ["category_groups"] = "UPDATE category_groups SET display_name = 'isolation-probe'",
            ["category_group_memberships"] = "UPDATE category_group_memberships SET updated_at = clock_timestamp()",
            ["category_group_state"] = "UPDATE category_group_state SET revision = revision + 1",
        };

        var beforeA = new Dictionary<string, string>(StringComparer.Ordinal);
        var beforeB = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string table in mutations.Keys)
        {
            beforeA[table] = await AdminDigestAsync(fixture, table, fixture.CustomerA);
            beforeB[table] = await AdminDigestAsync(fixture, table, fixture.CustomerB);
        }

        foreach ((string table, string sql) in mutations)
        {
            int affected = await fixture.RawMutationAsync(fixture.AuthorityA, sql);
            Assert.Equal(1, affected);
            int expectedOwnRows = sql.StartsWith("DELETE", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
            Assert.Equal(expectedOwnRows, await fixture.AdminCountAsync(table, fixture.CustomerA));
            Assert.Equal(1, await fixture.AdminCountAsync(table, fixture.CustomerB));
            string afterDigest = await AdminDigestAsync(fixture, table, fixture.CustomerA);
            Assert.True(beforeA[table] != afterDigest, $"A-side digest did not change for {table}");
            Assert.Equal(beforeB[table], await AdminDigestAsync(fixture, table, fixture.CustomerB));
        }

        var afterA = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string table in mutations.Keys)
        {
            afterA[table] = await AdminDigestAsync(fixture, table, fixture.CustomerA);
        }

        foreach ((string table, string sql) in mutations)
        {
            int affected = await fixture.RawMutationAsync(fixture.AuthorityB, sql);
            Assert.Equal(1, affected);
            Assert.Equal(afterA[table], await AdminDigestAsync(fixture, table, fixture.CustomerA));
            string afterBDigest = await AdminDigestAsync(fixture, table, fixture.CustomerB);
            Assert.True(beforeB[table] != afterBDigest, $"B-side digest did not change for {table}");
        }
    }

    [Fact]
    public async Task CrossCustomerInsertAndOwnershipChangesAreRejected()
    {
        await using IsolationFixture fixture = await IsolationFixture.CreateAsync();
        string accountInsert = $"""
            INSERT INTO financial_accounts (id, customer_id, display_name, currency, created_at, updated_at)
            VALUES ('{Guid.NewGuid()}', '{fixture.CustomerB}', 'forged', 'ZAR', NOW(), NOW())
            """;
        await AssertRejectedAsync(fixture, fixture.AuthorityA, accountInsert, "42501");

        string categoryUpdate = $"UPDATE categories SET customer_id = '{fixture.CustomerB}'";
        await AssertRejectedAsync(fixture, fixture.AuthorityA, categoryUpdate, "42501");

        string stateInsert = $"""
            INSERT INTO salary_cycle_state (customer_id, revision, updated_at)
            VALUES ('{fixture.CustomerB}', 1, NOW())
            """;
        await AssertRejectedAsync(fixture, fixture.AuthorityA, stateInsert, "42501");

        string startInsert = $"""
            INSERT INTO salary_cycle_starts (id, customer_id, start_date, created_at)
            VALUES ('{Guid.NewGuid()}', '{fixture.CustomerB}', DATE '2025-02-01', NOW())
            """;
        await AssertRejectedAsync(fixture, fixture.AuthorityA, startInsert, "42501");

        string aliasCrossTag = $"""
            INSERT INTO merchant_aliases (id, customer_id, display_alias, normalized_alias, merchant_tag_id, category_id, created_at, updated_at)
            VALUES ('{Guid.NewGuid()}', '{fixture.CustomerA}', 'cross', 'cross', '{fixture.TagB}', '{fixture.CategoryA}', NOW(), NOW())
            """;
        await AssertRejectedAsync(fixture, fixture.AuthorityA, aliasCrossTag, "23503");

        string goalCrossOwner = $"""
            INSERT INTO savings_goals (id, customer_id, goal_kind, name, target_amount, target_date, is_archived, version, created_at, updated_at)
            VALUES ('{Guid.NewGuid()}', '{fixture.CustomerB}', 'reserve', 'forged', 100.00, NULL, FALSE, 1, NOW(), NOW())
            """;
        await AssertRejectedAsync(fixture, fixture.AuthorityA, goalCrossOwner, "42501");

        string entryCrossOwner = $"""
            INSERT INTO savings_goal_entries (id, customer_id, goal_id, kind, amount, occurred_on, recorded_at)
            VALUES ('{Guid.NewGuid()}', '{fixture.CustomerB}', '{Guid.NewGuid()}', 'contribution', 10.00, DATE '2026-01-01', NOW())
            """;
        await AssertRejectedAsync(fixture, fixture.AuthorityA, entryCrossOwner, "42501");

        string budgetStateCrossOwner = $"""
            INSERT INTO budget_plan_state (customer_id, revision)
            VALUES ('{fixture.CustomerB}', 1)
            """;
        await AssertRejectedAsync(fixture, fixture.AuthorityA, budgetStateCrossOwner, "42501");

        string budgetPlanCrossOwner = $"""
            INSERT INTO category_budget_plans (customer_id, category_id, category_kind, planned_amount, changed_revision)
            VALUES ('{fixture.CustomerB}', '{fixture.CategoryB}', 'Expense', 1.00, 1)
            """;
        await AssertRejectedAsync(fixture, fixture.AuthorityA, budgetPlanCrossOwner, "42501");

        string budgetPlanCrossCategory = $"""
            INSERT INTO category_budget_plans (customer_id, category_id, category_kind, planned_amount, changed_revision)
            VALUES ('{fixture.CustomerA}', '{fixture.CategoryB}', 'Expense', 1.00, 1)
            """;
        await AssertRejectedAsync(fixture, fixture.AuthorityA, budgetPlanCrossCategory, "23503");

        string groupCrossOwner = $"""
            INSERT INTO category_groups (id, customer_id, display_name, normalized_name, created_at, updated_at)
            VALUES ('{Guid.NewGuid()}', '{fixture.CustomerB}', 'forged', 'forged', NOW(), NOW())
            """;
        await AssertRejectedAsync(fixture, fixture.AuthorityA, groupCrossOwner, "42501");

        string membershipCrossOwner = $"""
            INSERT INTO category_group_memberships (customer_id, category_id, category_kind, group_id, updated_at)
            VALUES ('{fixture.CustomerB}', '{fixture.CategoryB}', 'Expense', '{fixture.GroupB}', NOW())
            """;
        await AssertRejectedAsync(fixture, fixture.AuthorityA, membershipCrossOwner, "42501");

        string membershipCrossCategory = $"""
            INSERT INTO category_group_memberships (customer_id, category_id, category_kind, group_id, updated_at)
            VALUES ('{fixture.CustomerA}', '{fixture.CategoryB}', 'Expense', '{fixture.GroupA}', NOW())
            """;
        await AssertRejectedAsync(fixture, fixture.AuthorityA, membershipCrossCategory, "23503");

        await fixture.ExecuteAdminAsync(
            $"DELETE FROM category_group_memberships WHERE customer_id = '{fixture.CustomerA}'");
        string membershipCrossGroup = $"""
            INSERT INTO category_group_memberships (customer_id, category_id, category_kind, group_id, updated_at)
            VALUES ('{fixture.CustomerA}', '{fixture.CategoryA}', 'Expense', '{fixture.GroupB}', NOW())
            """;
        await AssertRejectedAsync(fixture, fixture.AuthorityA, membershipCrossGroup, "23503");
    }

    [Fact]
    public async Task GoalLedgerEntriesAreInsertAndReadOnly()
    {
        await using IsolationFixture fixture = await IsolationFixture.CreateAsync();

        await AssertRejectedAsync(fixture, fixture.AuthorityA,
            "UPDATE savings_goal_entries SET amount = amount + 1", "42501");
        await AssertRejectedAsync(fixture, fixture.AuthorityA,
            "DELETE FROM savings_goal_entries", "42501");
        Assert.Equal(1, await fixture.AdminCountAsync("savings_goal_entries", fixture.CustomerA));
    }

    [Fact]
    public async Task GoalIdentityKindCreationTimeAndDeleteAreDenied()
    {
        await using IsolationFixture fixture = await IsolationFixture.CreateAsync();

        await AssertRejectedAsync(fixture, fixture.AuthorityA,
            "UPDATE savings_goals SET goal_kind = 'planned_expense'", "42501");
        await AssertRejectedAsync(fixture, fixture.AuthorityA,
            $"UPDATE savings_goals SET customer_id = '{fixture.CustomerB}'", "42501");
        await AssertRejectedAsync(fixture, fixture.AuthorityA,
            "UPDATE savings_goals SET created_at = clock_timestamp()", "42501");
        await AssertRejectedAsync(fixture, fixture.AuthorityA,
            "DELETE FROM savings_goals", "42501");
        Assert.Equal(1, await fixture.AdminCountAsync("savings_goals", fixture.CustomerA));
    }

    [Fact]
    public async Task BudgetPlanIdentityKindAndStateDeleteAreDenied()
    {
        await using IsolationFixture fixture = await IsolationFixture.CreateAsync();

        await AssertRejectedAsync(fixture, fixture.AuthorityA,
            "UPDATE category_budget_plans SET category_kind = 'Income'", "42501");
        await AssertRejectedAsync(fixture, fixture.AuthorityA,
            $"UPDATE category_budget_plans SET customer_id = '{fixture.CustomerB}'", "42501");
        await AssertRejectedAsync(fixture, fixture.AuthorityA,
            $"UPDATE category_budget_plans SET category_id = '{Guid.NewGuid()}'", "42501");
        await AssertRejectedAsync(fixture, fixture.AuthorityA,
            "UPDATE budget_plan_state SET customer_id = customer_id", "42501");
        await AssertRejectedAsync(fixture, fixture.AuthorityA,
            "DELETE FROM budget_plan_state", "42501");

        Assert.Equal(1, await fixture.RawMutationAsync(fixture.AuthorityA,
            "UPDATE budget_plan_state SET revision = revision + 1"));
        Assert.Equal(1, await fixture.RawMutationAsync(fixture.AuthorityA,
            "UPDATE category_budget_plans SET planned_amount = planned_amount + 1"));
        Assert.Equal(1, await fixture.RawMutationAsync(fixture.AuthorityA,
            "DELETE FROM category_budget_plans"));
        Assert.Equal(0, await fixture.AdminCountAsync("category_budget_plans", fixture.CustomerA));
        Assert.Equal(1, await fixture.AdminCountAsync("budget_plan_state", fixture.CustomerA));
    }

    [Fact]
    public async Task GroupIdentityAndRevisionDeleteAreDenied()
    {
        await using IsolationFixture fixture = await IsolationFixture.CreateAsync();

        await AssertRejectedAsync(fixture, fixture.AuthorityA,
            "UPDATE category_groups SET created_at = clock_timestamp()", "42501");
        await AssertRejectedAsync(fixture, fixture.AuthorityA,
            $"UPDATE category_groups SET id = '{Guid.NewGuid()}'", "42501");
        await AssertRejectedAsync(fixture, fixture.AuthorityA,
            $"UPDATE category_groups SET customer_id = '{fixture.CustomerB}'", "42501");
        await AssertRejectedAsync(fixture, fixture.AuthorityA,
            "UPDATE category_group_memberships SET category_kind = 'Income'", "42501");
        await AssertRejectedAsync(fixture, fixture.AuthorityA,
            $"UPDATE category_group_memberships SET category_id = '{Guid.NewGuid()}'", "42501");
        await AssertRejectedAsync(fixture, fixture.AuthorityA,
            "UPDATE category_group_state SET customer_id = customer_id", "42501");
        await AssertRejectedAsync(fixture, fixture.AuthorityA,
            "DELETE FROM category_group_state", "42501");

        Assert.Equal(1, await fixture.RawMutationAsync(fixture.AuthorityA,
            "UPDATE category_groups SET display_name = display_name"));
        Assert.Equal(1, await fixture.RawMutationAsync(fixture.AuthorityA,
            "UPDATE category_group_memberships SET group_id = group_id"));
        Assert.Equal(1, await fixture.RawMutationAsync(fixture.AuthorityA,
            "UPDATE category_group_state SET revision = revision + 1"));
        Assert.Equal(1, await fixture.RawMutationAsync(fixture.AuthorityA,
            "DELETE FROM category_group_memberships"));
        Assert.Equal(1, await fixture.RawMutationAsync(fixture.AuthorityA,
            "DELETE FROM category_groups"));
        Assert.Equal(0, await fixture.AdminCountAsync("category_groups", fixture.CustomerA));
        Assert.Equal(1, await fixture.AdminCountAsync("category_group_state", fixture.CustomerA));
    }

    [Fact]
    public async Task UnverifiedSubscriberAndAdminFlagDoNotBypassAuthority()
    {
        await using IsolationFixture fixture = await IsolationFixture.CreateAsync();
        var unverified = new FinanceAuthority(fixture.CustomerC, fixture.SessionCHash);
        await Assert.ThrowsAsync<FinanceAuthorityException>(() =>
            fixture.ScopeCountAsync(unverified, "financial_accounts"));

        await fixture.ExecuteAdminAsync($"UPDATE customers SET is_admin = TRUE WHERE id = '{fixture.CustomerB}'");
        Assert.Equal(1, await fixture.ScopeCountAsync(fixture.AuthorityB, "financial_accounts"));
        Assert.Equal(0, await fixture.RawCountAsync(fixture.AuthorityA, "financial_accounts", customerPredicate: fixture.CustomerB));
    }

    private static async Task<long> RuntimeAccountCountAsync(string runtimeUrl, Guid? customerId, string? sessionHash)
    {
        await using var connection = new NpgsqlConnection(PersistenceOptions.BuildConnectionString(runtimeUrl));
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        if (customerId is not null && sessionHash is not null)
        {
            await using var set = connection.CreateCommand();
            set.Transaction = transaction;
            set.CommandText = """
                SELECT set_config('argus.customer_id', @customer, true),
                       set_config('argus.session_hash', @hash, true),
                       set_config('argus.transaction_id', pg_current_xact_id()::text, true)
                """;
            set.Parameters.AddWithValue("customer", customerId.Value.ToString("D"));
            set.Parameters.AddWithValue("hash", sessionHash);
            await set.ExecuteNonQueryAsync();
        }
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT COUNT(*)::bigint FROM financial_accounts";
        long count = Convert.ToInt64(await command.ExecuteScalarAsync());
        await transaction.RollbackAsync();
        return count;
    }

    [Fact]
    public async Task StaleTransactionIdentifierCannotAuthorizeAProtectedRead()
    {
        await using IsolationFixture fixture = await IsolationFixture.CreateAsync();
        string staleTransactionId = await fixture.BeginAndCaptureTransactionIdAsync(fixture.AuthorityA);
        Assert.Equal(0, await fixture.RawCountWithTransactionIdAsync(fixture.AuthorityA, staleTransactionId, "financial_accounts"));
        Assert.Equal(0, await fixture.RawCountWithTransactionIdAsync(fixture.AuthorityA, "1", "financial_accounts"));
    }

    [Fact]
    public async Task NormalStartupRejectsPrivilegedLoginAssumingRuntimeRole()
    {
        await using IsolationFixture fixture = await IsolationFixture.CreateAsync();
        string url = PersistenceTestSupport.SchemaUrl(
            DatabaseRoleFixture.AppendRole(fixture.DatabaseUrl, DatabaseIsolationContract.RuntimeRole),
            fixture.Schema);
        var options = PersistenceOptions.Build(url);
        await using var context = new ArgusDbContext(options);
        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            IsolationSchemaValidator.ValidateAsync(context, requireRuntimeLogin: true, CancellationToken.None));
        Assert.Contains("must authenticate as", exception.Message);
    }

    [Fact]
    public async Task StartupValidationRejectsBroadenedRuntimePolicy()
    {
        await using IsolationFixture fixture = await IsolationFixture.CreateAsync();
        await MutateAdminAsync(fixture, $"""
            ALTER POLICY {DatabaseIsolationContract.RuntimePolicy} ON {fixture.Schema}.financial_accounts
                USING (true) WITH CHECK (true);
            """);
        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(() => ValidateOwnerAsync(fixture));
        Assert.Contains("does not enforce customer equality", exception.Message);
    }

    [Fact]
    public async Task StartupValidationRejectsChangedAuthorityFunctionBody()
    {
        await using IsolationFixture fixture = await IsolationFixture.CreateAsync();
        await MutateAdminAsync(fixture, $"""
            CREATE OR REPLACE FUNCTION {fixture.Schema}.{DatabaseIsolationContract.AuthorityFunction}() RETURNS uuid
            LANGUAGE plpgsql VOLATILE PARALLEL UNSAFE SECURITY INVOKER
            SET search_path TO {fixture.Schema}, pg_catalog, pg_temp
            AS $fn$ BEGIN RETURN NULL; END $fn$;
            """);
        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(() => ValidateOwnerAsync(fixture));
        Assert.Contains("body differs", exception.Message);
    }

    [Fact]
    public async Task StartupValidationRejectsCaseChangedFunctionBody()
    {
        await using IsolationFixture fixture = await IsolationFixture.CreateAsync();
        string changedBody = CustomerIsolationSql.AuthorityFunctionBody.Replace(
            "INTERVAL '30 minutes'", "INTERVAL '30 MINUTES'", StringComparison.Ordinal);
        Assert.NotEqual(CustomerIsolationSql.AuthorityFunctionBody, changedBody);
        await MutateAdminAsync(fixture, $"""
            CREATE OR REPLACE FUNCTION {fixture.Schema}.{DatabaseIsolationContract.AuthorityFunction}() RETURNS uuid
            LANGUAGE plpgsql VOLATILE PARALLEL UNSAFE SECURITY INVOKER
            SET search_path TO {fixture.Schema}, pg_catalog, pg_temp
            AS $fn$
            {changedBody}
            $fn$;
            """);
        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(() => ValidateOwnerAsync(fixture));
        Assert.Contains("body differs", exception.Message);
    }

    [Fact]
    public async Task StartupValidationRejectsFunctionGrantOption()
    {
        await using IsolationFixture fixture = await IsolationFixture.CreateAsync();
        await MutateAdminAsync(fixture, $"""
            GRANT EXECUTE ON FUNCTION {fixture.Schema}.{DatabaseIsolationContract.AuthorityFunction}()
                TO {DatabaseIsolationContract.RuntimeRole} WITH GRANT OPTION;
            """);
        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(() => ValidateOwnerAsync(fixture));
        Assert.Contains("grants EXECUTE beyond owner and runtime", exception.Message);
    }

    [Fact]
    public async Task StartupValidationRejectsBroadGrantOnLedgerTable()
    {
        await using IsolationFixture fixture = await IsolationFixture.CreateAsync();
        await MutateAdminAsync(fixture, $"GRANT TRUNCATE ON {fixture.Schema}.\"__EFMigrationsHistory\" TO {DatabaseIsolationContract.RuntimeRole};");
        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(() => ValidateOwnerAsync(fixture));
        Assert.Contains("table or column grants differ", exception.Message);
    }

    private static async Task MutateAdminAsync(IsolationFixture fixture, string sql)
    {
        await using NpgsqlConnection connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(
            PersistenceTestSupport.SchemaUrl(fixture.DatabaseUrl, fixture.Schema));
        await PersistenceTestSupport.ExecuteAsync(connection, sql);
    }

    private static async Task ValidateOwnerAsync(IsolationFixture fixture)
    {
        var options = PersistenceOptions.Build(DatabaseRoleFixture.MigrationSchemaUrl(fixture.DatabaseUrl, fixture.Schema));
        await using var context = new ArgusDbContext(options);
        await IsolationSchemaValidator.ValidateAsync(context, requireRuntimeLogin: false, CancellationToken.None);
    }

    private static async Task<string> AdminDigestAsync(IsolationFixture fixture, string table, Guid customerId)
    {
        await using var connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(
            PersistenceTestSupport.SchemaUrl(fixture.DatabaseUrl, fixture.Schema));
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COALESCE(md5(string_agg(t::text, '|' ORDER BY t::text)), 'empty') FROM {table} t WHERE customer_id = '{customerId}'";
        return (string)(await command.ExecuteScalarAsync())!;
    }

    private static async Task AssertRejectedAsync(IsolationFixture fixture,
                                                  FinanceAuthority authority,
                                                  string sql,
                                                  string expectedSqlState)
    {
        PostgresException exception = await fixture.RawExecuteAsync(authority, sql);
        Assert.Equal(expectedSqlState, exception.SqlState);
    }

    private sealed class IsolationFixture : IAsyncDisposable
    {
        private IsolationFixture(string databaseUrl,
                                 string schema,
                                 string runtimeSchemaUrl,
                                 Guid customerA,
                                 Guid customerB,
                                 Guid customerC,
                                 Guid accountA,
                                 Guid accountB,
                                 Guid categoryA,
                                 Guid categoryB,
                                 Guid tagA,
                                 Guid tagB,
                                 Guid statementA,
                                 Guid statementB,
                                 Guid transactionA,
                                 Guid transactionB,
                                 Guid reviewA,
                                 Guid reviewB,
                                 Guid operationA,
                                 Guid operationB,
                                 Guid groupA,
                                 Guid groupB,
                                 string sessionAHash,
                                 string sessionBHash,
                                 string sessionCHash,
                                 IDbContextFactory<ArgusDbContext> contextFactory)
        {
            DatabaseUrl = databaseUrl;
            Schema = schema;
            RuntimeSchemaUrl = runtimeSchemaUrl;
            CustomerA = customerA;
            CustomerB = customerB;
            CustomerC = customerC;
            AccountA = accountA;
            AccountB = accountB;
            CategoryA = categoryA;
            CategoryB = categoryB;
            TagA = tagA;
            TagB = tagB;
            StatementA = statementA;
            StatementB = statementB;
            TransactionA = transactionA;
            TransactionB = transactionB;
            ReviewA = reviewA;
            ReviewB = reviewB;
            OperationA = operationA;
            OperationB = operationB;
            GroupA = groupA;
            GroupB = groupB;
            SessionAHash = sessionAHash;
            SessionBHash = sessionBHash;
            SessionCHash = sessionCHash;
            ContextFactory = contextFactory;
            AuthorityA = new FinanceAuthority(customerA, sessionAHash);
            AuthorityB = new FinanceAuthority(customerB, sessionBHash);
        }

        public string DatabaseUrl { get; }
        public string Schema { get; }
        public string RuntimeSchemaUrl { get; }
        public Guid CustomerA { get; }
        public Guid CustomerB { get; }
        public Guid CustomerC { get; }
        public Guid AccountA { get; }
        public Guid AccountB { get; }
        public Guid CategoryA { get; }
        public Guid CategoryB { get; }
        public Guid TagA { get; }
        public Guid TagB { get; }
        public Guid StatementA { get; }
        public Guid StatementB { get; }
        public Guid TransactionA { get; }
        public Guid TransactionB { get; }
        public Guid ReviewA { get; }
        public Guid ReviewB { get; }
        public Guid OperationA { get; }
        public Guid OperationB { get; }
        public Guid GroupA { get; }
        public Guid GroupB { get; }
        public string SessionAHash { get; }
        public string SessionBHash { get; }
        public string SessionCHash { get; }
        public FinanceAuthority AuthorityA { get; }
        public FinanceAuthority AuthorityB { get; }
        public IDbContextFactory<ArgusDbContext> ContextFactory { get; }

        public static async Task<IsolationFixture> CreateAsync()
        {
            string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
            string schema = "isolation_" + Guid.NewGuid().ToString("N");
            string schemaUrl = PersistenceTestSupport.SchemaUrl(databaseUrl, schema);
            await PersistenceTestSupport.CreateDedicatedDatabaseAsync(databaseUrl, schema);
            await PersistenceTestSupport.RunCoordinatorAsync(schemaUrl);

            Guid customerA = Guid.NewGuid();
            Guid customerB = Guid.NewGuid();
            Guid customerC = Guid.NewGuid();
            Guid accountA = Guid.NewGuid();
            Guid accountB = Guid.NewGuid();
            Guid categoryA = Guid.NewGuid();
            Guid categoryB = Guid.NewGuid();
            Guid tagA = Guid.NewGuid();
            Guid tagB = Guid.NewGuid();
            Guid statementA = Guid.NewGuid();
            Guid statementB = Guid.NewGuid();
            Guid transactionA = Guid.NewGuid();
            Guid transactionB = Guid.NewGuid();
            Guid reviewA = Guid.NewGuid();
            Guid reviewB = Guid.NewGuid();
            Guid operationA = Guid.NewGuid();
            Guid operationB = Guid.NewGuid();
            Guid groupA = Guid.NewGuid();
            Guid groupB = Guid.NewGuid();
            string sessionAHash = Tokens.HashToken(Tokens.NewToken());
            string sessionBHash = Tokens.HashToken(Tokens.NewToken());
            string sessionCHash = Tokens.HashToken(Tokens.NewToken());

            await using var connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(schemaUrl);
            await PersistenceTestSupport.ExecuteAsync(connection, $"""
                INSERT INTO customers (id, canonical_email, password_hash, email_verified_at, subscriber_activated_at, created_at, updated_at)
                VALUES
                    ('{customerA}', 'a-{Guid.NewGuid():N}@example.test', 'hash', NOW(), NOW(), NOW(), NOW()),
                    ('{customerB}', 'b-{Guid.NewGuid():N}@example.test', 'hash', NOW(), NOW(), NOW(), NOW()),
                    ('{customerC}', 'c-{Guid.NewGuid():N}@example.test', 'hash', NULL, NULL, NOW(), NOW());

                INSERT INTO sessions (id, customer_id, token_hash, expires_at, last_seen_at, created_at)
                VALUES
                    ('{Guid.NewGuid()}', '{customerA}', '{sessionAHash}', NOW() + INTERVAL '1 hour', NOW(), NOW()),
                    ('{Guid.NewGuid()}', '{customerB}', '{sessionBHash}', NOW() + INTERVAL '1 hour', NOW(), NOW()),
                    ('{Guid.NewGuid()}', '{customerC}', '{sessionCHash}', NOW() + INTERVAL '1 hour', NOW(), NOW());

                INSERT INTO financial_accounts (id, customer_id, display_name, currency, created_at, updated_at)
                VALUES
                    ('{accountA}', '{customerA}', 'A account', 'ZAR', NOW(), NOW()),
                    ('{accountB}', '{customerB}', 'B account', 'ZAR', NOW(), NOW());

                INSERT INTO categories (id, customer_id, display_name, normalized_name, kind, is_system, is_default, is_archived, sort_order, created_at, updated_at)
                VALUES
                    ('{categoryA}', '{customerA}', 'A category', 'a category', 'Expense', FALSE, FALSE, FALSE, 100, NOW(), NOW()),
                    ('{categoryB}', '{customerB}', 'B category', 'b category', 'Expense', FALSE, FALSE, FALSE, 100, NOW(), NOW());

                INSERT INTO merchant_tags (id, customer_id, display_name, normalized_name, created_at, updated_at)
                VALUES
                    ('{tagA}', '{customerA}', 'A tag', 'a tag', NOW(), NOW()),
                    ('{tagB}', '{customerB}', 'B tag', 'b tag', NOW(), NOW());

                INSERT INTO merchant_aliases (id, customer_id, display_alias, normalized_alias, merchant_tag_id, category_id, created_at, updated_at)
                VALUES
                    ('{Guid.NewGuid()}', '{customerA}', 'A alias', 'a alias', '{tagA}', '{categoryA}', NOW(), NOW()),
                    ('{Guid.NewGuid()}', '{customerB}', 'B alias', 'b alias', '{tagB}', '{categoryB}', NOW(), NOW());

                INSERT INTO statement_imports (id, customer_id, financial_account_id, source_type, statement_label, statement_fingerprint, start_date, end_date, created_at, updated_at)
                VALUES
                    ('{statementA}', '{customerA}', '{accountA}', 'generic_csv', 'A statement', 'fp-a', DATE '2025-01-01', DATE '2025-01-31', NOW(), NOW()),
                    ('{statementB}', '{customerB}', '{accountB}', 'generic_csv', 'B statement', 'fp-b', DATE '2025-01-01', DATE '2025-01-31', NOW(), NOW());

                INSERT INTO transactions (id, customer_id, financial_account_id, statement_import_id, transaction_date, description, normalized_description, amount, category_id, source_type, source_row_number, identity_key, created_at, updated_at)
                VALUES
                    ('{transactionA}', '{customerA}', '{accountA}', '{statementA}', DATE '2025-01-05', 'A row', 'a row', -10.00, '{categoryA}', 'generic_csv', 1, 'key-a', NOW(), NOW()),
                    ('{transactionB}', '{customerB}', '{accountB}', '{statementB}', DATE '2025-01-05', 'B row', 'b row', -20.00, '{categoryB}', 'generic_csv', 1, 'key-b', NOW(), NOW());

                INSERT INTO statement_reconciliations (customer_id, financial_account_id, supporting_import_id, source_slot, decision)
                VALUES ('{customerA}', '{accountA}', '{statementA}', 1, 'skip'), ('{customerB}', '{accountB}', '{statementB}', 1, 'skip');

                INSERT INTO transaction_merchant_tags (transaction_id, merchant_tag_id, customer_id)
                VALUES
                    ('{transactionA}', '{tagA}', '{customerA}'),
                    ('{transactionB}', '{tagB}', '{customerB}');

                INSERT INTO import_quota_locks (customer_id) VALUES ('{customerA}'), ('{customerB}');

                INSERT INTO import_reviews (id, customer_id, financial_account_id, source_kind, parser_config, currency, start_date, end_date, version, status, expires_at, account_import_version, duplicate_policy_version, statement_fingerprint, summary_hash, total_rows, imported_count, suppressed_count, skipped_count, possible_duplicate_count, exact_override_count, statement_override, statement_override_count, payload_bytes, created_at, updated_at)
                VALUES
                    ('{reviewA}', '{customerA}', '{accountA}', 'generic_csv', jsonb_build_object(), 'ZAR', DATE '2025-01-01', DATE '2025-01-31', 1, 'Prepared', NOW() + INTERVAL '1 hour', 0, 1, 'fp-a', 'hash-a', 0, 0, 0, 0, 0, 0, FALSE, 0, 0, NOW(), NOW()),
                    ('{reviewB}', '{customerB}', '{accountB}', 'generic_csv', jsonb_build_object(), 'ZAR', DATE '2025-01-01', DATE '2025-01-31', 1, 'Prepared', NOW() + INTERVAL '1 hour', 0, 1, 'fp-b', 'hash-b', 0, 0, 0, 0, 0, 0, FALSE, 0, 0, NOW(), NOW());

                INSERT INTO import_review_rows (row_id, review_id, customer_id, source_line, source_row_number, raw_values, description, normalized_description, amount_cents, validation_codes, warnings, suggested_category_id, selected_category_id, created_at, updated_at)
                VALUES
                    ('{Guid.NewGuid()}', '{reviewA}', '{customerA}', 1, 1, jsonb_build_object(), 'A row', 'a row', -1000, '[]'::jsonb, '[]'::jsonb, '{categoryA}', '{categoryA}', NOW(), NOW()),
                    ('{Guid.NewGuid()}', '{reviewB}', '{customerB}', 1, 1, jsonb_build_object(), 'B row', 'b row', -2000, '[]'::jsonb, '[]'::jsonb, '{categoryB}', '{categoryB}', NOW(), NOW());

                INSERT INTO import_commit_receipts (id, customer_id, operation_id, financial_account_id, request_digest, state, statement_import_id, result, created_at, updated_at)
                VALUES
                    ('{Guid.NewGuid()}', '{customerA}', '{Guid.NewGuid()}', '{accountA}', 'digest-a', 'Committed', '{statementA}', jsonb_build_object(), NOW(), NOW()),
                    ('{Guid.NewGuid()}', '{customerB}', '{Guid.NewGuid()}', '{accountB}', 'digest-b', 'Committed', '{statementB}', jsonb_build_object(), NOW(), NOW());

                INSERT INTO transaction_operations (customer_id, operation_id, status, selection_mode, request_digest, action, target_stamps, selected_count, changed_count, unchanged_count, captured_at, expires_at, applied_at, terminal_at, created_at, updated_at)
                VALUES
                    ('{customerA}', '{operationA}', 'Applied', 'explicit', 'request-a', jsonb_build_object(), jsonb_build_object(), 0, 0, 0, NOW() - INTERVAL '2 minutes', NOW() + INTERVAL '1 hour', NOW(), NOW(), NOW(), NOW()),
                    ('{customerB}', '{operationB}', 'Applied', 'explicit', 'request-b', jsonb_build_object(), jsonb_build_object(), 0, 0, 0, NOW() - INTERVAL '2 minutes', NOW() + INTERVAL '1 hour', NOW(), NOW(), NOW(), NOW());

                INSERT INTO transaction_operation_items (customer_id, operation_id, transaction_id, transaction_version, financial_account_id, statement_import_id, ordinal)
                VALUES
                    ('{customerA}', '{operationA}', '{transactionA}', 1, '{accountA}', '{statementA}', 0),
                    ('{customerB}', '{operationB}', '{transactionB}', 1, '{accountB}', '{statementB}', 0);

                INSERT INTO salary_cycle_state (customer_id, revision, updated_at)
                VALUES ('{customerA}', 1, NOW()), ('{customerB}', 1, NOW());

                INSERT INTO salary_cycle_starts (id, customer_id, start_date, created_at)
                VALUES
                    ('{Guid.NewGuid()}', '{customerA}', DATE '2025-01-05', NOW()),
                    ('{Guid.NewGuid()}', '{customerB}', DATE '2025-01-05', NOW());

                INSERT INTO savings_goals (id, customer_id, goal_kind, name, target_amount, target_date, is_archived, archived_at, version, created_at, updated_at)
                VALUES
                    ('{Guid.NewGuid()}', '{customerA}', 'reserve', 'A goal', 10000.00, NULL, FALSE, NULL, 1, NOW(), NOW()),
                    ('{Guid.NewGuid()}', '{customerB}', 'planned_expense', 'B goal', 10000.00, DATE '2026-12-31', FALSE, NULL, 1, NOW(), NOW());

                INSERT INTO savings_goal_entries (id, customer_id, goal_id, kind, amount, source, refund_retained, occurred_on, note, reverses_entry_id, recorded_at)
                SELECT gen_random_uuid(), customer_id, id, 'contribution', 1000.00, NULL, NULL, DATE '2026-01-01', NULL, NULL, NOW()
                FROM savings_goals;

                INSERT INTO budget_plan_state (customer_id, revision)
                VALUES ('{customerA}', 1), ('{customerB}', 1);

                INSERT INTO category_budget_plans (customer_id, category_id, category_kind, planned_amount, changed_revision)
                VALUES
                    ('{customerA}', '{categoryA}', 'Expense', 1000.00, 1),
                    ('{customerB}', '{categoryB}', 'Expense', 2000.00, 1);

                INSERT INTO category_groups (id, customer_id, display_name, normalized_name, created_at, updated_at)
                VALUES
                    ('{groupA}', '{customerA}', 'A group', 'a group', NOW(), NOW()),
                    ('{groupB}', '{customerB}', 'B group', 'b group', NOW(), NOW());

                INSERT INTO category_group_memberships (customer_id, category_id, category_kind, group_id, updated_at)
                VALUES
                    ('{customerA}', '{categoryA}', 'Expense', '{groupA}', NOW()),
                    ('{customerB}', '{categoryB}', 'Expense', '{groupB}', NOW());

                INSERT INTO category_group_state (customer_id, revision, updated_at)
                VALUES ('{customerA}', 1, NOW()), ('{customerB}', 1, NOW());
                """);

            string runtimeUrl = DatabaseRoleFixture.RuntimeSchemaUrl(databaseUrl, schema);
            var options = PersistenceOptions.Build(runtimeUrl);
            var factory = new TestContextFactory(options);

            return new IsolationFixture(databaseUrl, schema, runtimeUrl, customerA, customerB, customerC,
                accountA, accountB, categoryA, categoryB, tagA, tagB, statementA, statementB,
                transactionA, transactionB, reviewA, reviewB, operationA, operationB,
                groupA, groupB, sessionAHash, sessionBHash, sessionCHash, factory);
        }

        public async Task<int> ScopeCountAsync(FinanceAuthority authority, string table)
        {
            await using var scope = await CustomerDbScope.OpenSharedAsync(ContextFactory, authority);
            string sql = string.Concat("SELECT COUNT(*)::int AS \"Value\" FROM ", table);
            int count = await scope.Context.Database
                .SqlQueryRaw<int>(sql)
                .SingleAsync();
            await scope.CommitAsync();

            return count;
        }

        public async Task<int> RawCountAsync(FinanceAuthority? authority, string table, Guid? customerPredicate = null)
        {
            await using var connection = new NpgsqlConnection(PersistenceOptions.BuildConnectionString(RuntimeSchemaUrl));
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            if (authority is not null)
            {
                await SetAuthorityAsync(connection, transaction, authority);
            }

            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = customerPredicate is null
                ? $"SELECT COUNT(*)::int FROM {table}"
                : $"SELECT COUNT(*)::int FROM {table} WHERE customer_id = '{customerPredicate}'";
            int count = Convert.ToInt32(await command.ExecuteScalarAsync());
            await transaction.RollbackAsync();

            return count;
        }

        public async Task<int> RawMutationAsync(FinanceAuthority authority, string sql)
        {
            await using var connection = new NpgsqlConnection(PersistenceOptions.BuildConnectionString(RuntimeSchemaUrl));
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await SetAuthorityAsync(connection, transaction, authority);
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            int affected = await command.ExecuteNonQueryAsync();
            await transaction.CommitAsync();

            return affected;
        }

        public async Task<PostgresException> RawExecuteAsync(FinanceAuthority authority, string sql)
        {
            await using var connection = new NpgsqlConnection(PersistenceOptions.BuildConnectionString(RuntimeSchemaUrl));
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            try
            {
                await SetAuthorityAsync(connection, transaction, authority);
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = sql;
                await command.ExecuteNonQueryAsync();
                await transaction.RollbackAsync();
                throw new InvalidOperationException("expected the statement to be rejected");
            }
            catch (PostgresException exception)
            {
                await transaction.RollbackAsync();
                return exception;
            }
        }

        public async Task<int> AdminCountAsync(string table, Guid customerId)
        {
            await using var connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(
                PersistenceTestSupport.SchemaUrl(DatabaseUrl, Schema));
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT COUNT(*)::int FROM {table} WHERE customer_id = '{customerId}'";
            return Convert.ToInt32(await command.ExecuteScalarAsync());
        }

        public async Task<string> BeginAndCaptureTransactionIdAsync(FinanceAuthority authority)
        {
            await using var connection = new NpgsqlConnection(PersistenceOptions.BuildConnectionString(RuntimeSchemaUrl));
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await SetAuthorityAsync(connection, transaction, authority);
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT current_setting('argus.transaction_id', true)";
            string id = (string)(await command.ExecuteScalarAsync())!;
            await transaction.RollbackAsync();
            return id;
        }

        public async Task<int> RawCountWithTransactionIdAsync(FinanceAuthority authority, string transactionId, string table)
        {
            await using var connection = new NpgsqlConnection(PersistenceOptions.BuildConnectionString(RuntimeSchemaUrl));
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await using (var set = connection.CreateCommand())
            {
                set.Transaction = transaction;
                set.CommandText = """
                    SELECT set_config('argus.customer_id', @customer, true),
                           set_config('argus.session_hash', @hash, true),
                           set_config('argus.transaction_id', @transaction, true)
                    """;
                set.Parameters.AddWithValue("customer", authority.CustomerId.ToString("D"));
                set.Parameters.AddWithValue("hash", authority.SessionHash);
                set.Parameters.AddWithValue("transaction", transactionId);
                await set.ExecuteNonQueryAsync();
            }
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"SELECT COUNT(*)::int FROM {table}";
            int count = Convert.ToInt32(await command.ExecuteScalarAsync());
            await transaction.RollbackAsync();
            return count;
        }

        public async Task ExecuteAdminAsync(string sql)
        {
            await using var connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(
                PersistenceTestSupport.SchemaUrl(DatabaseUrl, Schema));
            await PersistenceTestSupport.ExecuteAsync(connection, sql);
        }

        public async ValueTask DisposeAsync()
        {
            await PersistenceTestSupport.DropDedicatedDatabaseAsync(DatabaseUrl, Schema);
        }

        private static async Task SetAuthorityAsync(NpgsqlConnection connection,
                                                    NpgsqlTransaction transaction,
                                                    FinanceAuthority authority)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                SELECT set_config('argus.customer_id', @customer, true),
                       set_config('argus.session_hash', @hash, true),
                       set_config('argus.transaction_id', pg_current_xact_id()::text, true)
                """;
            command.Parameters.AddWithValue("customer", authority.CustomerId.ToString("D"));
            command.Parameters.AddWithValue("hash", authority.SessionHash);
            await command.ExecuteNonQueryAsync();
        }
    }

    private sealed class TestContextFactory(DbContextOptions<ArgusDbContext> options) : IDbContextFactory<ArgusDbContext>
    {
        public ArgusDbContext CreateDbContext() => new(options);

        public Task<ArgusDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());
    }
}
