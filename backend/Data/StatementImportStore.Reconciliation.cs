using System.Text.Json;
using argus.Server.Data.Entities;
using argus.Server.Imports;
using Microsoft.EntityFrameworkCore;

namespace argus.Server.Data;

public sealed record ReconciliationCandidate(Guid Id,
                                              Guid StatementId,
                                              string Source,
                                              string? Filename,
                                              DateOnly StartDate,
                                              DateOnly EndDate,
                                              int Row,
                                              int? Page,
                                              DateOnly Date,
                                              string Amount,
                                              string Description,
                                              bool MissingPrimary,
                                              bool Hidden,
                                              bool Occupied,
                                              string Reason);

public sealed record CandidatePage(Guid RowId, int Version, int Page, int Total, ReconciliationCandidate[] Items);

public sealed record ActiveEvidence(int Slot,
                                    string Decision,
                                    DateOnly? SupportingDate,
                                    Guid? Target,
                                    Guid? Owner,
                                    DateOnly? CountedDate);

public sealed partial class StatementImportStore
{
    public async Task<CandidatePage> CandidatesAsync(FinanceAuthority authority,
                                                      Guid reviewId,
                                                      Guid rowId,
                                                      int expectedVersion,
                                                      int page,
                                                      CancellationToken token = default)
    {
        if (page is < 1 or > 4000) throw new ImportStoreException(ImportErrorCodes.InvalidRequest);

        await using CustomerDbScope scope = await CustomerDbScope.OpenSharedAsync(_contextFactory, authority, token);
        ArgusDbContext context = scope.Context;
        Guid customer = authority.CustomerId;
        await LockReviewHeaderSharedAsync(context, customer, reviewId, token);
        ImportReviewSummaryRecord review = await ReadReviewHeaderAsync(context, customer, reviewId, false, token) ?? throw new ImportStoreException(ImportErrorCodes.NotFound);
        EnsureEditable(review, expectedVersion);
        await ThrowIfCommitExpiredAsync(context, review.ExpiresAt, token);
        if (!await context.FinancialAccounts.AnyAsync(a => a.CustomerId == customer && a.Id == review.FinancialAccountId && a.ImportVersion == review.AccountImportVersion, token))
            throw new ImportStoreException(ImportErrorCodes.ReviewStale);

        string? json = await context.Database.SqlQuery<string>($"""
            SELECT reconciliation_state::text AS "Value" FROM import_review_rows WHERE customer_id = {customer} AND review_id = {reviewId} AND row_id = {rowId}
            """).SingleOrDefaultAsync(token);
        if (json == null) throw new ImportStoreException(ImportErrorCodes.NotFound);

        ReconciliationState state = JsonSerializer.Deserialize<ReconciliationState>(json, _storageJson)!;
        ReconciliationEdge[] edges = state.Edges.Skip((page - 1) * 5).Take(5).ToArray();
        Guid[] ids = edges.Select(e => e.Id).ToArray();
        List<Guid> occupied = await context.Database.SqlQuery<Guid>($"""
            SELECT (reconciliation_state->>'target')::uuid AS "Value" FROM import_review_rows
            WHERE customer_id = {customer} AND review_id = {reviewId} AND row_id <> {rowId} AND (reconciliation_state->>'target')::uuid = ANY({ids})
            """).ToListAsync(token);
        var owners = await (from t in context.Transactions.AsNoTracking()
                            join s in context.StatementImports.AsNoTracking() on t.StatementImportId equals s.Id
                            where t.CustomerId == customer && t.FinancialAccountId == review.FinancialAccountId && ids.Contains(t.Id)
                            select new { Transaction = t, s.SourceFilename, s.StartDate, s.EndDate, s.IsHidden }).ToDictionaryAsync(o => o.Transaction.Id, token);
        ReconciliationCandidate[] candidates = edges.Select(edge =>
        {
            if (!owners.TryGetValue(edge.Id, out var owner) || owner.Transaction.Version != edge.Version) throw new ImportStoreException(ImportErrorCodes.ReviewStale);
            Transaction t = owner.Transaction;

            return new ReconciliationCandidate(t.Id, t.StatementImportId, t.SourceType, owner.SourceFilename, owner.StartDate, owner.EndDate, t.SourceRowNumber, t.SourcePage, t.TransactionDate,
                StatementText.FormatCents((long)(t.Amount * 100)), t.Description, t.DescriptionUnavailable || t.NormalizedDescription.Length == 0, t.IsHiddenByUser || owner.IsHidden, occupied.Contains(t.Id), edge.Reason);
        }).ToArray();
        await scope.CommitAsync(token);

        return new(rowId, expectedVersion, page, state.Edges.Length, candidates);
    }

    private static string? StateJson(ImportReviewRowRecord row) => row.Reconciliation is null ? null : JsonSerializer.Serialize(row.Reconciliation, _storageJson);
    private static ReconciliationCounts? ReadCounts(string? text) => text is null ? null : JsonSerializer.Deserialize<ReconciliationCounts>(text, _storageJson);

    private static ReconciliationCounts Counts(IReadOnlyList<ImportReviewRowRecord> rows) => new(
        rows.Count(r => r.Reconciliation!.Edges.Length > 0),
        rows.Count(r => r.Reconciliation!.Edges.Length == 1),
        rows.Sum(r => r.Reconciliation!.Edges.Length),
        rows.Count(r => r.Reconciliation!.Edges.Length > 1),
        rows.Count(r => r.Reconciliation!.Pending != null),
        rows.Count(r => IsSuppressedRow(r) && !r.Override && r.Reconciliation!.Action != "skip"),
        rows.Count(r => r.Reconciliation!.Action == "match"));

    private static async Task<ILookup<int, StatementReconciliation>> ReadDecisionHistoryAsync(ArgusDbContext context,
                                                                                              Guid customer,
                                                                                              Guid account,
                                                                                              string sourceKind,
                                                                                              DateOnly? start,
                                                                                              DateOnly? end,
                                                                                              string fingerprint,
                                                                                              CorrectionSource? correction,
                                                                                              CancellationToken token)
    {
        IQueryable<StatementImport> sources = context.StatementImports.AsNoTracking().Where(s =>
            s.CustomerId == customer && s.FinancialAccountId == account && s.StatementFingerprint == fingerprint &&
            s.SourceType == sourceKind && s.StartDate == start && s.EndDate == end);
        if (correction != null)
        {
            sources = sources.Where(s => s.Id == correction.Id && s.Version == correction.Version);
        }
        List<StatementReconciliation> previous = await context.StatementReconciliations.AsNoTracking()
            .Where(d => d.CustomerId == customer && d.FinancialAccountId == account && sources.Select(s => s.Id).Contains(d.SupportingImportId))
            .Take(20_001).ToListAsync(token);
        if (previous.Count > 20_000) throw new ImportStoreException(ImportErrorCodes.ProcessingLimit);
        if (correction != null && previous.Count == 0) throw new ImportStoreException(ImportErrorCodes.ReviewStale);

        return previous.ToLookup(d => d.SourceSlot);
    }

    private sealed record PreviousDecision(string? Action, Guid? Target, Guid? Support, int? Count, bool? RequiresCorrection)
    {
        public static PreviousDecision None { get; } = new(null, null, null, null, null);

        public static PreviousDecision From(ReconciliationState state) =>
            new(state.Previous, state.PreviousTarget, state.PreviousSupport, state.PreviousCount, state.PreviousRequiresCorrection);

        public ReconciliationState Apply(ReconciliationState state) => state with
        {
            Previous = Action,
            PreviousTarget = Target,
            PreviousSupport = Support,
            PreviousCount = Count,
            PreviousRequiresCorrection = RequiresCorrection,
        };
    }

    private static PreviousDecision DescribeHistory(ILookup<int, StatementReconciliation> history, ReconciliationSlotRange range, bool correction)
    {
        StatementReconciliation[] prior = Enumerable.Range(range.First, range.Count).SelectMany(n => history[n]).ToArray();
        if (prior.Length == 0) return PreviousDecision.None;

        bool? requiresCorrection = correction && prior.Any(p => p.Decision is "match" or "skip") ? true : null;
        if (range.Count > 1) return new("group", null, null, prior.Length, requiresCorrection);

        (string Decision, Guid? TargetTransactionId)[] outcomes = prior.Select(p => (p.Decision, p.TargetTransactionId)).Distinct().ToArray();
        if (outcomes.Length != 1) return new("conflict", null, null, prior.Length, requiresCorrection);

        Guid[] supports = prior.Select(p => p.SupportingImportId).Distinct().ToArray();

        return new(outcomes[0].Decision, outcomes[0].TargetTransactionId, supports.Length == 1 ? supports[0] : null, prior.Length, requiresCorrection);
    }

    private static async Task BindDecisionsAsync(ArgusDbContext context,
                                                  Guid customer,
                                                  Guid account,
                                                  ParsedStatement parsed,
                                                  DateOnly start,
                                                  DateOnly end,
                                                  string fingerprint,
                                                  CorrectionSource? correction,
                                                  ImportReviewRowRecord[] rows,
                                                  CancellationToken token)
    {
        ILookup<int, StatementReconciliation> history = await ReadDecisionHistoryAsync(context, customer, account, parsed.SourceType, start, end, fingerprint, correction, token);
        // A fingerprint certifies neither choice equivalence nor availability.
        // Never reapply a prior suppression merely because the file is the same.
        int slot = 1;
        foreach (IGrouping<string, int> group in Enumerable.Range(0, rows.Length).GroupBy(i => StatementIdentity.RowSignature(parsed.Rows[i])).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            ReconciliationSlotRange range = new(slot, group.Count());
            PreviousDecision previous = DescribeHistory(history, range, correction != null);
            foreach (int i in group)
            {
                ImportReviewRowRecord row = rows[i];
                ReconciliationState state = row.Reconciliation!;
                bool exact = IsSuppressedRow(row);
                string? pending = exact && previous.RequiresCorrection == true ? "correction_exact" :
                    !exact && previous.Action != null ? "previous" : state.Edges.Length > 1 ? "ambiguous" : null;
                rows[i] = row with
                {
                    Reconciliation = previous.Apply(state with
                    {
                        Slot = slot++,
                        SlotRange = range.Count > 1 ? range : null,
                        ExactDefault = exact,
                        Pending = pending,
                        Correction = correction,
                    }),
                };
            }
        }
    }

    private static async Task<(IReadOnlyList<ImportReviewRowRecord> Rows, HashSet<Guid> Changed)> RebindHistoryAsync(ArgusDbContext context,
                                                                                                                     Guid customer,
                                                                                                                     ImportReviewSummaryRecord review,
                                                                                                                     IReadOnlyList<ImportReviewRowRecord> rows,
                                                                                                                     CancellationToken token)
    {
        CorrectionSource? correction = rows.FirstOrDefault()?.Reconciliation?.Correction;
        ILookup<int, StatementReconciliation> history = await ReadDecisionHistoryAsync(context, customer, review.FinancialAccountId, review.SourceKind,
            review.StartDate, review.EndDate, review.StatementFingerprint, correction, token);
        Dictionary<ReconciliationSlotRange, PreviousDecision> ranges = [];
        HashSet<Guid> changed = [];
        ImportReviewRowRecord[] rebound = new ImportReviewRowRecord[rows.Count];
        for (int i = 0; i < rows.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            ImportReviewRowRecord row = rows[i];
            ReconciliationState state = row.Reconciliation!;
            PreviousDecision old = PreviousDecision.From(state);
            // Do not guess a group member from an older snapshot without an original slot range.
            ReconciliationSlotRange? range = state.SlotRange ?? (state.Previous == "group" ? null : new(state.Slot, 1));
            PreviousDecision? described = null;
            if (range != null && !ranges.TryGetValue(range, out described))
            {
                described = DescribeHistory(history, range, correction != null);
                ranges.Add(range, described);
            }
            PreviousDecision current = described ?? PreviousDecision.None;
            if (old != current)
            {
                // A correction must review the same live supporting decisions that the upload was bound to.
                if (correction != null) throw new ImportStoreException(ImportErrorCodes.ReviewStale);

                changed.Add(row.RowId);
            }
            rebound[i] = row with { Reconciliation = current.Apply(state) };
        }

        return (rebound, changed);
    }

    private static RowDecision Allocation(ImportReviewRowRecord row) =>
        new(row.Skip && !(row.Reconciliation?.ExactDefault ?? IsSuppressedRow(row)), row.Override);

    private static bool DispositionIsConsistent(ImportReviewRowRecord row, ReconciliationState state) =>
        (state.Action != "skip" || (row.Skip && !row.Override && row.ReplaceTransactionId == null)) &&
        (state.Action == "match") == state.Target.HasValue;

    private static void ValidateActions(IReadOnlyList<ImportDecision> commands, Dictionary<Guid, ImportReviewRowRecord> rows)
    {
        HashSet<string> groups = [];
        foreach (ImportDecision command in commands)
        {
            if (!rows.TryGetValue(command.RowId, out ImportReviewRowRecord? row)) throw new ImportStoreException(ImportErrorCodes.InvalidRequest);
            if (row.Reconciliation is not { Version: 1 } state) throw new ImportStoreException(ImportErrorCodes.ReviewStale);
            string? action = command.ReconciliationAction;
            if (command.WithinFileAction != null && (command.WithinFileGroup == null || command.WithinFileGroup != row.WithinFileGroup || !groups.Add(command.WithinFileGroup)))
                throw new ImportStoreException(ImportErrorCodes.InvalidRequest);
            if (action is not (null or "match" or "separate" or "skip" or "reset" or "acknowledge_exact") ||
                (action == "match") != command.MatchTarget.HasValue ||
                (action != null && command.ReplaceTransactionId != null) ||
                (action != null && row.ReplaceTransactionId != null && command.ReplaceExistingDescription != false) ||
                (command.WithinFileAction != null && (command.Skip != null || command.Override != null || command.WithinFileState != null)) ||
                (state.Action == "match" && action == null && (command.Override == true || command.ReplaceExistingDescription == true || command.Description != null)) ||
                (action != null && (command.Skip != null || command.WithinFileAction != null || command.WithinFileState == "skip" || command.ReplaceExistingDescription == true || command.Description != null)) ||
                (action == "skip" && command.WithinFileState == "keep") ||
                (command.Skip is bool skip && command.WithinFileState != null && skip != (command.WithinFileState == "skip")) ||
                (action == "acknowledge_exact" && (!state.ExactDefault || state.Pending != "correction_exact" ||
                    command.Override == true || command.WithinFileState != null)) ||
                (state.PreviousRequiresCorrection == true && IsSuppressedRow(row) && command.Override == true) ||
                (action is "match" or "separate" && state.Edges.Length == 0 && state.Pending == null && state.Previous == null && state.Action == null) ||
                (action == "match" && (row.HasAmbiguousDescriptionMatch || row.Override || command.Override == true || row.ReplaceTransactionId != null ||
                                       row.ValidationCodes.Length != 0 || !state.Edges.Any(e => e.Id == command.MatchTarget))) ||
                (action is "match" or "separate" && IsSuppressedRow(row) && !row.Override))
                throw new ImportStoreException(ImportErrorCodes.InvalidRequest);
        }
        if (commands.Any(c => c.WithinFileAction == null && rows[c.RowId].WithinFileGroup is string key && groups.Contains(key)))
            throw new ImportStoreException(ImportErrorCodes.InvalidRequest);
    }

    private static ReconciliationState? ApplyAction(ImportReviewRowRecord row, ImportDecision command, bool skip)
    {
        if (row.Reconciliation is not { } state) return null;

        string? action = command.ReconciliationAction;
        if (action == "acknowledge_exact") return state with { AcknowledgedExact = true, Pending = null };

        if (skip && (command.Skip == true || command.WithinFileState == "skip" || command.WithinFileAction == "skip_all")) action = "skip";
        if (action == null && ((!skip && state.Action == "skip") || command.ReplaceExistingDescription == true)) action = "reset";
        if (action == null) return state;

        return state with
        {
            Action = action == "reset" ? null : action,
            Target = command.MatchTarget,
            ExactDefault = false,
            Pending = action == "reset" ? state.Pending : null,
            AcknowledgedExact = null,
        };
    }

    private static void ResolveGraph(List<ImportReviewRowRecord> rows,
                                     IReadOnlyDictionary<Guid, ImportReviewRowRecord> old,
                                     IReadOnlyDictionary<Guid, ImportReviewRowRecord> fresh,
                                      bool refresh,
                                      IReadOnlySet<Guid>? historyChanged = null)
    {
        Dictionary<Guid, Guid> claims = [];
        for (int i = 0; i < rows.Count; i++)
        {
            ImportReviewRowRecord row = rows[i];
            ImportReviewRowRecord before = old[row.RowId];
            ImportReviewRowRecord snapshot = fresh[row.RowId];
            ReconciliationState state = before.Reconciliation ?? new(0, [], Pending: "legacy", ExactDefault: before.Skip && IsSuppressedRow(before));
            if (!DispositionIsConsistent(before, state))
                throw new ImportStoreException(refresh ? ImportErrorCodes.ReviewStale : ImportErrorCodes.InvalidRequest);

            ReconciliationEdge[] edges = row.ValidationCodes.Length != 0 || (row.Override && !row.HasAmbiguousDescriptionMatch) ? [] : snapshot.Reconciliation!.Edges;
            bool changed = !state.Edges.SequenceEqual(edges);
            if (changed && !refresh && before.Reconciliation != null && state.Action == "match")
                throw new ImportStoreException(ImportErrorCodes.ReviewStale);
            if (refresh && ((changed && (state.Action != null || state.Edges.Length > 0 || edges.Length > 1)) || historyChanged?.Contains(row.RowId) == true))
            {
                state = state with { Pending = "changed", Action = null, Target = null };
                row = row with { Skip = false };
            }
            bool exact = IsSuppressedRow(snapshot) && !row.Override && state.Action != "skip";
            bool acknowledgedExact = exact && state.AcknowledgedExact == true && before.MatchingTransactionIds.SequenceEqual(snapshot.MatchingTransactionIds);
            if (refresh || (state.ExactDefault && !row.Override) || exact || state.Action == "skip")
            {
                row = row with
                {
                    DuplicateState = snapshot.DuplicateState,
                    DuplicateReasons = snapshot.DuplicateReasons,
                    MatchingTransactionIds = snapshot.MatchingTransactionIds,
                    MatchingImportIds = snapshot.MatchingImportIds,
                    NearCandidates = snapshot.NearCandidates,
                    NearCandidateTotal = snapshot.NearCandidateTotal,
                    Skip = exact || state.Action == "skip" || (row.Skip && !state.ExactDefault),
                };
            }
            if (exact)
            {
                state = state with { Action = null, Target = null };
                row = row with { WithinFileState = row.WithinFileGroup == null ? "none" : "skip" };
            }
            else if (state.ExactDefault && !row.Override && !IsSuppressedRow(snapshot))
            {
                state = state with { Pending = "changed" };
            }
            if (row.ReplaceTransactionId is Guid replacement && !claims.TryAdd(replacement, row.RowId))
                throw new ImportStoreException(ImportErrorCodes.InvalidRequest);
            if (state.Target is Guid target && (row.Skip || row.Override || row.HasAmbiguousDescriptionMatch || row.ReplaceTransactionId != null ||
                !edges.Any(e => e.Id == target) || !claims.TryAdd(target, row.RowId)))
                throw new ImportStoreException(ImportErrorCodes.InvalidRequest);
            rows[i] = row with { Reconciliation = state with { Edges = edges, ExactDefault = exact && row.Skip, AcknowledgedExact = acknowledgedExact ? true : null } };
        }
        for (int i = 0; i < rows.Count; i++)
        {
            ImportReviewRowRecord row = rows[i];
            ReconciliationState state = row.Reconciliation!;
            string? pending = state.Pending;
            if (state.ExactDefault)
                pending = state.PreviousRequiresCorrection == true && state.AcknowledgedExact != true ? "correction_exact" : null;
            else if (state.Action != null || row.ReplaceTransactionId != null) pending = null;
            else if (row.HasAmbiguousDescriptionMatch && state.Edges.Length > 0) pending = "description";
            else if (state.Edges.Any(edge => claims.ContainsKey(edge.Id))) pending = "claimed";
            else if (state.Previous != null) pending ??= "previous";
            else if (state.Edges.Length > 1) pending ??= "ambiguous";
            rows[i] = row with { Reconciliation = state with { Pending = pending } };
        }
    }

    private async Task CheckGraphAsync(ArgusDbContext context,
                                        Guid customer,
                                        ImportReviewSummaryRecord review,
                                        IReadOnlyList<ImportReviewRowRecord> rows,
                                        CancellationToken token)
    {
        if (rows.Any(r => r.Reconciliation is not { Version: 1 } state || !DispositionIsConsistent(r, state)))
            throw new ImportStoreException(ImportErrorCodes.ReviewStale);
        if (rows.Any(r => r.Reconciliation!.Pending != null)) throw new ImportStoreException(ImportErrorCodes.DuplicateDecisionRequired);

        Guid[] ids = rows.SelectMany(r => r.Reconciliation!.Edges.Select(e => e.Id)).Distinct().ToArray();
        if (ids.Length > 0)
        {
            await context.Database.SqlQuery<Guid>($"""
                SELECT id AS "Value" FROM transactions WHERE customer_id = {customer} AND financial_account_id = {review.FinancialAccountId}
                AND id = ANY({ids}) ORDER BY id FOR SHARE
                """).ToListAsync(token);
        }
        Dictionary<Guid, ImportReviewRowRecord> old = rows.ToDictionary(r => r.RowId);
        DuplicateSnapshot snapshot = await ComputeDuplicateSnapshotAsync(context, customer, review.FinancialAccountId, review.SourceKind, rows.Select(ToParsedRow).ToArray(), rows.ToDictionary(r => r.RowId, Allocation), token);
        List<ImportReviewRowRecord> verified = rows.ToList();
        ResolveGraph(verified, old, snapshot.Rows.ToDictionary(r => r.RowId), false);
        if (Counts(verified) != review.Reconciliation || ComputeSummaryHash(review.Id, review.Version, verified, CountRows(verified), review.StatementOverride) != review.SummaryHash)
            throw new ImportStoreException(ImportErrorCodes.ReviewStale);

        if (rows[0].Reconciliation!.Correction is CorrectionSource source)
        {
            if (await LockStatementAsync(context, customer, source.Id, token) == null)
                throw new ImportStoreException(ImportErrorCodes.ReviewStale);

            await RebindHistoryAsync(context, customer, review, rows, token);
        }
    }

    private static async Task SaveDecisionsAsync(ArgusDbContext context,
                                                 Guid customer,
                                                 Guid account,
                                                 Guid statement,
                                                 IReadOnlyList<ImportReviewRowRecord> rows,
                                                 CancellationToken token)
    {
        if (rows[0].Reconciliation!.Correction is CorrectionSource source)
        {
            await context.StatementReconciliations.Where(d => d.CustomerId == customer && d.SupportingImportId == source.Id && d.FinancialAccountId == account).ExecuteDeleteAsync(token);
            await context.Database.ExecuteSqlInterpolatedAsync($"UPDATE statement_imports SET version = version + 1, updated_at = NOW() WHERE customer_id = {customer} AND id = {source.Id}", token);
        }
        foreach (ImportReviewRowRecord[] batch in rows.Where(r => r.Reconciliation is { Slot: > 0, Action: not null }).Chunk(2_000))
        {
            await context.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO statement_reconciliations (customer_id, financial_account_id, supporting_import_id, source_slot, decision, target_transaction_id, supporting_date)
                SELECT {customer}, {account}, {statement}, slot, action, target, day FROM unnest(
                    {batch.Select(r => r.Reconciliation!.Slot).ToArray()}::integer[],
                    {batch.Select(r => r.Reconciliation!.Action!).ToArray()}::text[],
                    {batch.Select(r => r.Reconciliation!.Target).ToArray()}::uuid[],
                    {batch.Select(r => r.Reconciliation!.Target == null ? null : r.TransactionDate).ToArray()}::date[]
                ) AS d(slot, action, target, day)
                """, token);
        }
    }
}
