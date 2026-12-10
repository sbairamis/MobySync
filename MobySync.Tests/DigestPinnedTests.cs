using Microsoft.Extensions.Logging.Abstractions;
using MobySync.Helpers;

namespace MobySync.Tests;

/// <summary>
/// An image pinned by digest ("nginx@sha256:...") is one exact image the user chose: it is skipped like a pinned
/// version, and it must not break the parsing of its name or the update of the rest of its group.
/// </summary>
[Collection("SequentialEnvTests")]
public class DigestPinnedTests
{
    private const string Digest = "sha256:0d17b565c37bcbd895e9d92315a05c1c3c9a29f762b011a10c54a66cd53c9b31";

    [Theory]
    [InlineData("nginx@" + Digest, "nginx", null)]
    [InlineData("nginx:1.27@" + Digest, "nginx", "1.27")]
    [InlineData("ghcr.io/org/app:stable@" + Digest, "ghcr.io/org/app", "stable")]
    [InlineData("localhost:5000/app@" + Digest, "localhost:5000/app", null)]
    [InlineData("localhost:5000/app:2@" + Digest, "localhost:5000/app", "2")]
    public void Parsing_DigestReferences_SplitsNameAndTag(string image, string baseName, string? tag)
    {
        Assert.Equal(baseName, ImageTagResolver.FetchBaseImageName(image));
        Assert.Equal(tag, ImageTagResolver.ExtractTagFromImage(image));
        Assert.True(ImageTagResolver.IsPinnedByDigest(image));
    }

    [Theory]
    [InlineData("nginx")]
    [InlineData("nginx:latest")]
    [InlineData("localhost:5000/app:2")]
    public void IsPinnedByDigest_TagReferences_IsFalse(string image) =>
        Assert.False(ImageTagResolver.IsPinnedByDigest(image));

    private static SimulatedDockerState DbPinnedWithApi()
    {
        var state = new SimulatedDockerState();
        state.Containers["db-id"] = new SimulatedContainer
        {
            Id = "db-id", Name = "db", Image = $"postgres:16@{Digest}", ImageId = "sha256:pg", Running = true, Hostname = "db-id"
        };
        state.Containers["api-id"] = new SimulatedContainer
        {
            Id = "api-id", Name = "api", Image = "myorg/api:latest", ImageId = "sha256:api-old", Running = true, Hostname = "api-id",
            Labels = new Dictionary<string, string> { ["com.mobysync.depends-on"] = "db" }
        };
        state.ImageDigests["sha256:pg"] = [$"postgres@{Digest}"];
        state.ImageDigests["sha256:api-old"] = ["myorg/api@sha256:old"];
        return state;
    }

    private static DockerHelper CreateHelper(SimulatedDockerState state, FakeRegistryHelper registry) =>
        new(NullLogger<DockerHelper>.Instance, new FakeCredentialsHelper(), registry, state.CreateClient(),
            stabilityWindow: TimeSpan.FromMilliseconds(5), selfHostname: "not-a-container",
            healthCheckTimeout: TimeSpan.FromSeconds(1), pollInterval: TimeSpan.FromMilliseconds(2));

    private static FakeRegistryHelper Registry() => new(new Dictionary<string, string?>
    {
        ["postgres:16"] = "sha256:newer-postgres",
        ["myorg/api:latest"] = "sha256:api-new"
    });

    [Fact]
    public async Task UpdateCycle_DigestPinnedContainer_IsSkippedAndItsGroupStillUpdates()
    {
        Environment.SetEnvironmentVariable("EXCLUDED_CONTAINERS", "");
        Environment.SetEnvironmentVariable("IMAGE_TAG_OVERRIDES", "");

        var state = DbPinnedWithApi();
        var summary = await CreateHelper(state, Registry()).CheckForImageUpdates();

        Assert.Empty(summary.FailedPulls);
        var skipped = Assert.Single(summary.Skipped);
        Assert.Equal("db", skipped.ContainerName);
        Assert.Equal("postgres", skipped.ImageName);
        Assert.Contains("digest", skipped.ErrorMessage);
        Assert.Equal("api", Assert.Single(summary.Successes).ContainerName);
        Assert.Equal("db-id", Assert.Single(state.Containers.Values, c => c.Name == "db").Id);
    }

    [Fact]
    public async Task DryRunCheck_DigestPinnedContainer_IsSkipped()
    {
        Environment.SetEnvironmentVariable("EXCLUDED_CONTAINERS", "");
        Environment.SetEnvironmentVariable("IMAGE_TAG_OVERRIDES", "");

        var check = await CreateHelper(DbPinnedWithApi(), Registry()).CheckForAvailableUpdates();

        Assert.Empty(check.Errors);
        Assert.Equal("db", Assert.Single(check.Skipped).ContainerName);
        Assert.Equal("api", Assert.Single(check.UpdatesAvailable).ContainerName);
    }
}
