using MobySync.Helpers;

namespace MobySync.Services;

public class UpdateService(UpdateCoordinator updateCoordinator, ILogger<UpdateService> logger) : BackgroundService
{
    public const int DefaultUpdateHour = 23;
    public const int DefaultUpdateMinute = 30;

    private int _updateHour = DefaultUpdateHour;
    private int _updateMinute = DefaultUpdateMinute;

    public static (int Hour, int Minute) ParseScheduleTime(string? rawHour, string? rawMinute, ILogger? logger = null)
    {
        int hour;
        if (int.TryParse(rawHour, out var hourParsed) && hourParsed is >= 0 and <= 23)
        {
            hour = hourParsed;
        }
        else
        {
            hour = DefaultUpdateHour;
            logger?.LogInformation("UPDATE_HOUR variable is missing or invalid (must be 0-23). Defaulting to {Hour}", hour);
        }

        int minute;
        if (int.TryParse(rawMinute, out var minuteParsed) && minuteParsed is >= 0 and <= 59)
        {
            minute = minuteParsed;
        }
        else
        {
            minute = DefaultUpdateMinute;
            logger?.LogInformation("UPDATE_MINUTE variable is missing or invalid (must be 0-59). Defaulting to {Minute}", minute);
        }

        return (hour, minute);
    }

    public static (DateTime ScheduledUtc, DateTime ScheduledLocal) CalculateNextRun(
        DateTime utcNow,
        int updateHour,
        int updateMinute,
        TimeZoneInfo timezone,
        ILogger? logger = null)
    {
        var nowInTz = TimeZoneInfo.ConvertTimeFromUtc(utcNow, timezone);
        var targetDate = nowInTz.Date;

        var candidate = ResolveCandidate(targetDate);
        if (candidate.Utc <= utcNow)
        {
            candidate = ResolveCandidate(targetDate.AddDays(1));
        }

        if (candidate.WasAdjusted)
        {
            logger?.LogWarning(
                "Scheduled time {Original:yyyy-MM-dd HH:mm} falls within a DST transition gap in {Timezone}; adjusted to {Adjusted:yyyy-MM-dd HH:mm}",
                candidate.Original, timezone.Id, candidate.Local);
        }

        return (candidate.Utc, candidate.Local);

        (DateTime Utc, DateTime Local, DateTime Original, bool WasAdjusted) ResolveCandidate(DateTime date)
        {
            var original = new DateTime(date.Year, date.Month, date.Day, updateHour, updateMinute, 0, DateTimeKind.Unspecified);
            var local = original;
            var wasAdjusted = false;

            if (timezone.IsInvalidTime(local))
            {
                wasAdjusted = true;
                for (var i = 0; i < 180 && timezone.IsInvalidTime(local); i++)
                {
                    local = local.AddMinutes(1);
                }
            }

            var utc = TimeZoneInfo.ConvertTimeToUtc(local, timezone);
            return (utc, local, original, wasAdjusted);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        (_updateHour, _updateMinute) = ParseScheduleTime(
            Environment.GetEnvironmentVariable("UPDATE_HOUR"),
            Environment.GetEnvironmentVariable("UPDATE_MINUTE"),
            logger);

        var timezone = TimeZoneInfo.Local;
        var tzId = Environment.GetEnvironmentVariable("TZ");

        if (!string.IsNullOrWhiteSpace(tzId))
        {
            try
            {
                timezone = TimeZoneInfo.FindSystemTimeZoneById(tzId);
                logger.LogInformation("Timezone set to {Timezone}", timezone.Id);
            }
            catch (TimeZoneNotFoundException)
            {
                logger.LogWarning("Timezone '{TZ}' was not recognized. Defaulting to container local time ({Local})", tzId, TimeZoneInfo.Local.Id);
            }
        }
        else
        {
            logger.LogWarning("TZ is not set. Defaulting to container local time ({Local})", TimeZoneInfo.Local.Id);
        }

        var nowInTz = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, timezone);
        logger.LogInformation("Current time: {Time:yyyy-MM-dd HH:mm:ss} ({Timezone})", nowInTz, timezone.Id);
        logger.LogInformation("Daily updates scheduled at {Hour:D2}:{Minute:D2} ({Timezone})", _updateHour, _updateMinute, timezone.Id);

        await updateCoordinator.SendStartupNotifications();

        while (!cancellationToken.IsCancellationRequested)
        {
            var (scheduledUtc, scheduledInTz) = CalculateNextRun(DateTime.UtcNow, _updateHour, _updateMinute, timezone, logger);

            logger.LogInformation("Next update at {ScheduledTime:yyyy-MM-dd HH:mm} ({Timezone})", scheduledInTz, timezone.Id);
            updateCoordinator.SetNextScheduledRun(scheduledUtc, timezone.Id);

            var delay = scheduledUtc - DateTime.UtcNow;

            if (delay < TimeSpan.Zero)
                delay = TimeSpan.Zero;

            await Task.Delay(delay, cancellationToken);

            await updateCoordinator.ExecuteScheduledUpdate();
        }
    }
}
