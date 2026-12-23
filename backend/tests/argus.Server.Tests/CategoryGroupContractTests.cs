using System.Net;
using System.Text.Json;
using Npgsql;

namespace argus.Server.Tests;

public sealed class CategoryGroupContractTests(KitFactory factory) : BudgetTestBase(factory)
{
    private const string GroupsPath = "/v1/finance/category-groups";

    private async Task<JsonElement> ListSnapshotAsync(string session)
    {
        HttpResponseMessage response = await SendAsync(Get(GroupsPath, session: session));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        return await BodyAsync(response);
    }

    private async Task<HttpResponseMessage> CreateGroupAsync(string session, string name, string expectedRevision) =>
        await SendAsync(Post(GroupsPath, Json(new { display_name = name, expected_revision = expectedRevision }), session: session));

    private async Task<HttpResponseMessage> RenameGroupAsync(string session, Guid groupId, string name, string expectedRevision) =>
        await SendAsync(Patch($"{GroupsPath}/{groupId}", Json(new { display_name = name, expected_revision = expectedRevision }), session: session));

    private async Task<HttpResponseMessage> DeleteGroupAsync(string session, Guid groupId, string expectedRevision) =>
        await SendAsync(DeleteJson($"{GroupsPath}/{groupId}", Json(new { expected_revision = expectedRevision }), session: session));

    private async Task<HttpResponseMessage> SetMembershipAsync(string session,
                                                               Guid categoryId,
                                                               Guid? groupId,
                                                               string expectedRevision) =>
        await SendAsync(Patch(
            $"{GroupsPath}/memberships/{categoryId}",
            Json(new { group_id = groupId, expected_revision = expectedRevision }),
            session: session));

    private async Task<HttpResponseMessage> ApplySuggestedGroupAsync(string session,
                                                                     string displayName,
                                                                     string expectedRevision) =>
        await SendAsync(Post(
            $"{GroupsPath}/suggested",
            Json(new { display_name = displayName, expected_revision = expectedRevision }),
            session: session));

    private static Guid GroupIdByName(JsonElement snapshot, string name)
    {
        foreach (JsonElement group in snapshot.GetProperty("groups").EnumerateArray())
        {
            if (string.Equals(group.GetProperty("display_name").GetString(), name, StringComparison.Ordinal))
            {
                return group.GetProperty("id").GetGuid();
            }
        }

        throw new InvalidOperationException($"group '{name}' missing from snapshot");
    }

    private static JsonElement CategoryRow(JsonElement snapshot, Guid categoryId)
    {
        foreach (JsonElement category in snapshot.GetProperty("categories").EnumerateArray())
        {
            if (category.GetProperty("id").GetGuid() == categoryId)
            {
                return category;
            }
        }

        throw new InvalidOperationException("category missing from group snapshot");
    }

    private async Task<long> GroupStateRowsAsync(Guid customerId) =>
        await ScalarAsync($"SELECT COUNT(*) FROM category_group_state WHERE customer_id = '{customerId}'");

    private async Task<long> GroupRowsAsync(Guid customerId) =>
        await ScalarAsync($"SELECT COUNT(*) FROM category_groups WHERE customer_id = '{customerId}'");

    private async Task<Guid?> MembershipGroupAsync(Guid customerId, Guid categoryId)
    {
        string? value = await StringScalarAsync(
            $"SELECT group_id::text FROM category_group_memberships WHERE customer_id = '{customerId}' AND category_id = '{categoryId}'");

        return value is null ? null : Guid.Parse(value);
    }

    private async Task<long> GroupRevisionRowAsync(Guid customerId) =>
        await ScalarAsync($"SELECT COALESCE((SELECT revision FROM category_group_state WHERE customer_id = '{customerId}'), 0)");

    [Fact]
    public async Task MemberCreatesRenamesAndRemovesGroupsWithoutChangingCategoriesOrTransactions()
    {
        var (session, customerId) = await NewCustomerAsync();

        JsonElement empty = await ListSnapshotAsync(session);
        Assert.Equal("0", empty.GetProperty("revision").GetString());
        Assert.Equal(0, empty.GetProperty("groups").GetArrayLength());
        Assert.Equal(0, empty.GetProperty("categories").GetArrayLength());
        Assert.Equal(0L, await GroupStateRowsAsync(customerId));
        Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM categories WHERE customer_id = '{customerId}'"));

        Guid fuelCategory = await CategoryIdAsync(session, "Fuel");
        JsonElement seeded = await ListSnapshotAsync(session);
        Assert.Equal("1", seeded.GetProperty("revision").GetString());
        Assert.Equal(1, seeded.GetProperty("groups").GetArrayLength());
        Guid housingGroup = GroupIdByName(seeded, "Housing");
        Assert.Equal(JsonValueKind.Null, CategoryRow(seeded, fuelCategory).GetProperty("group_id").ValueKind);
        Guid housingCategory = await CategoryIdAsync(session, "Rent / bond repayment");
        Assert.Equal(housingGroup, CategoryRow(seeded, housingCategory).GetProperty("group_id").GetGuid());
        Assert.Equal(1L, await GroupRevisionRowAsync(customerId));
        Assert.Equal(1L, await GroupRowsAsync(customerId));

        HttpResponseMessage created = await CreateGroupAsync(session, "Commute", "1");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        JsonElement createdBody = await BodyAsync(created);
        Assert.Equal("2", createdBody.GetProperty("revision").GetString());
        Guid groupId = GroupIdByName(createdBody, "Commute");
        Assert.NotEqual(fuelCategory, groupId);
        Assert.Equal(2L, await GroupRevisionRowAsync(customerId));

        HttpResponseMessage renamed = await RenameGroupAsync(session, groupId, "Travel and commuting", "2");
        Assert.True(
            renamed.StatusCode == HttpStatusCode.OK,
            $"rename returned {(int)renamed.StatusCode}: {string.Join('\n', Factory.LogCapture.Snapshot())}");
        JsonElement renamedBody = await BodyAsync(renamed);
        Assert.Equal("3", renamedBody.GetProperty("revision").GetString());
        Assert.Equal(groupId, GroupIdByName(renamedBody, "Travel and commuting"));

        Guid groceries = await CategoryIdAsync(session, "Groceries");
        Guid account = await CreateAccountAsync(session, "Cheque");
        Guid transaction = await InsertTransactionAsync(customerId, account, groceries, -123.45m);
        long transactionVersion = await TransactionVersionAsync(transaction);

        HttpResponseMessage assigned = await SetMembershipAsync(session, groceries, groupId, "3");
        Assert.Equal(HttpStatusCode.OK, assigned.StatusCode);
        JsonElement assignedBody = await BodyAsync(assigned);
        Assert.Equal("4", assignedBody.GetProperty("revision").GetString());
        Assert.Equal(groupId, CategoryRow(assignedBody, groceries).GetProperty("group_id").GetGuid());
        Assert.Equal(groupId, await MembershipGroupAsync(customerId, groceries));

        HttpResponseMessage archived = await SendAsync(Post($"{CategoriesPath}/{groceries}/archive", string.Empty, session: session));
        Assert.Equal(HttpStatusCode.OK, archived.StatusCode);
        Assert.Equal(groupId, await MembershipGroupAsync(customerId, groceries));

        HttpResponseMessage deleted = await DeleteGroupAsync(session, groupId, "4");
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        JsonElement deletedBody = await BodyAsync(deleted);
        Assert.Equal("5", deletedBody.GetProperty("revision").GetString());
        Assert.Equal(1, deletedBody.GetProperty("groups").GetArrayLength());
        Assert.Equal(housingGroup, GroupIdByName(deletedBody, "Housing"));
        Assert.Equal(JsonValueKind.Null, CategoryRow(deletedBody, groceries).GetProperty("group_id").ValueKind);
        Assert.Null(await MembershipGroupAsync(customerId, groceries));
        Assert.True((await ListCategoriesAsync(session)).EnumerateArray()
            .Single(category => category.GetProperty("id").GetGuid() == groceries)
            .GetProperty("is_archived")
            .GetBoolean());
        Assert.Equal(groceries, await TransactionCategoryAsync(transaction));
        Assert.Equal(transactionVersion, await TransactionVersionAsync(transaction));
        Assert.Equal(1L, await GroupRowsAsync(customerId));
        Assert.Equal(1L, await GroupStateRowsAsync(customerId));

        HttpResponseMessage recreated = await CreateGroupAsync(session, "Travel and commuting", "5");
        Assert.Equal(HttpStatusCode.Created, recreated.StatusCode);
        JsonElement recreatedBody = await BodyAsync(recreated);
        Guid recreatedId = GroupIdByName(recreatedBody, "Travel and commuting");
        Assert.NotEqual(groupId, recreatedId);
        Assert.Equal("6", recreatedBody.GetProperty("revision").GetString());
    }

    [Fact]
    public async Task CategoryLifecycleUpdatesMembershipOnlyWhenLeavingExpenseOrDeleting()
    {
        var (session, customerId) = await NewCustomerAsync();
        Guid groceries = await CategoryIdAsync(session, "Groceries");
        JsonElement seeded = await ListSnapshotAsync(session);
        Assert.Equal("1", seeded.GetProperty("revision").GetString());
        Guid group = GroupIdByName(await BodyAsync(await CreateGroupAsync(session, "Essentials", "1")), "Essentials");
        Assert.Equal(2L, await GroupRevisionRowAsync(customerId));

        HttpResponseMessage assigned = await SetMembershipAsync(session, groceries, group, "2");
        Assert.Equal(HttpStatusCode.OK, assigned.StatusCode);
        Assert.Equal(3L, await GroupRevisionRowAsync(customerId));

        HttpResponseMessage rename = await PatchCategoryAsync(session, groceries,
            new { display_name = "Groceries and food", kind = "Expense" });
        Assert.Equal(HttpStatusCode.OK, rename.StatusCode);
        Assert.Equal(group, await MembershipGroupAsync(customerId, groceries));
        Assert.Equal(3L, await GroupRevisionRowAsync(customerId));

        HttpResponseMessage archived = await SendAsync(Post($"{CategoriesPath}/{groceries}/archive", string.Empty, session: session));
        Assert.Equal(HttpStatusCode.OK, archived.StatusCode);

        HttpResponseMessage restored = await SendAsync(Post($"{CategoriesPath}/{groceries}/restore", string.Empty, session: session));
        Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
        Assert.Equal(group, await MembershipGroupAsync(customerId, groceries));
        Assert.Equal(3L, await GroupRevisionRowAsync(customerId));

        HttpResponseMessage leftExpense = await PatchCategoryAsync(session, groceries,
            new { display_name = "Groceries and food", kind = "Income", confirm_kind_change = true });
        Assert.Equal(HttpStatusCode.OK, leftExpense.StatusCode);
        Assert.Null(await MembershipGroupAsync(customerId, groceries));
        Assert.Equal(4L, await GroupRevisionRowAsync(customerId));

        HttpResponseMessage returned = await PatchCategoryAsync(session, groceries,
            new { display_name = "Groceries and food", kind = "Expense", confirm_kind_change = true });
        Assert.Equal(HttpStatusCode.OK, returned.StatusCode);
        Assert.Null(await MembershipGroupAsync(customerId, groceries));
        Assert.Equal(4L, await GroupRevisionRowAsync(customerId));

        Assert.Equal(HttpStatusCode.OK, (await SetMembershipAsync(session, groceries, group, "4")).StatusCode);
        Assert.Equal(5L, await GroupRevisionRowAsync(customerId));

        await ExecuteSqlAsync($"""
            INSERT INTO budget_plan_state (customer_id, revision) VALUES ('{customerId}', 1)
            ON CONFLICT (customer_id) DO UPDATE SET revision = 1;
            INSERT INTO category_budget_plans (customer_id, category_id, category_kind, planned_amount, changed_revision)
            VALUES ('{customerId}', '{groceries}', 'Expense', 5000.00, 1);
            """);
        HttpResponseMessage blocked = await PatchCategoryAsync(session, groceries,
            new { display_name = "Groceries and food", kind = "Income", confirm_kind_change = true });
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        Assert.Equal("budget_impact_confirmation_required", await ErrorKindAsync(blocked));
        Assert.Equal(group, await MembershipGroupAsync(customerId, groceries));
        Assert.Equal(5L, await GroupRevisionRowAsync(customerId));
        Assert.Equal("Expense", await CategoryKindAsync(customerId, groceries));

        Guid beta = (await BodyAsync(await SendAsync(Post(CategoriesPath, Json(new { display_name = "Beta", kind = "Expense" }), session: session))))
            .GetProperty("id")
            .GetGuid();
        HttpResponseMessage duplicate = await PatchCategoryAsync(session, groceries,
            new { display_name = "Beta", kind = "Expense" });
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.Equal("duplicate_name", await ErrorKindAsync(duplicate));
        Assert.Equal(group, await MembershipGroupAsync(customerId, groceries));
        Assert.Equal(5L, await GroupRevisionRowAsync(customerId));
        Assert.NotEqual(Guid.Empty, beta);

        Guid medical = await CategoryIdAsync(session, "Medical expenses");
        Assert.Equal(HttpStatusCode.OK, (await SetMembershipAsync(session, medical, group, "5")).StatusCode);
        Assert.Equal(6L, await GroupRevisionRowAsync(customerId));
        HttpResponseMessage deleted = await DeleteCategoryAsync(session, medical, ImpactHeader(medical, null));
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        Assert.Null(await MembershipGroupAsync(customerId, medical));
        Assert.Equal(7L, await GroupRevisionRowAsync(customerId));
        Assert.Equal(2L, await GroupRowsAsync(customerId));
    }

    [Fact]
    public async Task StaleAndForeignEditsCannotReplaceTheLastValidConfiguration()
    {
        var (session, customerId) = await NewCustomerAsync();
        var (otherSession, otherCustomerId) = await NewCustomerAsync();

        HttpResponseMessage created = await CreateGroupAsync(session, "Alpha", "0");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Guid alpha = GroupIdByName(await BodyAsync(created), "Alpha");

        HttpResponseMessage staleCreate = await CreateGroupAsync(session, "Beta", "0");
        Assert.Equal(HttpStatusCode.Conflict, staleCreate.StatusCode);
        Assert.Equal("category_group_version_conflict", await ErrorKindAsync(staleCreate));
        Assert.Equal(1L, await GroupRowsAsync(customerId));

        HttpResponseMessage renameResponse = await RenameGroupAsync(session, alpha, "Alpha renamed", "1");
        Assert.True(
            renameResponse.StatusCode == HttpStatusCode.OK,
            $"rename returned {(int)renameResponse.StatusCode}: {string.Join('\n', Factory.LogCapture.Snapshot())}");
        HttpResponseMessage staleDelete = await DeleteGroupAsync(session, alpha, "1");
        Assert.Equal(HttpStatusCode.Conflict, staleDelete.StatusCode);
        Assert.Equal("category_group_version_conflict", await ErrorKindAsync(staleDelete));
        Assert.Equal(1L, await GroupRowsAsync(customerId));

        HttpResponseMessage unknown = await RenameGroupAsync(session, Guid.NewGuid(), "Unknown", "2");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);

        HttpResponseMessage otherCreated = await CreateGroupAsync(otherSession, "Other", "0");
        Assert.Equal(HttpStatusCode.Created, otherCreated.StatusCode);
        Guid otherGroup = GroupIdByName(await BodyAsync(otherCreated), "Other");
        HttpResponseMessage foreignGroup = await RenameGroupAsync(session, otherGroup, "Stolen", "2");
        Assert.Equal(HttpStatusCode.NotFound, foreignGroup.StatusCode);

        Guid salary = await CategoryIdAsync(session, "Salary");
        HttpResponseMessage ineligible = await SetMembershipAsync(session, salary, alpha, "2");
        Assert.Equal(HttpStatusCode.Conflict, ineligible.StatusCode);
        Assert.Equal("category_group_category_ineligible", await ErrorKindAsync(ineligible));

        Guid system = await SystemCategoryIdAsync(session);
        HttpResponseMessage systemMembership = await SetMembershipAsync(session, system, alpha, "2");
        Assert.Equal(HttpStatusCode.Conflict, systemMembership.StatusCode);
        Assert.Equal("category_group_category_ineligible", await ErrorKindAsync(systemMembership));

        Guid groceries = await CategoryIdAsync(session, "Groceries");
        HttpResponseMessage foreignCategory = await SetMembershipAsync(session, groceries, otherGroup, "2");
        Assert.Equal(HttpStatusCode.NotFound, foreignCategory.StatusCode);

        // Foreign identifiers are refused as not-found before the stale
        // revision would be distinguishable, and the old revision stays stale.
        HttpResponseMessage staleForeign = await SetMembershipAsync(session, groceries, otherGroup, "1");
        Assert.Equal(HttpStatusCode.NotFound, staleForeign.StatusCode);

        PostgresException crossCustomer = await Assert.ThrowsAsync<PostgresException>(() => ExecuteSqlAsync($"""
            INSERT INTO category_group_memberships (customer_id, category_id, category_kind, group_id, updated_at)
            VALUES ('{customerId}', '{groceries}', 'Expense', '{otherGroup}', NOW())
            """));
        Assert.Equal("23503", crossCustomer.SqlState);

        JsonElement own = await ListSnapshotAsync(session);
        Assert.Equal("3", own.GetProperty("revision").GetString());
        Assert.Equal(2, own.GetProperty("groups").GetArrayLength());
        Assert.Equal(alpha, GroupIdByName(own, "Alpha renamed"));
        Assert.Contains(
            own.GetProperty("groups").EnumerateArray(),
            group => group.GetProperty("display_name").GetString() == "Housing");
        JsonElement other = await ListSnapshotAsync(otherSession);
        Assert.Single(other.GetProperty("groups").EnumerateArray());
        Assert.Equal("Other", other.GetProperty("groups")[0].GetProperty("display_name").GetString());

        Assert.Equal(HttpStatusCode.Created, (await CreateGroupAsync(session, "Private planning", "3")).StatusCode);
        Assert.False(Factory.LogCapture.Contains("Private planning"));

        HttpResponseMessage namedStale = await RenameGroupAsync(session, alpha, "Sensitive failure name", "1");
        Assert.Equal(HttpStatusCode.Conflict, namedStale.StatusCode);
        Assert.False(Factory.LogCapture.Contains("Sensitive failure name"));

        Assert.True(await GroupRowsAsync(otherCustomerId) > 0L);
    }

    [Fact]
    public async Task ServerAcceptedUnicodeNameRoundTripsThroughOwnedSnapshot()
    {
        var (session, customerId) = await NewCustomerAsync();

        HttpResponseMessage created = await CreateGroupAsync(session, "\uFEFF", "0");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        JsonElement createdBody = await BodyAsync(created);
        Assert.Equal("\uFEFF", createdBody.GetProperty("groups")[0].GetProperty("display_name").GetString());
        Guid group = GroupIdByName(createdBody, "\uFEFF");

        JsonElement listed = await ListSnapshotAsync(session);
        Assert.Equal(group, GroupIdByName(listed, "\uFEFF"));

        HttpResponseMessage renamed = await RenameGroupAsync(session, group, "Unicode renamed", "1");
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        HttpResponseMessage deleted = await DeleteGroupAsync(
            session,
            group,
            (await BodyAsync(renamed)).GetProperty("revision").GetString()!);
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        Assert.Equal(0L, await GroupRowsAsync(customerId));
        Assert.Equal(1L, await GroupStateRowsAsync(customerId));
    }

    [Fact]
    public async Task CompetingGroupWritersSerializeOnThePresentedRevision()
    {
        var (session, customerId) = await NewCustomerAsync();

        Task<HttpResponseMessage> first = CreateGroupAsync(session, "First", "0");
        Task<HttpResponseMessage> second = CreateGroupAsync(session, "Second", "0");
        HttpResponseMessage[] responses = await Task.WhenAll(first, second);

        Assert.Equal(1, responses.Count(response => response.StatusCode == HttpStatusCode.Created));
        HttpResponseMessage conflict = Assert.Single(
            responses,
            response => response.StatusCode == HttpStatusCode.Conflict);
        Assert.Equal("category_group_version_conflict", await ErrorKindAsync(conflict));
        Assert.Equal(1L, await GroupRowsAsync(customerId));
        Assert.Equal("1", (await ListSnapshotAsync(session)).GetProperty("revision").GetString());
    }

    [Fact]
    public async Task StaleRemovalAfterAMoveAndForeignCategoryAreRejected()
    {
        var (session, customerId) = await NewCustomerAsync();
        var (otherSession, _) = await NewCustomerAsync();
        Guid groceries = await CategoryIdAsync(session, "Groceries");
        Guid otherCategory = await CategoryIdAsync(otherSession, "Groceries");

        JsonElement first = await BodyAsync(await CreateGroupAsync(session, "First", "1"));
        Guid firstId = GroupIdByName(first, "First");
        JsonElement second = await BodyAsync(await CreateGroupAsync(
            session,
            "Second",
            first.GetProperty("revision").GetString()!));
        Guid secondId = GroupIdByName(second, "Second");
        JsonElement assigned = await BodyAsync(await SetMembershipAsync(
            session,
            groceries,
            firstId,
            second.GetProperty("revision").GetString()!));
        string beforeMove = assigned.GetProperty("revision").GetString()!;
        JsonElement moved = await BodyAsync(await SetMembershipAsync(session, groceries, secondId, beforeMove));
        Assert.Equal("5", moved.GetProperty("revision").GetString());

        HttpResponseMessage staleDelete = await DeleteGroupAsync(session, firstId, beforeMove);
        Assert.Equal(HttpStatusCode.Conflict, staleDelete.StatusCode);
        Assert.Equal("category_group_version_conflict", await ErrorKindAsync(staleDelete));
        Assert.Equal(3L, await GroupRowsAsync(customerId));
        Assert.Equal("5", (await ListSnapshotAsync(session)).GetProperty("revision").GetString());
        Assert.Equal(secondId, await MembershipGroupAsync(customerId, groceries));

        HttpResponseMessage foreignCategory = await SetMembershipAsync(
            session,
            otherCategory,
            secondId,
            moved.GetProperty("revision").GetString()!);
        Assert.Equal(HttpStatusCode.NotFound, foreignCategory.StatusCode);

        HttpResponseMessage missingAuthority = await SendAsync(Get(GroupsPath, secret: null, session: null));
        Assert.Equal(HttpStatusCode.Unauthorized, missingAuthority.StatusCode);
        HttpResponseMessage missingWriteAuthority = await SendAsync(Post(
            GroupsPath,
            Json(new { display_name = "Unauthorised", expected_revision = "5" }),
            secret: null,
            session: null));
        Assert.Equal(HttpStatusCode.Unauthorized, missingWriteAuthority.StatusCode);
    }

    [Fact]
    public async Task GroupRoutesAreNoStoreAndRejectMalformedOrUnboundedBodies()
    {
        var (session, customerId) = await NewCustomerAsync();

        HttpResponseMessage list = await SendAsync(Get(GroupsPath, session: session));
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.True(list.Headers.CacheControl?.NoStore);

        HttpResponseMessage created = await CreateGroupAsync(session, "Transport", "0");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.True(created.Headers.CacheControl?.NoStore);
        Guid group = GroupIdByName(await BodyAsync(created), "Transport");

        HttpResponseMessage stale = await RenameGroupAsync(session, group, "Stale", "0");
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.True(stale.Headers.CacheControl?.NoStore);
        Assert.Equal("category_group_version_conflict", await ErrorKindAsync(stale));

        string[] invalidCreateBodies =
        [
            "{}",
            Json(new { display_name = "No revision" }),
            Json(new { display_name = "Leading zero", expected_revision = "01" }),
            Json(new { display_name = "Negative", expected_revision = "-1" }),
            Json(new { display_name = "Unknown", expected_revision = "1", extra = true }),
            Json(new { display_name = 4, expected_revision = "1" }),
            """{"display_name":"Duplicate","expected_revision":"1","expected_revision":"1"}""",
        ];
        foreach (string body in invalidCreateBodies)
        {
            HttpResponseMessage response = await SendAsync(Post(GroupsPath, body, session: session));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }

        HttpResponseMessage emptyDelete = await SendAsync(Delete($"{GroupsPath}/{group}", session: session));
        Assert.Equal(HttpStatusCode.BadRequest, emptyDelete.StatusCode);

        Guid groceries = await CategoryIdAsync(session, "Groceries");
        HttpResponseMessage omittedGroup = await SendAsync(Patch(
            $"{GroupsPath}/memberships/{groceries}",
            Json(new { expected_revision = "2" }),
            session: session));
        Assert.Equal(HttpStatusCode.BadRequest, omittedGroup.StatusCode);

        HttpResponseMessage emptyGroup = await SendAsync(Patch(
            $"{GroupsPath}/memberships/{groceries}",
            Json(new { expected_revision = "2", group_id = "00000000-0000-0000-0000-000000000000" }),
            session: session));
        Assert.Equal(HttpStatusCode.BadRequest, emptyGroup.StatusCode);

        // A syntactically valid JSON string can decode to an invalid Unicode
        // code unit. That is malformed input, never an internal failure, and
        // the rejected unit must not reach the logs.
        Factory.LogCapture.Clear();
        HttpResponseMessage invalidUnicode = await SendAsync(Post(
            GroupsPath,
            """{"display_name":"\uD800","expected_revision":"2"}""",
            session: session));
        Assert.Equal(HttpStatusCode.BadRequest, invalidUnicode.StatusCode);
        Assert.True(invalidUnicode.Headers.CacheControl?.NoStore);
        Assert.Equal(2L, await GroupRowsAsync(customerId));
        Assert.False(Factory.LogCapture.Contains("\\uD800"));
        Assert.False(Factory.LogCapture.Contains("\uD800"));

        JsonElement assigned = await BodyAsync(await SetMembershipAsync(session, groceries, group, "2"));
        Assert.Equal("3", assigned.GetProperty("revision").GetString());

        Factory.LogCapture.Clear();
        HttpResponseMessage invalidMembershipUnicode = await SendAsync(Patch(
            $"{GroupsPath}/memberships/{groceries}",
            """{"expected_revision":"\uD800","group_id":null}""",
            session: session));
        Assert.Equal(HttpStatusCode.BadRequest, invalidMembershipUnicode.StatusCode);
        Assert.True(invalidMembershipUnicode.Headers.CacheControl?.NoStore);
        Assert.Equal(group, await MembershipGroupAsync(customerId, groceries));
        Assert.False(Factory.LogCapture.Contains("\\uD800"));
        Assert.False(Factory.LogCapture.Contains("\uD800"));

        string oversized = Json(new { display_name = new string('a', 20_000), expected_revision = "2" });
        HttpResponseMessage tooLarge = await SendAsync(Post(GroupsPath, oversized, session: session));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, tooLarge.StatusCode);

        HttpResponseMessage query = await SendAsync(Post($"{GroupsPath}?extra=1", Json(new { display_name = "Query", expected_revision = "2" }), session: session));
        Assert.Equal(HttpStatusCode.BadRequest, query.StatusCode);

        Assert.Equal("3", (await ListSnapshotAsync(session)).GetProperty("revision").GetString());
        Assert.Equal(2L, await GroupRowsAsync(customerId));
    }

    [Fact]
    public async Task SuggestedGroupAppliesAtomicallyForOneGroupAndIsIdempotent()
    {
        var (session, customerId) = await NewCustomerAsync();
        _ = await CategoryIdAsync(session, "Fuel");

        JsonElement seeded = await ListSnapshotAsync(session);
        Assert.Equal("1", seeded.GetProperty("revision").GetString());
        JsonElement suggestions = seeded.GetProperty("suggested_groups");
        Assert.Equal(6, suggestions.GetArrayLength());
        Assert.All(
            suggestions.EnumerateArray(),
            suggestion => Assert.False(suggestion.GetProperty("already_exists").GetBoolean()));
        Assert.Contains(
            suggestions.EnumerateArray(),
            suggestion => suggestion.GetProperty("display_name").GetString() == "Transport" &&
                          suggestion.GetProperty("categories").EnumerateArray()
                              .Any(category => category.GetString() == "Fuel"));
        Assert.Contains(
            suggestions.EnumerateArray(),
            suggestion => suggestion.GetProperty("display_name").GetString() == "Connectivity" &&
                          suggestion.GetProperty("categories").EnumerateArray()
                              .Select(category => category.GetString())
                              .SequenceEqual(["Internet", "Phone / mobile"]));
        Assert.Contains(
            suggestions.EnumerateArray(),
            suggestion => suggestion.GetProperty("display_name").GetString() == "Admin" &&
                          suggestion.GetProperty("categories").EnumerateArray()
                              .Select(category => category.GetString())
                              .SequenceEqual(["Debt repayments", "Bank fees and charges", "Other expenses"]));
        Assert.All(
            new[] { "Childcare", "Pets", "Home security" },
            categoryName => Assert.Contains(
                suggestions.EnumerateArray()
                    .Single(suggestion => suggestion.GetProperty("display_name").GetString() == "Everyday")
                    .GetProperty("categories")
                    .EnumerateArray(),
                category => category.GetString() == categoryName));

        HttpResponseMessage missingName = await SendAsync(Post(
            $"{GroupsPath}/suggested",
            Json(new { expected_revision = "1" }),
            session: session));
        Assert.Equal(HttpStatusCode.BadRequest, missingName.StatusCode);
        HttpResponseMessage unknownName = await ApplySuggestedGroupAsync(session, "Not a suggested group", "1");
        Assert.Equal(HttpStatusCode.BadRequest, unknownName.StatusCode);
        HttpResponseMessage malformed = await SendAsync(Post(
            $"{GroupsPath}/suggested",
            Json(new { display_name = "Transport", expected_revision = "1", extra = true }),
            session: session));
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);

        HttpResponseMessage stale = await ApplySuggestedGroupAsync(session, "Transport", "0");
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal("category_group_version_conflict", await ErrorKindAsync(stale));

        HttpResponseMessage applied = await ApplySuggestedGroupAsync(session, "transport", "1");
        Assert.Equal(HttpStatusCode.OK, applied.StatusCode);
        Assert.True(applied.Headers.CacheControl?.NoStore);
        JsonElement appliedBody = await BodyAsync(applied);
        Assert.Equal("2", appliedBody.GetProperty("revision").GetString());
        Assert.Equal(2, appliedBody.GetProperty("groups").GetArrayLength());
        Assert.Equal(2L, await GroupRowsAsync(customerId));
        Assert.Equal(
            "Transport",
            appliedBody.GetProperty("suggested_groups").EnumerateArray()
                .Single(suggestion => suggestion.GetProperty("display_name").GetString() == "Transport")
                .GetProperty("display_name")
                .GetString());
        Assert.True(appliedBody.GetProperty("suggested_groups").EnumerateArray()
            .Single(suggestion => suggestion.GetProperty("display_name").GetString() == "Transport")
            .GetProperty("already_exists")
            .GetBoolean());
        Assert.False(appliedBody.GetProperty("suggested_groups").EnumerateArray()
            .Single(suggestion => suggestion.GetProperty("display_name").GetString() == "Health")
            .GetProperty("already_exists")
            .GetBoolean());
        Guid transport = GroupIdByName(appliedBody, "Transport");
        Assert.Equal(transport, CategoryRow(appliedBody, await CategoryIdAsync(session, "Fuel")).GetProperty("group_id").GetGuid());
        Assert.Equal(JsonValueKind.Null, CategoryRow(appliedBody, await CategoryIdAsync(session, "Groceries")).GetProperty("group_id").ValueKind);

        HttpResponseMessage again = await ApplySuggestedGroupAsync(session, "Transport", "2");
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        JsonElement againBody = await BodyAsync(again);
        Assert.Equal("2", againBody.GetProperty("revision").GetString());
        Assert.Equal(2, againBody.GetProperty("groups").GetArrayLength());

        string revision = "2";
        foreach (string groupName in new[] { "Health", "Insurance", "Connectivity", "Everyday", "Admin" })
        {
            HttpResponseMessage response = await ApplySuggestedGroupAsync(session, groupName, revision);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            JsonElement body = await BodyAsync(response);
            revision = body.GetProperty("revision").GetString()!;
        }
        JsonElement complete = await ListSnapshotAsync(session);
        Assert.Equal("7", complete.GetProperty("revision").GetString());
        Assert.Equal(7, complete.GetProperty("groups").GetArrayLength());
        Assert.Equal(7L, await GroupRowsAsync(customerId));
        Assert.All(
            complete.GetProperty("suggested_groups").EnumerateArray(),
            suggestion => Assert.True(suggestion.GetProperty("already_exists").GetBoolean()));
        Assert.All(
            complete.GetProperty("categories").EnumerateArray(),
            category => Assert.NotEqual(JsonValueKind.Null, category.GetProperty("group_id").ValueKind));
        Guid everyday = GroupIdByName(complete, "Everyday");
        Assert.Equal(everyday, CategoryRow(complete, await CategoryIdAsync(session, "Groceries")).GetProperty("group_id").GetGuid());
        Guid connectivity = GroupIdByName(complete, "Connectivity");
        Assert.Equal(connectivity, CategoryRow(complete, await CategoryIdAsync(session, "Internet")).GetProperty("group_id").GetGuid());
        Assert.Equal(connectivity, CategoryRow(complete, await CategoryIdAsync(session, "Phone / mobile")).GetProperty("group_id").GetGuid());
        Guid admin = GroupIdByName(complete, "Admin");
        Assert.Equal(admin, CategoryRow(complete, await CategoryIdAsync(session, "Debt repayments")).GetProperty("group_id").GetGuid());
    }

    [Fact]
    public async Task SuggestedGroupLeavesExistingGroupsAndCustomizedCategoriesAlone()
    {
        var (session, customerId) = await NewCustomerAsync();
        Guid fuel = await CategoryIdAsync(session, "Fuel");
        Guid clothing = await CategoryIdAsync(session, "Clothing");
        Guid groceries = await CategoryIdAsync(session, "Groceries");

        HttpResponseMessage rename = await PatchCategoryAsync(session, fuel,
            new { display_name = "Petrol", kind = "Expense" });
        Assert.Equal(HttpStatusCode.OK, rename.StatusCode);
        HttpResponseMessage archive = await SendAsync(Post($"{CategoriesPath}/{clothing}/archive", string.Empty, session: session));
        Assert.Equal(HttpStatusCode.OK, archive.StatusCode);
        JsonElement healthGroup = await BodyAsync(await CreateGroupAsync(session, "Health", "1"));
        Guid existingHealth = GroupIdByName(healthGroup, "Health");
        JsonElement mine = await BodyAsync(await CreateGroupAsync(session, "Mine", "2"));
        Guid mineId = GroupIdByName(mine, "Mine");
        JsonElement assigned = await BodyAsync(await SetMembershipAsync(session, groceries, mineId, "3"));

        HttpResponseMessage applied = await ApplySuggestedGroupAsync(
            session,
            "Transport",
            assigned.GetProperty("revision").GetString()!);
        Assert.Equal(HttpStatusCode.OK, applied.StatusCode);
        JsonElement snapshot = await BodyAsync(applied);
        Assert.Equal("5", snapshot.GetProperty("revision").GetString());
        Guid transport = GroupIdByName(snapshot, "Transport");
        Assert.Equal(transport, CategoryRow(snapshot, await CategoryIdAsync(session, "Parking and tolls")).GetProperty("group_id").GetGuid());
        Assert.Equal(JsonValueKind.Null, CategoryRow(snapshot, fuel).GetProperty("group_id").ValueKind);

        HttpResponseMessage everydayResponse = await ApplySuggestedGroupAsync(session, "Everyday", "5");
        Assert.Equal(HttpStatusCode.OK, everydayResponse.StatusCode);
        JsonElement everydaySnapshot = await BodyAsync(everydayResponse);
        Assert.Equal("6", everydaySnapshot.GetProperty("revision").GetString());
        Guid everyday = GroupIdByName(everydaySnapshot, "Everyday");
        Assert.Equal(everyday, CategoryRow(everydaySnapshot, await CategoryIdAsync(session, "Dining out")).GetProperty("group_id").GetGuid());
        Assert.Equal(JsonValueKind.Null, CategoryRow(everydaySnapshot, clothing).GetProperty("group_id").ValueKind);
        Assert.Equal(mineId, CategoryRow(everydaySnapshot, groceries).GetProperty("group_id").GetGuid());

        HttpResponseMessage skipped = await ApplySuggestedGroupAsync(session, "Health", "6");
        Assert.Equal(HttpStatusCode.OK, skipped.StatusCode);
        JsonElement skippedSnapshot = await BodyAsync(skipped);
        Assert.Equal("6", skippedSnapshot.GetProperty("revision").GetString());
        Guid health = GroupIdByName(skippedSnapshot, "Health");
        Assert.Equal(existingHealth, health);
        Assert.DoesNotContain(
            skippedSnapshot.GetProperty("categories").EnumerateArray(),
            category => category.GetProperty("group_id").ValueKind != JsonValueKind.Null &&
                        category.GetProperty("group_id").GetGuid() == existingHealth);
        Assert.Equal(5L, await GroupRowsAsync(customerId));
    }
}
