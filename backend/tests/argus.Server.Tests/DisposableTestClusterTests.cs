namespace argus.Server.Tests;

public sealed class DisposableTestClusterTests
{
    [Fact]
    public async Task NamedTestDatabaseWithoutClusterProofIsRejectedBeforeRoleSetup()
    {
        string? savedName = Environment.GetEnvironmentVariable("ARGUS_TEST_CLUSTER_NAME");
        try
        {
            Environment.SetEnvironmentVariable("ARGUS_TEST_CLUSTER_NAME", null);
            // This URL must never be contacted; use a reserved non-routable
            // destination even if validation regresses.
            string url = $"postgres://postgres:{new string('a', 64)}@192.0.2.1:5432/argus_test";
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
