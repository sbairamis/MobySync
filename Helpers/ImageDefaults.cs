using Docker.DotNet.Models;

namespace MobySync.Helpers;

/// <summary>
/// Docker reports a container's config as its image's defaults merged with what was set when the container was
/// created, without recording which is which. Recreating the container on a new image from that merged config would
/// pin the old image's entrypoint, environment, labels and healthcheck onto the new one, which breaks any image that
/// changes them between versions. Values identical to the old image's defaults are left out, so Docker fills in the
/// new image's own; anything that differs from them was set by the user and is kept.
/// </summary>
public static class ImageDefaults
{
    public static void RemoveInherited(CreateContainerParameters create, DockerOCIImageConfig oldImage)
    {
        var entrypointInherited = SameList(create.Entrypoint, oldImage.Entrypoint);

        if (entrypointInherited)
            create.Entrypoint = null;

        // Docker only fills CMD from the image when no entrypoint is given, so with a custom entrypoint CMD stays
        if (entrypointInherited && SameList(create.Cmd, oldImage.Cmd))
            create.Cmd = null;

        if (SameText(create.WorkingDir, oldImage.WorkingDir))
            create.WorkingDir = string.Empty; // Docker fills an empty value from the image

        if (SameText(create.User, oldImage.User))
            create.User = string.Empty; // Docker fills an empty value from the image

        if (SameText(create.StopSignal, oldImage.StopSignal))
            create.StopSignal = null;

        if (create.Env is not null && oldImage.Env is { Count: > 0 })
        {
            var imageEnv = new HashSet<string>(oldImage.Env, StringComparer.Ordinal);
            create.Env = create.Env.Where(entry => !imageEnv.Contains(entry)).ToList();
        }

        if (create.Labels is not null && oldImage.Labels is { Count: > 0 })
        {
            create.Labels = create.Labels
                .Where(label => !(oldImage.Labels.TryGetValue(label.Key, out var imageValue) && imageValue == label.Value))
                .ToDictionary(label => label.Key, label => label.Value);
        }

        if (create.Healthcheck is { } healthcheck && oldImage.Healthcheck is { } imageHealthcheck)
            create.Healthcheck = RemoveInherited(healthcheck, imageHealthcheck);
    }

    // Docker fills each unset healthcheck field from the image separately, so a partial override keeps only its own fields
    private static HealthcheckConfig? RemoveInherited(HealthcheckConfig healthcheck, HealthcheckConfig imageHealthcheck)
    {
        var result = new HealthcheckConfig
        {
            Test = SameList(healthcheck.Test, imageHealthcheck.Test) ? null : healthcheck.Test,
            Interval = healthcheck.Interval == imageHealthcheck.Interval ? null : healthcheck.Interval,
            Timeout = healthcheck.Timeout == imageHealthcheck.Timeout ? null : healthcheck.Timeout,
            StartPeriod = healthcheck.StartPeriod == imageHealthcheck.StartPeriod ? null : healthcheck.StartPeriod,
            StartInterval = healthcheck.StartInterval == imageHealthcheck.StartInterval ? null : healthcheck.StartInterval,
            Retries = healthcheck.Retries == imageHealthcheck.Retries ? null : healthcheck.Retries
        };

        var nothingOverridden = result.Test is null && result.Interval is null && result.Timeout is null
                                && result.StartPeriod is null && result.StartInterval is null && result.Retries is null;

        return nothingOverridden ? null : result;
    }

    private static bool SameList(IList<string>? a, IList<string>? b) => (a ?? []).SequenceEqual(b ?? []);

    private static bool SameText(string? a, string? b) => (a ?? string.Empty) == (b ?? string.Empty);
}
