using System.Reflection;

namespace MobySync.Helpers;

public static class AppVersion
{
    public static string Current { get; } = Resolve();

    private static string Resolve()
    {
        var assembly = typeof(AppVersion).Assembly;
        var informationalVersion = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

        if (string.IsNullOrWhiteSpace(informationalVersion))
            return assembly.GetName().Version?.ToString(3) ?? "unknown";

        // The SDK appends "+<commit sha>" when building from a git checkout; strip it so local and Docker builds report the same value
        var metadataIndex = informationalVersion.IndexOf('+');
        return metadataIndex >= 0 ? informationalVersion[..metadataIndex] : informationalVersion;
    }
}
