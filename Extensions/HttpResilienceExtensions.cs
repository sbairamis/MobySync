using System.Net;
using Microsoft.Extensions.Http.Resilience;
using MobySync.Helpers;
using Polly;
using Polly.Timeout;

namespace MobySync.Extensions;

/// <summary>
/// Timing and retry configuration for MobySync's outbound HTTP resilience pipeline.
/// </summary>
public sealed class HttpResilienceSettings
{
    public int MaxRetryAttempts { get; set; } = 3;
    public TimeSpan BaseDelay { get; set; } = TimeSpan.FromSeconds(1);
    public TimeSpan MaxDelay { get; set; } = TimeSpan.FromSeconds(15);
    public bool UseJitter { get; set; } = true;
    public TimeSpan AttemptTimeout { get; set; } = TimeSpan.FromSeconds(15);
    public TimeSpan TotalTimeout { get; set; } = TimeSpan.FromSeconds(60);
}

/// <summary>
/// Configures outbound HTTP clients for registry checks and webhook notifications with retries and timeouts.
/// </summary>
public static class HttpResilienceExtensions
{
    /// <summary>
    /// Marks a speculative request so connection-level failures and single-attempt timeouts are not retried,
    /// allowing an immediate fallback (e.g., probing HTTPS before falling back to plain HTTP for insecure registries).
    /// </summary>
    public static readonly HttpRequestOptionsKey<bool> SkipConnectionRetryKey = new("MobySync.SkipConnectionRetry");

    /// <summary>
    /// Registers default HTTP resilience (total timeout, exponential retry with jitter and Retry-After support,
    /// and per-attempt timeout) plus the insecure-registry client handler.
    /// </summary>
    public static IServiceCollection AddMobySyncHttpClients(this IServiceCollection services, HttpResilienceSettings? settings = null)
    {
        var effective = settings ?? new HttpResilienceSettings();

        services.ConfigureHttpClientDefaults(http =>
        {
            // Let the resilience pipeline's TotalTimeout and AttemptTimeout govern request lifetimes instead of HttpClient's 100s default
            http.ConfigureHttpClient(client => client.Timeout = Timeout.InfiniteTimeSpan);

            // TotalTimeout (outer) -> Retry (middle) -> AttemptTimeout (inner).
            // No circuit breaker: clients are shared across unrelated registry hosts, so one offline registry must not trip others.
            http.AddResilienceHandler("mobysync-http", (pipelineBuilder, context) =>
            {
                if (context.ServiceProvider.GetService<TimeProvider>() is { } timeProvider)
                    pipelineBuilder.TimeProvider = timeProvider;

                pipelineBuilder.AddTimeout(new HttpTimeoutStrategyOptions
                {
                    Name = "TotalTimeout",
                    Timeout = effective.TotalTimeout
                });

                if (effective.MaxRetryAttempts > 0)
                {
                    pipelineBuilder.AddRetry(new HttpRetryStrategyOptions
                    {
                        Name = "TransientRetry",
                        MaxRetryAttempts = effective.MaxRetryAttempts,
                        BackoffType = DelayBackoffType.Exponential,
                        Delay = effective.BaseDelay,
                        MaxDelay = effective.MaxDelay,
                        UseJitter = effective.UseJitter,
                        ShouldRetryAfterHeader = true,
                        ShouldHandle = args => ValueTask.FromResult(
                            ShouldRetry(args.Outcome, args.Context.GetRequestMessage(), args.Context.CancellationToken))
                    });
                }

                pipelineBuilder.AddTimeout(new HttpTimeoutStrategyOptions
                {
                    Name = "AttemptTimeout",
                    Timeout = effective.AttemptTimeout
                });
            });
        });

        // Only for registries the Docker daemon is configured to treat as insecure: Docker contacts those over HTTPS
        // without checking the certificate, then over plain HTTP, and MobySync's registry checks do the same
        services.AddHttpClient(RegistryHelper.InsecureClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true }
            });

        return services;
    }

    private static bool ShouldRetry(Outcome<HttpResponseMessage> outcome, HttpRequestMessage? request, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return false;

        // RegistryHelper falls back immediately from HEAD to GET when a registry answers 501 Not Implemented
        if (outcome.Result?.StatusCode == HttpStatusCode.NotImplemented)
            return false;

        if (!HttpClientResiliencePredicates.IsTransient(outcome))
            return false;

        // Speculative HTTPS probe on an insecure registry: fall back to plain HTTP immediately on TLS/socket failure or hung handshake,
        // while still retrying transient HTTP responses (5xx/429) once HTTPS is actually speaking HTTP
        if (request is not null
            && request.Options.TryGetValue(SkipConnectionRetryKey, out var skip)
            && skip
            && outcome.Exception is HttpRequestException { StatusCode: null } or TimeoutRejectedException)
        {
            return false;
        }

        return true;
    }
}
