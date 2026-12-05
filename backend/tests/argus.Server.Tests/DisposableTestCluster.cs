using argus.Server.Data;
using Npgsql;

namespace argus.Server.Tests;

internal static class DisposableTestCluster
{
    private const string Refusal = "Isolation tests require a verified disposable PostgreSQL cluster. Run node scripts/run-backend-tests.mjs.";

    internal static async Task<NpgsqlConnection> OpenVerifiedAdminAsync(string? url, CancellationToken cancellationToken = default)
    {
        string? clusterId = Environment.GetEnvironmentVariable("ARGUS_TEST_CLUSTER_ID");
        string? clusterName = Environment.GetEnvironmentVariable("ARGUS_TEST_CLUSTER_NAME");
        NpgsqlConnectionStringBuilder options = ValidateTarget(url, clusterId, clusterName);

        NpgsqlConnection connection = new(options.ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            await using NpgsqlCommand command = connection.CreateCommand();
            command.CommandTimeout = 5;
            command.CommandText = """
                SELECT system_identifier::text FROM pg_catalog.pg_control_system()
                WHERE pg_catalog.current_database() = 'argus_test'
                  AND pg_catalog.current_setting('cluster_name') = @cluster_name
                """;
            command.Parameters.AddWithValue("cluster_name", clusterName!);
            if (await command.ExecuteScalarAsync(cancellationToken) is not string actual ||
                !string.Equals(actual, clusterId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(Refusal);
            }

            return connection;
        }
        catch (NpgsqlException)
        {
            await connection.DisposeAsync();
            throw new InvalidOperationException(Refusal);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Checks every provenance field without connecting, so a target is refused
    /// before role setup or truncation and each condition can be tested alone.
    /// </summary>
    internal static NpgsqlConnectionStringBuilder ValidateTarget(string? url, string? clusterId, string? clusterName)
    {
        const string namePrefix = "argus_test_";
        if (!ulong.TryParse(clusterId, out ulong id) || id == 0 ||
            clusterName is not { Length: 43 } || !clusterName.StartsWith(namePrefix, StringComparison.Ordinal) ||
            !clusterName[namePrefix.Length..].All(char.IsAsciiHexDigit) ||
            !Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ||
            uri.Scheme != "postgres" || uri.Host != "127.0.0.1" || uri.Port <= 0 ||
            uri.AbsolutePath != "/argus_test")
        {
            throw new InvalidOperationException(Refusal);
        }

        var options = new NpgsqlConnectionStringBuilder(PersistenceOptions.BuildConnectionString(url!))
        {
            Timeout = 5,
            Pooling = false,
        };
        if (options.Username != "postgres" || options.Options is not null ||
            options.Password is not { Length: 64 } password || !password.All(char.IsAsciiHexDigit))
        {
            throw new InvalidOperationException(Refusal);
        }

        return options;
    }
}
