namespace argus.Server.Goals;

public sealed record GoalOpening(long SetAsideCents, long PaidCents, DateOnly OccurredOn);

public sealed record GoalCreateRequest(
    Guid Id,
    string GoalKind,
    string Name,
    long TargetCents,
    DateOnly? TargetDate,
    GoalOpening? Opening);

public sealed record GoalUpdateRequest(
    string Name,
    long TargetCents,
    DateOnly? TargetDate,
    long ExpectedVersion);

public sealed record GoalLifecycleRequest(long ExpectedVersion);

public sealed record GoalEntryCreateRequest(
    Guid Id,
    string Kind,
    long AmountCents,
    string? Source,
    bool? RefundRetained,
    DateOnly OccurredOn,
    string? Note,
    long ExpectedVersion);

public sealed record GoalReverseRequest(
    Guid Id,
    DateOnly OccurredOn,
    string? Note,
    long ExpectedVersion);

public sealed record GoalListResponse(IReadOnlyList<GoalView> Items, string? NextCursor);

public sealed record GoalEntryListResponse(IReadOnlyList<GoalEntryView> Items, string? NextCursor);

public sealed record GoalEntryCommandResponse(GoalView Goal, GoalEntryView Entry);

public static class GoalErrorCodes
{
    public const string InvalidRequest = "invalid_request";
    public const string Unauthorized = "unauthorized";
    public const string NotFound = "not_found";
    public const string VersionConflict = "version_conflict";
    public const string GoalExists = "goal_exists";
    public const string GoalArchived = "goal_archived";
    public const string GoalBusy = "goal_busy";
    public const string EntryExists = "entry_exists";
    public const string EntryAlreadyReversed = "entry_already_reversed";
    public const string InsufficientSetAside = "insufficient_set_aside";
    public const string RefundExceedsPaid = "refund_exceeds_paid";
    public const string ReversalInvalid = "reversal_invalid";
    public const string RequestTooLarge = "request_too_large";
    public const string RateLimited = "rate_limited";

    public static int StatusFor(string code) => code switch
    {
        NotFound => 404,
        RequestTooLarge => 413,
        VersionConflict or GoalExists or GoalArchived or GoalBusy or EntryExists or EntryAlreadyReversed => 409,
        RateLimited => 429,
        _ => 400,
    };
}

public sealed class GoalStoreException(string code) : Exception(code)
{
    public string Code { get; } = code;
}
