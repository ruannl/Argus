namespace argus.Server.OperationalHealth;

public sealed record RosterEntry(string Service, string Instance, string Status);

public sealed record RosterReport(string Membership, string? Reason, IReadOnlyList<RosterEntry> Entries);

public sealed record CoverageInterval(string Kind,
                                      DateTimeOffset Start,
                                      DateTimeOffset End,
                                      Guid? Epoch,
                                      string? Roster = null);

public sealed record SourceCoverage(string Service,
                                    string Instance,
                                    string Roster,
                                    string EpochStatus,
                                    DateTimeOffset? LastObserved,
                                    IReadOnlyList<CoverageInterval> Intervals);

public sealed record CoverageReadOutcome(string Status, string? Reason, SourceCoverage? Coverage);

public sealed record OperationSummary(string Service,
                                      string? Operation,
                                      DateTimeOffset From,
                                      DateTimeOffset To,
                                      int Completed,
                                      int Failures,
                                      int Successes,
                                      int ExpectedRefusals,
                                      int Cancelled,
                                      int Unknown,
                                      double? FailureRate,
                                      int? P95DurationMs,
                                      DateTimeOffset? FirstObserved,
                                      DateTimeOffset? LastObserved);

public sealed record SummaryReadOutcome(string Status, string? Reason, OperationSummary? Summary);

internal sealed record HealthSnapshot(int Version,
                                      string Deployment,
                                      DateTimeOffset AsOf,
                                      string Window,
                                      DateTimeOffset From,
                                      DateTimeOffset To,
                                      string Membership,
                                      IReadOnlyList<HealthSource> Sources,
                                      IReadOnlyList<HealthMetric> Metrics,
                                      ImportTotals Imports,
                                      IReadOnlyList<HealthFailure> Failures,
                                      string? NextCursor);

internal sealed record AdminSnapshotResult(string Status, HealthSnapshot? Snapshot);

internal sealed record HealthSource(string Service,
                                    string Instance,
                                    string Roster,
                                    string Collection,
                                    DateTimeOffset? LastObserved,
                                    HealthProbe? Http,
                                    HealthProbe? Database,
                                    IReadOnlyList<HealthSpan> Intervals);

internal sealed record HealthSpan(string Kind, DateTimeOffset Start, DateTimeOffset End);

internal sealed record HealthProbe(string Outcome, DateTimeOffset ObservedAt, int DurationMs);

internal sealed record HealthMetric(string Service,
                                    string? Instance,
                                    string Boundary,
                                    string Operation,
                                    int Total,
                                    int Completed,
                                    int Failures,
                                    int Validation,
                                    int Access,
                                    int Lifecycle,
                                    int RateLimit,
                                    int Cancelled,
                                    int Unknown,
                                    int Samples,
                                    int? P95Ms,
                                    DateTimeOffset FirstObserved,
                                    DateTimeOffset LastObserved)
{
    public double? FailureRate => Completed == 0 ? null : (double)Failures / Completed;
}

internal sealed record ImportTotals(int Inspected,
                                    int Prepared,
                                    int FirstCommits,
                                    int Replays,
                                    int Rejections,
                                    int Failures,
                                    int Unconfirmed);

internal sealed record HealthFailure(DateTimeOffset ObservedAt,
                                     string Service,
                                     string Instance,
                                     string Boundary,
                                     string Operation,
                                     string Outcome,
                                     int? Status,
                                     int? DurationMs,
                                     string Category,
                                     string? CorrelationRef,
                                     Guid? CustomerRef);
