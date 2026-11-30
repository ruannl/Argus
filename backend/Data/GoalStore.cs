using System.Globalization;
using System.Text;
using argus.Server.Data.Entities;
using argus.Server.Goals;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace argus.Server.Data;

/// <summary>
/// Owned customer-confirmed savings goals and their immutable movement ledger.
/// Every read and write is scoped by the authenticated customer, protected by
/// RLS and revalidated before commit. The goal row holds metadata and revision;
/// balances are derived from immutable entries and never stored separately.
/// </summary>
public sealed class GoalStore(IDbContextFactory<ArgusDbContext> contextFactory,
                              TimeProvider timeProvider,
                              IGoalFaultInjector faultInjector)
{
    private const string LockGoalSql = """
        SELECT * FROM savings_goals
        WHERE customer_id = {0} AND id = {1}
        FOR UPDATE
        """;

    private readonly IDbContextFactory<ArgusDbContext> _contextFactory = contextFactory;
    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly IGoalFaultInjector _faultInjector = faultInjector;

    public Task<GoalListResponse> ListAsync(FinanceAuthority authority,
                                            string status,
                                            string? cursor,
                                            CancellationToken cancellationToken = default) =>
        RetryOnConflictAsync(() => ListOnceAsync(authority, status, cursor, cancellationToken), cancellationToken);

    private async Task<GoalListResponse> ListOnceAsync(FinanceAuthority authority,
                                                       string status,
                                                       string? cursor,
                                                       CancellationToken cancellationToken)
    {
        bool archived = string.Equals(status, "archived", StringComparison.Ordinal);
        (DateTime createdAfter, Guid idAfter)? after = cursor is null ? null : DecodeCursor(cursor);

        await using var scope = await CustomerDbScope.OpenAsync(
            _contextFactory, authority, System.Data.IsolationLevel.RepeatableRead, exclusiveCustomerLock: false, workspaceTimeouts: true, cancellationToken);
        var context = scope.Context;

        IQueryable<SavingsGoal> query = context.SavingsGoals
            .AsNoTracking()
            .Where(goal => goal.CustomerId == authority.CustomerId && goal.IsArchived == archived);
        if (after is not null)
        {
            DateTime created = after.Value.createdAfter;
            Guid id = after.Value.idAfter;
            query = query.Where(goal => goal.CreatedAt > created || (goal.CreatedAt == created && goal.Id.CompareTo(id) > 0));
        }

        List<SavingsGoal> goals = await query
            .OrderBy(goal => goal.CreatedAt)
            .ThenBy(goal => goal.Id)
            .Take(GoalLimits.ListPageSize + 1)
            .ToListAsync(cancellationToken);

        string? nextCursor = null;
        if (goals.Count > GoalLimits.ListPageSize)
        {
            goals.RemoveRange(GoalLimits.ListPageSize, goals.Count - GoalLimits.ListPageSize);
            nextCursor = EncodeCursor(goals[^1]);
        }

        IReadOnlyDictionary<Guid, List<SavingsGoalEntry>> entries = await LoadEntriesForGoalsAsync(
            context, authority.CustomerId, goals.Select(goal => goal.Id), cancellationToken);

        await scope.CommitAsync(cancellationToken);

        return new GoalListResponse(
            goals.Select(goal => GoalView.From(goal, entries.GetValueOrDefault(goal.Id) ?? [])).ToArray(),
            nextCursor);
    }

    public Task<GoalView> GetAsync(FinanceAuthority authority,
                                   Guid id,
                                   CancellationToken cancellationToken = default) =>
        RetryOnConflictAsync(() => GetOnceAsync(authority, id, cancellationToken), cancellationToken);

    private async Task<GoalView> GetOnceAsync(FinanceAuthority authority,
                                              Guid id,
                                              CancellationToken cancellationToken)
    {
        await using var scope = await CustomerDbScope.OpenAsync(
            _contextFactory, authority, System.Data.IsolationLevel.RepeatableRead, exclusiveCustomerLock: false, workspaceTimeouts: true, cancellationToken);

        SavingsGoal goal = await LoadAsync(scope.Context, authority.CustomerId, id, cancellationToken)
            ?? throw new GoalStoreException(GoalErrorCodes.NotFound);
        List<SavingsGoalEntry> entries = await LoadEntriesAsync(scope.Context, authority.CustomerId, id, cancellationToken);

        await scope.CommitAsync(cancellationToken);

        return GoalView.From(goal, entries);
    }

    public Task<GoalEntryListResponse> ListEntriesAsync(FinanceAuthority authority,
                                                        Guid goalId,
                                                        string? cursor,
                                                        CancellationToken cancellationToken = default) =>
        RetryOnConflictAsync(() => ListEntriesOnceAsync(authority, goalId, cursor, cancellationToken), cancellationToken);

    private async Task<GoalEntryListResponse> ListEntriesOnceAsync(FinanceAuthority authority,
                                                                   Guid goalId,
                                                                   string? cursor,
                                                                   CancellationToken cancellationToken)
    {
        (DateOnly occurredOn, DateTime recordedAt, Guid id)? after =
            cursor is null ? null : DecodeEntryCursor(cursor);

        await using var scope = await CustomerDbScope.OpenAsync(
            _contextFactory, authority, System.Data.IsolationLevel.RepeatableRead, exclusiveCustomerLock: false, workspaceTimeouts: true, cancellationToken);
        var context = scope.Context;

        _ = await LoadAsync(context, authority.CustomerId, goalId, cancellationToken)
            ?? throw new GoalStoreException(GoalErrorCodes.NotFound);

        IQueryable<SavingsGoalEntry> query = context.SavingsGoalEntries
            .AsNoTracking()
            .Where(entry => entry.CustomerId == authority.CustomerId && entry.GoalId == goalId);
        if (after is not null)
        {
            DateOnly occurred = after.Value.occurredOn;
            DateTime recorded = after.Value.recordedAt;
            Guid entryId = after.Value.id;
            query = query.Where(entry =>
                entry.OccurredOn > occurred ||
                (entry.OccurredOn == occurred &&
                 (entry.RecordedAt > recorded || (entry.RecordedAt == recorded && entry.Id.CompareTo(entryId) > 0))));
        }

        List<SavingsGoalEntry> entries = await query
            .OrderBy(entry => entry.OccurredOn)
            .ThenBy(entry => entry.RecordedAt)
            .ThenBy(entry => entry.Id)
            .Take(GoalLimits.ListPageSize + 1)
            .ToListAsync(cancellationToken);

        string? nextCursor = null;
        if (entries.Count > GoalLimits.ListPageSize)
        {
            entries.RemoveRange(GoalLimits.ListPageSize, entries.Count - GoalLimits.ListPageSize);
            nextCursor = EncodeEntryCursor(entries[^1]);
        }

        HashSet<Guid> reversedEntryIds = (await context.SavingsGoalEntries
            .AsNoTracking()
            .Where(entry => entry.CustomerId == authority.CustomerId &&
                            entry.GoalId == goalId &&
                            entry.Kind == GoalEntryKinds.Reversal &&
                            entry.ReversesEntryId != null)
            .Select(entry => entry.ReversesEntryId!.Value)
            .ToListAsync(cancellationToken))
            .ToHashSet();

        await scope.CommitAsync(cancellationToken);

        return new GoalEntryListResponse(
            entries.Select(entry => GoalEntryView.From(entry, reversedEntryIds.Contains(entry.Id))).ToArray(),
            nextCursor);
    }

    public Task<GoalView> CreateAsync(FinanceAuthority authority,
                                      GoalCreateRequest request,
                                      CancellationToken cancellationToken = default) =>
        RetryOnConflictAsync(() => CreateOnceAsync(authority, request, cancellationToken), cancellationToken);

    private async Task<GoalView> CreateOnceAsync(FinanceAuthority authority,
                                                 GoalCreateRequest request,
                                                 CancellationToken cancellationToken)
    {
        DateTime now = UtcNow();

        await using var scope = await CustomerDbScope.OpenAsync(
            _contextFactory, authority, System.Data.IsolationLevel.ReadCommitted, exclusiveCustomerLock: true, workspaceTimeouts: true, cancellationToken);
        var context = scope.Context;

        bool exists = await context.SavingsGoals
            .AsNoTracking()
            .AnyAsync(goal => goal.CustomerId == authority.CustomerId && goal.Id == request.Id, cancellationToken);
        if (exists)
        {
            throw new GoalStoreException(GoalErrorCodes.GoalExists);
        }

        var goal = new SavingsGoal
        {
            Id = request.Id,
            CustomerId = authority.CustomerId,
            GoalKind = request.GoalKind,
            Name = request.Name,
            TargetAmount = ToDecimal(request.TargetCents),
            TargetDate = request.TargetDate,
            IsArchived = false,
            ArchivedAt = null,
            Version = 1,
            CreatedAt = now,
            UpdatedAt = now,
        };
        context.SavingsGoals.Add(goal);

        if (request.Opening is not null)
        {
            if (request.Opening.SetAsideCents > 0)
            {
                context.SavingsGoalEntries.Add(BuildOpeningEntry(
                    authority.CustomerId, goal.Id, GoalEntryKinds.Contribution,
                    request.Opening.SetAsideCents, null, null, request.Opening.OccurredOn, now));
            }
            if (request.Opening.PaidCents > 0)
            {
                if (string.Equals(goal.GoalKind, GoalKinds.Reserve, StringComparison.Ordinal))
                {
                    throw new GoalStoreException(GoalErrorCodes.InvalidRequest);
                }
                context.SavingsGoalEntries.Add(BuildOpeningEntry(
                    authority.CustomerId, goal.Id, GoalEntryKinds.PaidCost,
                    request.Opening.PaidCents, GoalEntrySources.Outside, null, request.Opening.OccurredOn, now));
            }
        }

        try
        {
            await context.SaveChangesAsync(cancellationToken);
        }
        catch (Exception exception) when (
            PersistenceErrors.FindPostgresException(exception) is { } postgres &&
            postgres.SqlState == PostgresErrorCodes.UniqueViolation &&
            string.Equals(postgres.ConstraintName, "savings_goals_pkey", StringComparison.Ordinal))
        {
            throw new GoalStoreException(GoalErrorCodes.GoalExists);
        }

        _faultInjector.BeforeCommit("create", authority.CustomerId, goal.Id);
        List<SavingsGoalEntry> entries = await LoadEntriesAsync(context, authority.CustomerId, goal.Id, cancellationToken);
        GoalView view = GoalView.From(goal, entries);
        await scope.CommitAsync(cancellationToken);

        return view;
    }

    public Task<GoalView> UpdateAsync(FinanceAuthority authority,
                                      Guid id,
                                      GoalUpdateRequest request,
                                      CancellationToken cancellationToken = default) =>
        RetryOnConflictAsync(() => UpdateOnceAsync(authority, id, request, cancellationToken), cancellationToken);

    private async Task<GoalView> UpdateOnceAsync(FinanceAuthority authority,
                                                 Guid id,
                                                 GoalUpdateRequest request,
                                                 CancellationToken cancellationToken)
    {
        DateTime now = UtcNow();

        await using var scope = await CustomerDbScope.OpenAsync(
            _contextFactory, authority, System.Data.IsolationLevel.ReadCommitted, exclusiveCustomerLock: false, workspaceTimeouts: true, cancellationToken);
        SavingsGoal goal = await LockAsync(scope.Context, authority.CustomerId, id, cancellationToken)
            ?? throw new GoalStoreException(GoalErrorCodes.NotFound);

        if (goal.Version != request.ExpectedVersion)
        {
            throw new GoalStoreException(GoalErrorCodes.VersionConflict);
        }
        if (goal.IsArchived)
        {
            throw new GoalStoreException(GoalErrorCodes.GoalArchived);
        }

        bool changed =
            !string.Equals(goal.Name, request.Name, StringComparison.Ordinal) ||
            goal.TargetAmount != ToDecimal(request.TargetCents) ||
            goal.TargetDate != request.TargetDate;
        if (!changed)
        {
            List<SavingsGoalEntry> unchanged = await LoadEntriesAsync(scope.Context, authority.CustomerId, id, cancellationToken);
            GoalView noOpView = GoalView.From(goal, unchanged);
            await scope.CommitAsync(cancellationToken);

            return noOpView;
        }

        goal.Name = request.Name;
        goal.TargetAmount = ToDecimal(request.TargetCents);
        goal.TargetDate = request.TargetDate;
        goal.UpdatedAt = now;
        goal.Version = checked(goal.Version + 1);

        await scope.Context.SaveChangesAsync(cancellationToken);
        _faultInjector.BeforeCommit("update", authority.CustomerId, goal.Id);
        List<SavingsGoalEntry> entries = await LoadEntriesAsync(scope.Context, authority.CustomerId, id, cancellationToken);
        GoalView view = GoalView.From(goal, entries);
        await scope.CommitAsync(cancellationToken);

        return view;
    }

    public Task<GoalView> SetArchivedAsync(FinanceAuthority authority,
                                           Guid id,
                                           bool archived,
                                           long expectedVersion,
                                           CancellationToken cancellationToken = default) =>
        RetryOnConflictAsync(() => SetArchivedOnceAsync(authority, id, archived, expectedVersion, cancellationToken), cancellationToken);

    private async Task<GoalView> SetArchivedOnceAsync(FinanceAuthority authority,
                                                      Guid id,
                                                      bool archived,
                                                      long expectedVersion,
                                                      CancellationToken cancellationToken)
    {
        DateTime now = UtcNow();

        await using var scope = await CustomerDbScope.OpenAsync(
            _contextFactory, authority, System.Data.IsolationLevel.ReadCommitted, exclusiveCustomerLock: false, workspaceTimeouts: true, cancellationToken);
        SavingsGoal goal = await LockAsync(scope.Context, authority.CustomerId, id, cancellationToken)
            ?? throw new GoalStoreException(GoalErrorCodes.NotFound);

        if (goal.Version != expectedVersion)
        {
            throw new GoalStoreException(GoalErrorCodes.VersionConflict);
        }
        if (goal.IsArchived != archived)
        {
            goal.IsArchived = archived;
            goal.ArchivedAt = archived ? now : null;
            goal.UpdatedAt = now;
            goal.Version = checked(goal.Version + 1);
            await scope.Context.SaveChangesAsync(cancellationToken);
        }

        _faultInjector.BeforeCommit(archived ? "archive" : "restore", authority.CustomerId, goal.Id);
        List<SavingsGoalEntry> entries = await LoadEntriesAsync(scope.Context, authority.CustomerId, id, cancellationToken);
        GoalView view = GoalView.From(goal, entries);
        await scope.CommitAsync(cancellationToken);

        return view;
    }

    public Task<GoalEntryCommandResponse> AppendEntryAsync(FinanceAuthority authority,
                                                           Guid goalId,
                                                           GoalEntryCreateRequest request,
                                                           CancellationToken cancellationToken = default) =>
        RetryOnConflictAsync(() => AppendEntryOnceAsync(authority, goalId, request, cancellationToken), cancellationToken);

    private async Task<GoalEntryCommandResponse> AppendEntryOnceAsync(FinanceAuthority authority,
                                                                      Guid goalId,
                                                                      GoalEntryCreateRequest request,
                                                                      CancellationToken cancellationToken)
    {
        DateTime now = UtcNow();

        await using var scope = await CustomerDbScope.OpenAsync(
            _contextFactory, authority, System.Data.IsolationLevel.ReadCommitted, exclusiveCustomerLock: false, workspaceTimeouts: true, cancellationToken);
        var context = scope.Context;
        SavingsGoal goal = await LockAsync(context, authority.CustomerId, goalId, cancellationToken)
            ?? throw new GoalStoreException(GoalErrorCodes.NotFound);

        if (goal.Version != request.ExpectedVersion)
        {
            throw new GoalStoreException(GoalErrorCodes.VersionConflict);
        }
        if (goal.IsArchived)
        {
            throw new GoalStoreException(GoalErrorCodes.GoalArchived);
        }

        bool duplicate = await context.SavingsGoalEntries
            .AsNoTracking()
            .AnyAsync(entry => entry.CustomerId == authority.CustomerId && entry.Id == request.Id, cancellationToken);
        if (duplicate)
        {
            throw new GoalStoreException(GoalErrorCodes.EntryExists);
        }

        List<SavingsGoalEntry> entries = await LoadEntriesAsync(context, authority.CustomerId, goalId, cancellationToken);
        GoalTotals current = GoalLedger.Project(goal, entries);
        var entry = new SavingsGoalEntry
        {
            Id = request.Id,
            CustomerId = authority.CustomerId,
            GoalId = goalId,
            Kind = request.Kind,
            Amount = ToDecimal(request.AmountCents),
            Source = request.Source,
            RefundRetained = request.RefundRetained,
            OccurredOn = request.OccurredOn,
            Note = request.Note,
            ReversesEntryId = null,
            RecordedAt = now,
        };
        if (!GoalLedger.TryApply(goal, current, entry, null, out _))
        {
            throw new GoalStoreException(EffectFailureCode(request.Kind));
        }

        context.SavingsGoalEntries.Add(entry);
        goal.UpdatedAt = now;
        goal.Version = checked(goal.Version + 1);

        try
        {
            await context.SaveChangesAsync(cancellationToken);
        }
        catch (Exception exception) when (
            PersistenceErrors.FindPostgresException(exception) is { } postgres &&
            postgres.SqlState == PostgresErrorCodes.UniqueViolation &&
            string.Equals(postgres.ConstraintName, "savings_goal_entries_pkey", StringComparison.Ordinal))
        {
            throw new GoalStoreException(GoalErrorCodes.EntryExists);
        }

        _faultInjector.BeforeCommit("entry", authority.CustomerId, goal.Id);
        entries.Add(entry);
        GoalView view = GoalView.From(goal, entries);
        await scope.CommitAsync(cancellationToken);

        return new GoalEntryCommandResponse(view, GoalEntryView.From(entry));
    }

    public Task<GoalEntryCommandResponse> ReverseEntryAsync(FinanceAuthority authority,
                                                            Guid goalId,
                                                            Guid entryId,
                                                            GoalReverseRequest request,
                                                            CancellationToken cancellationToken = default) =>
        RetryOnConflictAsync(() => ReverseEntryOnceAsync(authority, goalId, entryId, request, cancellationToken), cancellationToken);

    private async Task<GoalEntryCommandResponse> ReverseEntryOnceAsync(FinanceAuthority authority,
                                                                       Guid goalId,
                                                                       Guid entryId,
                                                                       GoalReverseRequest request,
                                                                       CancellationToken cancellationToken)
    {
        DateTime now = UtcNow();

        await using var scope = await CustomerDbScope.OpenAsync(
            _contextFactory, authority, System.Data.IsolationLevel.ReadCommitted, exclusiveCustomerLock: false, workspaceTimeouts: true, cancellationToken);
        var context = scope.Context;
        SavingsGoal goal = await LockAsync(context, authority.CustomerId, goalId, cancellationToken)
            ?? throw new GoalStoreException(GoalErrorCodes.NotFound);

        if (goal.Version != request.ExpectedVersion)
        {
            throw new GoalStoreException(GoalErrorCodes.VersionConflict);
        }
        if (goal.IsArchived)
        {
            throw new GoalStoreException(GoalErrorCodes.GoalArchived);
        }

        List<SavingsGoalEntry> entries = await LoadEntriesAsync(context, authority.CustomerId, goalId, cancellationToken);
        SavingsGoalEntry original = entries.SingleOrDefault(entry => entry.Id == entryId)
            ?? throw new GoalStoreException(GoalErrorCodes.NotFound);
        if (original.Kind == GoalEntryKinds.Reversal ||
            entries.Any(entry => entry.ReversesEntryId == entryId))
        {
            throw new GoalStoreException(GoalErrorCodes.EntryAlreadyReversed);
        }
        if (entries.Any(entry => entry.Id == request.Id))
        {
            throw new GoalStoreException(GoalErrorCodes.EntryExists);
        }

        GoalTotals current = GoalLedger.Project(goal, entries);
        var reversal = new SavingsGoalEntry
        {
            Id = request.Id,
            CustomerId = authority.CustomerId,
            GoalId = goalId,
            Kind = GoalEntryKinds.Reversal,
            Amount = original.Amount,
            Source = null,
            RefundRetained = null,
            OccurredOn = request.OccurredOn,
            Note = request.Note,
            ReversesEntryId = original.Id,
            RecordedAt = now,
        };
        if (!GoalLedger.TryApply(goal, current, reversal, original, out _))
        {
            throw new GoalStoreException(GoalErrorCodes.ReversalInvalid);
        }

        context.SavingsGoalEntries.Add(reversal);
        goal.UpdatedAt = now;
        goal.Version = checked(goal.Version + 1);

        try
        {
            await context.SaveChangesAsync(cancellationToken);
        }
        catch (Exception exception) when (
            PersistenceErrors.FindPostgresException(exception) is { } postgres &&
            postgres.SqlState == PostgresErrorCodes.UniqueViolation &&
            string.Equals(postgres.ConstraintName, "savings_goal_entries_pkey", StringComparison.Ordinal))
        {
            throw new GoalStoreException(GoalErrorCodes.EntryExists);
        }
        catch (Exception exception) when (
            PersistenceErrors.FindPostgresException(exception) is { } postgres &&
            postgres.SqlState == PostgresErrorCodes.UniqueViolation &&
            string.Equals(postgres.ConstraintName, "savings_goal_entries_reversal_uidx", StringComparison.Ordinal))
        {
            throw new GoalStoreException(GoalErrorCodes.EntryAlreadyReversed);
        }

        _faultInjector.BeforeCommit("reversal", authority.CustomerId, goal.Id);
        entries.Add(reversal);
        GoalView view = GoalView.From(goal, entries);
        await scope.CommitAsync(cancellationToken);

        return new GoalEntryCommandResponse(view, GoalEntryView.From(reversal));
    }

    private static string EffectFailureCode(string kind) => kind switch
    {
        GoalEntryKinds.Withdrawal => GoalErrorCodes.InsufficientSetAside,
        GoalEntryKinds.Refund => GoalErrorCodes.RefundExceedsPaid,
        GoalEntryKinds.PaidCost => GoalErrorCodes.InsufficientSetAside,
        _ => GoalErrorCodes.InvalidRequest,
    };

    private static SavingsGoalEntry BuildOpeningEntry(Guid customerId,
                                                      Guid goalId,
                                                      string kind,
                                                      long amountCents,
                                                      string? source,
                                                      bool? refundRetained,
                                                      DateOnly occurredOn,
                                                      DateTime recordedAt) => new()
                                                      {
                                                          Id = Guid.NewGuid(),
                                                          CustomerId = customerId,
                                                          GoalId = goalId,
                                                          Kind = kind,
                                                          Amount = ToDecimal(amountCents),
                                                          Source = source,
                                                          RefundRetained = refundRetained,
                                                          OccurredOn = occurredOn,
                                                          Note = null,
                                                          ReversesEntryId = null,
                                                          RecordedAt = recordedAt,
                                                      };

    private static Task<SavingsGoal?> LoadAsync(ArgusDbContext context,
                                                Guid customerId,
                                                Guid id,
                                                CancellationToken cancellationToken) =>
        context.SavingsGoals
            .AsNoTracking()
            .SingleOrDefaultAsync(goal => goal.CustomerId == customerId && goal.Id == id, cancellationToken);

    private static async Task<SavingsGoal?> LockAsync(ArgusDbContext context,
                                                      Guid customerId,
                                                      Guid id,
                                                      CancellationToken cancellationToken) =>
        (await context.SavingsGoals
            .FromSqlRaw(LockGoalSql, customerId, id)
            .AsTracking()
            .ToListAsync(cancellationToken))
        .SingleOrDefault();

    private static Task<List<SavingsGoalEntry>> LoadEntriesAsync(ArgusDbContext context,
                                                                 Guid customerId,
                                                                 Guid goalId,
                                                                 CancellationToken cancellationToken) =>
        context.SavingsGoalEntries
            .AsNoTracking()
            .Where(entry => entry.CustomerId == customerId && entry.GoalId == goalId)
            .OrderBy(entry => entry.OccurredOn)
            .ThenBy(entry => entry.RecordedAt)
            .ThenBy(entry => entry.Id)
            .ToListAsync(cancellationToken);

    private static async Task<IReadOnlyDictionary<Guid, List<SavingsGoalEntry>>> LoadEntriesForGoalsAsync(
        ArgusDbContext context,
        Guid customerId,
        IEnumerable<Guid> goalIds,
        CancellationToken cancellationToken)
    {
        Guid[] ids = goalIds.ToArray();
        if (ids.Length == 0)
        {
            return new Dictionary<Guid, List<SavingsGoalEntry>>();
        }

        List<SavingsGoalEntry> entries = await context.SavingsGoalEntries
            .AsNoTracking()
            .Where(entry => entry.CustomerId == customerId && ids.Contains(entry.GoalId))
            .ToListAsync(cancellationToken);

        return entries.GroupBy(entry => entry.GoalId).ToDictionary(group => group.Key, group => group.ToList());
    }

    private DateTime UtcNow()
    {
        long ticks = _timeProvider.GetUtcNow().UtcDateTime.Ticks;

        return new DateTime(ticks - (ticks % 10), DateTimeKind.Utc);
    }

    private static decimal ToDecimal(long cents) => cents / 100m;

    private static string EncodeCursor(SavingsGoal goal)
    {
        string raw = string.Create(CultureInfo.InvariantCulture, $"{goal.CreatedAt.Ticks}:{goal.Id:D}");
        string base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(raw)).TrimEnd('=');

        return base64.Replace('+', '-').Replace('/', '_');
    }

    private static async Task<T> RetryOnConflictAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return await operation();
            }
            catch (Exception exception) when (
                attempt < 2 &&
                PersistenceErrors.FindPostgresException(exception) is { } postgres &&
                postgres.SqlState is PostgresErrorCodes.SerializationFailure
                    or PostgresErrorCodes.DeadlockDetected
                    or PostgresErrorCodes.LockNotAvailable)
            {
                await Task.Delay(10 * (attempt + 1), cancellationToken);
            }
        }
    }

    private static (DateTime createdAfter, Guid idAfter) DecodeCursor(string cursor)
    {
        string raw = DecodeCursorText(cursor);
        string[] parts = raw.Split(':');
        if (parts.Length != 2 ||
            !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out long ticks) ||
            ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks ||
            !Guid.TryParse(parts[1], out Guid id) || id == Guid.Empty)
        {
            throw new GoalStoreException(GoalErrorCodes.InvalidRequest);
        }

        return (new DateTime(ticks, DateTimeKind.Utc), id);
    }

    private static string EncodeEntryCursor(SavingsGoalEntry entry)
    {
        string raw = string.Create(
            CultureInfo.InvariantCulture,
            $"{entry.OccurredOn:yyyy-MM-dd}|{entry.RecordedAt.Ticks}|{entry.Id:D}");
        string base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(raw)).TrimEnd('=');

        return base64.Replace('+', '-').Replace('/', '_');
    }

    private static (DateOnly occurredOn, DateTime recordedAt, Guid id) DecodeEntryCursor(string cursor)
    {
        string raw = DecodeCursorText(cursor);
        string[] parts = raw.Split('|');
        if (parts.Length != 3 ||
            !DateOnly.TryParseExact(parts[0], GoalDates.Format, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly occurredOn) ||
            !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out long ticks) ||
            ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks ||
            !Guid.TryParse(parts[2], out Guid id) || id == Guid.Empty)
        {
            throw new GoalStoreException(GoalErrorCodes.InvalidRequest);
        }

        return (occurredOn, new DateTime(ticks, DateTimeKind.Utc), id);
    }

    private static string DecodeCursorText(string cursor)
    {
        if (cursor.Length is 0 or > 128 ||
            cursor.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '-' or '_')))
        {
            throw new GoalStoreException(GoalErrorCodes.InvalidRequest);
        }

        string padded = cursor.Replace('-', '+').Replace('_', '/');
        padded += new string('=', (4 - (padded.Length % 4)) % 4);

        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(padded));
        }
        catch (FormatException)
        {
            throw new GoalStoreException(GoalErrorCodes.InvalidRequest);
        }
    }
}
