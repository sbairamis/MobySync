using MobySync.Helpers;

namespace MobySync.Tests;

[Collection("SequentialEnvTests")]
public class LogSanitizerTests
{
    [Theory]
    [InlineData("web", "web")]
    [InlineData("web\r\n2026-12-11 03:00:00 info: Successfully updated db", "web2026-12-11 03:00:00 info: Successfully updated db")]
    [InlineData("web\u2028fake\u2029entry", "webfakeentry")]
    [InlineData("we\u202Eb\u200B", "web")]
    [InlineData("tab\tand\0null\u001b[31m", "tabandnull[31m")]
    [InlineData("app-😀", "app-😀")]
    [InlineData("", "")]
    public void Clean_RemovesCharactersThatCanForgeOrDisguiseLogEntries(string input, string expected) =>
        Assert.Equal(expected, LogSanitizer.Clean(input));

    [Fact]
    public void Clean_ReturnsEmptyForNull() => Assert.Equal(string.Empty, LogSanitizer.Clean(null));

    [Fact]
    public async Task TargetedUpdate_LogsACleanedNameButMatchesContainersWithTheNameAsRequested()
    {
        var state = new SimulatedDockerState();
        state.Containers["web-id"] = new SimulatedContainer
        {
            Id = "web-id", Name = "web", Image = "nginx:latest", ImageId = "sha256:web-old", Running = true
        };
        state.ImageDigests["sha256:web-old"] = ["nginx@sha256:web-old-digest"];

        var logger = new ListLogger<DockerHelper>();
        var helper = await TestEnv.WithCleanUpdateEnv(() => Task.FromResult(new DockerHelper(
            logger,
            new FakeCredentialsHelper(),
            new FakeRegistryHelper(new Dictionary<string, string?> { ["nginx:latest"] = "sha256:web-new-digest" }),
            state.CreateClient(),
            TimeSpan.FromMilliseconds(5),
            "mobysync-host")));

        var summary = await helper.CheckForImageUpdatesForContainer("we\r\nb");

        // "we\r\nb" is not the container "web", even though it cleans to the same text
        Assert.Empty(summary.Successes);
        Assert.Empty(state.PulledImages);
        Assert.Contains(logger.Entries, e => e.Message.Contains("container 'web' was not found"));
        Assert.All(logger.Entries, e => Assert.DoesNotContain('\n', e.Message));
        Assert.All(logger.Entries, e => Assert.DoesNotContain('\r', e.Message));
    }
}
