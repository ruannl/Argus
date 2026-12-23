namespace argus.Server.Imports;

/// <summary>
/// Test-only observation seam between the review header projection and the
/// review rows/count read. Production always resolves the no-op instance; a
/// test host can pause here to prove the shared review-header lock serializes a
/// competing writer without a production toggle.
/// </summary>
public interface IImportReviewReadObserver
{
    Task AfterHeaderBeforeRowsAsync(Guid reviewId, CancellationToken cancellationToken);
}

public sealed class NoopImportReviewReadObserver : IImportReviewReadObserver
{
    public static NoopImportReviewReadObserver Instance { get; } = new();

    public Task AfterHeaderBeforeRowsAsync(Guid reviewId, CancellationToken cancellationToken) =>
        Task.CompletedTask;
}
