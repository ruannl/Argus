using argus.Server.Http;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace argus.Server.Tests;

public sealed class FinanceGuardRetryTests
{
    [Fact]
    public async Task RetriesTransientReadFailuresAndThenSucceeds()
    {
        int attempts = 0;
        IResult result = await FinanceGuard.ReadWithRetryAsync(() =>
        {
            attempts++;
            if (attempts < 3)
            {
                throw Wrapped(PostgresErrorCodes.SerializationFailure);
            }

            return Task.FromResult(Results.Ok());
        }, "test_read", NullLogger.Instance, CancellationToken.None);

        Assert.IsType<Ok>(result);
        Assert.Equal(3, attempts);
    }

    [Fact]
    public async Task DoesNotRetryQueryCancellation()
    {
        int attempts = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            FinanceGuard.ReadWithRetryAsync(() =>
            {
                attempts++;
                throw Wrapped(PostgresErrorCodes.QueryCanceled);
            }, "test_read", NullLogger.Instance, CancellationToken.None));

        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task DoesNotRetryWhenTheCallerAlreadyCancelled()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        int attempts = 0;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            FinanceGuard.ReadWithRetryAsync(() =>
            {
                attempts++;
                throw Wrapped(PostgresErrorCodes.SerializationFailure);
            }, "test_read", NullLogger.Instance, cancellation.Token));

        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task GivesUpAfterThreeTransientFailures()
    {
        int attempts = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            FinanceGuard.ReadWithRetryAsync(() =>
            {
                attempts++;
                throw Wrapped(PostgresErrorCodes.SerializationFailure);
            }, "test_read", NullLogger.Instance, CancellationToken.None));

        Assert.Equal(3, attempts);
    }

    private static InvalidOperationException Wrapped(string sqlState) =>
        new("wrapped", new PostgresException("test", "ERROR", "ERROR", sqlState));
}
