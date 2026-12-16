using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using argus.Server.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace argus.Server.OperationalHealth;

internal sealed class OperationalHealthProbes(string databaseUrl, string? pingOrigin, int port)
{
    private static readonly HttpClient _http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        MaxConnectionsPerServer = 1,
    });

    private readonly string _proof = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
    private readonly Uri? _target = PingTarget(pingOrigin, port);

    internal IResult Ping(HttpContext context)
    {
        if (context.Connection.RemoteIpAddress is not { } address || !IPAddress.IsLoopback(address) ||
            !context.Request.Headers.TryGetValue(OperationalHealthNames.ProbeHeader, out var values) ||
            values.Count != 1 || values[0] is not { Length: 64 } value ||
            !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(value), Encoding.ASCII.GetBytes(_proof)))
        {
            return Results.NotFound();
        }

        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers[OperationalHealthNames.ProbeHeader] = ReplyProof(_proof);

        return Results.NoContent();
    }

    internal static Uri? PingTarget(string? origin, int expectedPort)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out Uri? uri) ||
            uri.Scheme != Uri.UriSchemeHttp ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.AbsolutePath != "/" ||
            uri.Port != expectedPort ||
            uri.Host is not ("127.0.0.1" or "[::1]"))
        {
            return null;
        }

        return new Uri(uri, OperationalHealthNames.PingPath);
    }

    internal async Task RunAsync(OperationalHealthObservations sink, CancellationToken stoppingToken)
    {
        if (_target is not null)
        {
            await MeasureAsync(sink, OperationalHealthNames.BoundaryHttpProbe, "health.http", HttpAsync, stoppingToken);
        }

        await MeasureAsync(sink, OperationalHealthNames.BoundaryDatabaseProbe, "health.database", DatabaseAsync, stoppingToken);
    }

    private async Task<bool> HttpAsync(CancellationToken cancellationToken)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, _target);
        request.Headers.Add(OperationalHealthNames.ProbeHeader, _proof);
        using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

        return response.StatusCode == HttpStatusCode.NoContent &&
               response.Headers.TryGetValues(OperationalHealthNames.ProbeHeader, out IEnumerable<string>? values) &&
               values.SequenceEqual([ReplyProof(_proof)], StringComparer.Ordinal);
    }

    private static string ReplyProof(string proof) => Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(proof)));

    private async Task<bool> DatabaseAsync(CancellationToken cancellationToken)
    {
        // The normal runtime URL carries the same login and TLS policy. This
        // single-worker probe uses EF with pooling and multiplexing disabled,
        // so it never borrows a business pool connection and stays inside the
        // repository persistence boundary.
        NpgsqlConnectionStringBuilder connectionString = new(PersistenceOptions.BuildConnectionString(databaseUrl))
        {
            Pooling = false,
            Multiplexing = false,
            Enlist = false,
            Timeout = 2,
            CommandTimeout = 2,
            CancellationTimeout = -1,
        };
        DbContextOptionsBuilder<ArgusDbContext> options = new();
        PersistenceOptions.Configure(options, connectionString.ConnectionString);
        await using ArgusDbContext context = new(options.Options);
        int? value = await context.Database
            .SqlQueryRaw<int>("SELECT 1 AS \"Value\"")
            .SingleAsync(cancellationToken);

        return value == 1;
    }

    private static async Task MeasureAsync(OperationalHealthObservations sink,
                                            string boundary,
                                            string operation,
                                            Func<CancellationToken, Task<bool>> check,
                                            CancellationToken stoppingToken)
    {
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        long began = Stopwatch.GetTimestamp();
        bool succeeded;
        try
        {
            succeeded = await check(deadline.Token);
        }
        catch (Exception) when (!stoppingToken.IsCancellationRequested)
        {
            succeeded = false;
        }

        if (!stoppingToken.IsCancellationRequested)
        {
            sink.Record(boundary, operation,
                        succeeded ? OperationalHealthNames.OutcomeSuccess : OperationalHealthNames.OutcomeSystemFailure,
                        durationMs: OperationalHealthObservations.Elapsed(began), category: succeeded ? null : "probe_failed");
        }
    }
}
