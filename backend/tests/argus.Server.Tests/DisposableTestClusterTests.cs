using Npgsql;

namespace argus.Server.Tests;

public sealed class DisposableTestClusterTests
{
    private const string ClusterId = "7343816240140989973";
    private const string ClusterName = "argus_test_00000000000000000000000000000001";
    private const string Password = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    private static string Url(string host = "127.0.0.1",
                              string database = "argus_test",
                              string user = "postgres",
                              string? password = null,
                              string query = "?sslmode=disable",
                              int port = 5432) =>
        $"postgres://{user}:{password ?? Password}@{host}:{port}/{database}{query}";

    [Fact]
    public void VerifiedProvenanceIsAccepted()
    {
        NpgsqlConnectionStringBuilder options = DisposableTestCluster.ValidateTarget(Url(), ClusterId, ClusterName);

        Assert.Equal("postgres", options.Username);
        Assert.Equal(5, options.Timeout);
        Assert.False(options.Pooling);
    }

    [Theory]
    [InlineData("0", ClusterName)]
    [InlineData("", ClusterName)]
    [InlineData("not-a-number", ClusterName)]
    [InlineData(ClusterId, "argus_test_0000000000000000000000000000000")]
    [InlineData(ClusterId, "argus_test_0000000000000000000000000000000z")]
    [InlineData(ClusterId, "other_test_00000000000000000000000000000000")]
    [InlineData(null, ClusterName)]
    [InlineData(ClusterId, null)]
    public void MissingOrWrongClusterProofIsRefused(string? clusterId, string? clusterName)
    {
        InvalidOperationException failure = Assert.Throws<InvalidOperationException>(
            () => DisposableTestCluster.ValidateTarget(Url(), clusterId, clusterName));
        Assert.Contains("verified disposable PostgreSQL cluster", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("192.0.2.1", "argus_test", "postgres", null)]
    [InlineData("localhost", "argus_test", "postgres", null)]
    [InlineData("127.0.0.1", "argus", "postgres", null)]
    [InlineData("127.0.0.1", "argus_test", "argus_runtime", null)]
    [InlineData("127.0.0.1", "argus_test", "postgres", "short")]
    [InlineData("127.0.0.1", "argus_test", "postgres", "ZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZ")]
    public void UnsafeTargetsAreRefused(string host, string database, string user, string? password)
    {
        InvalidOperationException failure = Assert.Throws<InvalidOperationException>(
            () => DisposableTestCluster.ValidateTarget(Url(host, database, user, password), ClusterId, ClusterName));
        Assert.Contains("verified disposable PostgreSQL cluster", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("postgresql://postgres:" + Password + "@127.0.0.1:5432/argus_test")]
    [InlineData("postgres://postgres:" + Password + "@127.0.0.1:5432/argus_test?role=argus_runtime")]
    public void UnsafeUrlShapesAreRefused(string url)
    {
        InvalidOperationException failure = Assert.Throws<InvalidOperationException>(
            () => DisposableTestCluster.ValidateTarget(url, ClusterId, ClusterName));
        Assert.Contains("verified disposable PostgreSQL cluster", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NamedTestDatabaseWithoutClusterProofIsRejectedBeforeRoleSetup()
    {
        string? savedName = Environment.GetEnvironmentVariable("ARGUS_TEST_CLUSTER_NAME");
        try
        {
            Environment.SetEnvironmentVariable("ARGUS_TEST_CLUSTER_NAME", null);
            // Missing proof alone must refuse an otherwise valid local target.
            // Port 1 keeps a validation regression from reaching a real server.
            string url = Url(port: 1);
            InvalidOperationException failure = await Assert.ThrowsAsync<InvalidOperationException>(
                () => DatabaseRoleFixture.EnsureAsync(url));
            Assert.Contains("verified disposable PostgreSQL cluster", failure.Message, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ARGUS_TEST_CLUSTER_NAME", savedName);
        }
    }

    [Theory]
    [InlineData("ARGUS_TEST_CLUSTER_ID", "1")]
    [InlineData("ARGUS_TEST_CLUSTER_NAME", "argus_test_00000000000000000000000000000000")]
    public async Task LiveArgusTestDatabaseWithWrongClusterProofIsRejected(string variable, string wrongValue)
    {
        string url = TestEnvironment.RequireTestDatabaseUrl();
        string? saved = Environment.GetEnvironmentVariable(variable);
        try
        {
            Environment.SetEnvironmentVariable(variable, wrongValue);
            Assert.Throws<InvalidOperationException>(TestEnvironment.RequireTestDatabaseUrl);
            await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleFixture.EnsureAsync(url));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, saved);
        }
    }
}
