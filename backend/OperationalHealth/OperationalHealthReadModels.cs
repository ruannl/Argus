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
