namespace MobySync.Tests;

/// <summary>
/// DockerHelper reads its configuration from environment variables in its constructor. Tests using this
/// must be in the "SequentialEnvTests" collection so they don't race on the process environment.
/// </summary>
internal static class TestEnv
{
    private static readonly string[] UpdateKeys = ["EXCLUDED_CONTAINERS", "IMAGE_TAG_OVERRIDES", "PRUNE_IMAGES"];

    /// <summary>Runs <paramref name="action"/> with the update-cycle variables cleared, restoring them afterwards.</summary>
    public static async Task<T> WithCleanUpdateEnv<T>(Func<Task<T>> action)
    {
        var previous = UpdateKeys.ToDictionary(k => k, Environment.GetEnvironmentVariable);

        foreach (var key in UpdateKeys)
            Environment.SetEnvironmentVariable(key, "");

        try
        {
            return await action();
        }
        finally
        {
            foreach (var (key, value) in previous)
                Environment.SetEnvironmentVariable(key, value);
        }
    }
}
