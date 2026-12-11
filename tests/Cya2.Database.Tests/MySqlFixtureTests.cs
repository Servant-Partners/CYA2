using Xunit;

namespace Cya2.Database.Tests;

public sealed class MySqlFixtureTests
{
    [Fact]
    public void DockerFailure_IncludesDiagnosticsAndRedactsGeneratedPassword()
    {
        var result = new MySqlFixture.CommandResult(125, "image pull failed; credential=temporary-secret");

        var error = MySqlFixture.DockerFailure("start disposable MySQL container", result, "temporary-secret");

        Assert.Contains("start disposable MySQL container", error.Message);
        Assert.Contains("125", error.Message);
        Assert.Contains("image pull failed", error.Message);
        Assert.Contains("[REDACTED]", error.Message);
        Assert.DoesNotContain("temporary-secret", error.Message);
    }
}