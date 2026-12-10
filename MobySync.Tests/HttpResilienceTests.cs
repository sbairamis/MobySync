using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Docker.DotNet.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MobySync.Extensions;
using MobySync.Helpers;
using MobySync.Models;

namespace MobySync.Tests;

/// <summary>
/// End-to-end tests exercising the real Microsoft.Extensions.Http.Resilience pipeline configured by
/// <see cref="HttpResilienceExtensions.AddMobySyncHttpClients"/> against RegistryHelper and notification helpers.
/// </summary>
[Collection("SequentialEnvTests")]
public class HttpResilienceTests
{
    private const string Digest = "sha256:9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08";

    private sealed class AsyncResponderHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Url, AuthenticationHeaderValue? Authorization)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.Method, request.RequestUri!.ToString(), request.Headers.Authorization));
            return await respond(request, cancellationToken);
        }
    }

    private sealed class RecordingTimeProvider : TimeProvider
    {
        public ConcurrentQueue<TimeSpan> TimerDueTimes { get; } = new();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            TimerDueTimes.Enqueue(dueTime);
            return System.CreateTimer(callback, state, dueTime, period);
        }
    }

    private static ServiceProvider BuildProvider(
        HttpMessageHandler handler,
        HttpResilienceSettings? settings = null,
        TimeProvider? timeProvider = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();

        if (timeProvider is not null)
            services.AddSingleton(timeProvider);

        services.AddMobySyncHttpClients(settings ?? FastSettings());
        services.AddHttpClient(Options.DefaultName).ConfigurePrimaryHttpMessageHandler(() => handler);
        services.AddHttpClient(RegistryHelper.InsecureClientName).ConfigurePrimaryHttpMessageHandler(() => handler);

        return services.BuildServiceProvider();
    }

    private static HttpResilienceSettings FastSettings() => new()
    {
        MaxRetryAttempts = 3,
        BaseDelay = TimeSpan.Zero,
        MaxDelay = TimeSpan.FromSeconds(5),
        UseJitter = false,
        AttemptTimeout = TimeSpan.FromSeconds(5),
        TotalTimeout = TimeSpan.FromSeconds(30)
    };

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage ManifestResponse(string digest = Digest)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK);
        response.Headers.TryAddWithoutValidation("Docker-Content-Digest", digest);
        return response;
    }

    [Fact]
    public async Task GetManifestDigest_RetriesTransientErrorsAndSucceeds()
    {
        var tokenAttempts = 0;
        var manifestAttempts = 0;

        var handler = new AsyncResponderHandler((req, _) =>
        {
            var url = req.RequestUri!.ToString();

            if (url.StartsWith("https://auth.docker.io/token", StringComparison.Ordinal))
            {
                tokenAttempts++;
                if (tokenAttempts == 1)
                    throw new HttpRequestException("Transient connection reset");

                return Task.FromResult(JsonResponse("""{"token":"hub-token"}"""));
            }

            if (url == "https://registry-1.docker.io/v2/library/nginx/manifests/latest")
            {
                manifestAttempts++;
                return Task.FromResult(manifestAttempts switch
                {
                    1 => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
                    2 => new HttpResponseMessage(HttpStatusCode.BadGateway),
                    _ => ManifestResponse()
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        await using var provider = BuildProvider(handler);
        var helper = new RegistryHelper(NullLogger<RegistryHelper>.Instance, provider.GetRequiredService<IHttpClientFactory>());

        var digest = await helper.GetManifestDigest("nginx", "latest", new AuthConfig());

        Assert.Equal(Digest, digest);
        Assert.Equal(2, tokenAttempts);
        Assert.Equal(3, manifestAttempts);
        Assert.Equal(5, handler.Requests.Count);
    }

    [Fact]
    public async Task GetManifestDigest_429WithRetryAfter_HonorsRetryAfterHeaderAndSucceeds()
    {
        var manifestAttempts = 0;
        var timeProvider = new RecordingTimeProvider();

        var handler = new AsyncResponderHandler((req, _) =>
        {
            var url = req.RequestUri!.ToString();

            if (url.StartsWith("https://auth.docker.io/token", StringComparison.Ordinal))
                return Task.FromResult(JsonResponse("""{"token":"hub-token"}"""));

            if (url == "https://registry-1.docker.io/v2/library/alpine/manifests/latest")
            {
                manifestAttempts++;
                if (manifestAttempts == 1)
                {
                    var tooMany = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                    tooMany.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(1));
                    return Task.FromResult(tooMany);
                }

                return Task.FromResult(ManifestResponse());
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        await using var provider = BuildProvider(handler, FastSettings(), timeProvider);
        var helper = new RegistryHelper(NullLogger<RegistryHelper>.Instance, provider.GetRequiredService<IHttpClientFactory>());

        var digest = await helper.GetManifestDigest("alpine", "latest", new AuthConfig());

        Assert.Equal(Digest, digest);
        Assert.Equal(2, manifestAttempts);
        Assert.Contains(TimeSpan.FromSeconds(1), timeProvider.TimerDueTimes);
    }

    [Fact]
    public async Task GetManifestDigest_NonTransientStatuses_AreNotRetried()
    {
        var v2Calls = 0;
        var headCalls = 0;
        var getCalls = 0;
        var missingHeadCalls = 0;

        var handler = new AsyncResponderHandler((req, _) =>
        {
            var url = req.RequestUri!.ToString();

            if (url == "https://registry.example.com/v2/")
            {
                v2Calls++;
                var challenge = new HttpResponseMessage(HttpStatusCode.Unauthorized);
                challenge.Headers.WwwAuthenticate.Add(
                    new AuthenticationHeaderValue("Bearer", "realm=\"https://registry.example.com/token\",service=\"registry.example.com\""));
                return Task.FromResult(challenge);
            }

            if (url.StartsWith("https://registry.example.com/token", StringComparison.Ordinal))
                return Task.FromResult(JsonResponse("""{"token":"tok"}"""));

            if (url == "https://registry.example.com/v2/team/fallback/manifests/latest")
            {
                if (req.Method == HttpMethod.Head)
                {
                    headCalls++;
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotImplemented));
                }

                if (req.Method == HttpMethod.Get)
                {
                    getCalls++;
                    return Task.FromResult(ManifestResponse());
                }
            }

            if (url == "https://registry.example.com/v2/team/missing/manifests/latest")
            {
                missingHeadCalls++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        await using var provider = BuildProvider(handler);
        var helper = new RegistryHelper(NullLogger<RegistryHelper>.Instance, provider.GetRequiredService<IHttpClientFactory>());

        var digest = await helper.GetManifestDigest("registry.example.com/team/fallback", "latest", new AuthConfig());
        Assert.Equal(Digest, digest);
        Assert.Equal(1, v2Calls);
        Assert.Equal(1, headCalls);
        Assert.Equal(1, getCalls);

        var notFoundEx = await Assert.ThrowsAsync<HttpRequestException>(() =>
            helper.GetManifestDigest("registry.example.com/team/missing", "latest", new AuthConfig()));
        Assert.Equal(HttpStatusCode.NotFound, notFoundEx.StatusCode);
        Assert.Equal(1, missingHeadCalls);
    }

    [Fact]
    public async Task GetManifestDigest_Persistent503WithCredentials_DoesNotFallBackToAnonymous()
    {
        var tokenCalls = 0;
        var manifestCalls = 0;

        var handler = new AsyncResponderHandler((req, _) =>
        {
            var url = req.RequestUri!.ToString();

            if (url.StartsWith("https://auth.docker.io/token", StringComparison.Ordinal))
            {
                tokenCalls++;
                return Task.FromResult(JsonResponse("""{"token":"cred-token"}"""));
            }

            if (url == "https://registry-1.docker.io/v2/private/app/manifests/latest")
            {
                manifestCalls++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        await using var provider = BuildProvider(handler);
        var helper = new RegistryHelper(NullLogger<RegistryHelper>.Instance, provider.GetRequiredService<IHttpClientFactory>());

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            helper.GetManifestDigest("private/app", "latest", new AuthConfig { Username = "user", Password = "secret" }));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, ex.StatusCode);
        Assert.Equal(1, tokenCalls);
        Assert.Equal(4, manifestCalls); // 1 initial + 3 retries, zero anonymous fallback retries
        Assert.All(handler.Requests.Where(r => r.Url.StartsWith("https://auth.docker.io/token", StringComparison.Ordinal)),
            r => Assert.Equal("Basic", r.Authorization?.Scheme));
    }

    [Fact]
    public async Task GetManifestDigest_InsecurePlainHttpRegistry_SkipsHttpsRetryThenRetriesHttpTransient()
    {
        var httpsProbeCalls = 0;
        var httpProbeCalls = 0;

        var handler = new AsyncResponderHandler((req, _) =>
        {
            var url = req.RequestUri!.ToString();

            if (url == "https://registry.lab:5000/v2/")
            {
                httpsProbeCalls++;
                throw new HttpRequestException("SSL handshake failed");
            }

            if (url == "http://registry.lab:5000/v2/")
            {
                httpProbeCalls++;
                return Task.FromResult(httpProbeCalls == 1
                    ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                    : new HttpResponseMessage(HttpStatusCode.OK));
            }

            if (url == "http://registry.lab:5000/v2/team/app/manifests/latest")
                return Task.FromResult(ManifestResponse());

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        await using var provider = BuildProvider(handler);
        var helper = new RegistryHelper(NullLogger<RegistryHelper>.Instance, provider.GetRequiredService<IHttpClientFactory>());

        var digest = await helper.GetManifestDigest("registry.lab:5000/team/app", "latest", new AuthConfig(), insecureRegistry: true);

        Assert.Equal(Digest, digest);
        Assert.Equal(1, httpsProbeCalls);
        Assert.Equal(2, httpProbeCalls);
    }

    [Fact]
    public async Task GetManifestDigest_AttemptTimeoutCancelsHungAttemptAndRetriesToSuccess()
    {
        var manifestAttempts = 0;
        var firstAttemptCanceled = false;

        var handler = new AsyncResponderHandler(async (req, ct) =>
        {
            var url = req.RequestUri!.ToString();

            if (url.StartsWith("https://auth.docker.io/token", StringComparison.Ordinal))
                return JsonResponse("""{"token":"hub-token"}""");

            if (url == "https://registry-1.docker.io/v2/library/busybox/manifests/latest")
            {
                manifestAttempts++;
                if (manifestAttempts == 1)
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(5), ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        firstAttemptCanceled = true;
                        throw;
                    }
                }

                return ManifestResponse();
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var settings = new HttpResilienceSettings
        {
            MaxRetryAttempts = 2,
            BaseDelay = TimeSpan.Zero,
            UseJitter = false,
            AttemptTimeout = TimeSpan.FromMilliseconds(60),
            TotalTimeout = TimeSpan.FromSeconds(5)
        };

        await using var provider = BuildProvider(handler, settings);
        var helper = new RegistryHelper(NullLogger<RegistryHelper>.Instance, provider.GetRequiredService<IHttpClientFactory>());

        var digest = await helper.GetManifestDigest("busybox", "latest", new AuthConfig());

        Assert.Equal(Digest, digest);
        Assert.True(firstAttemptCanceled);
        Assert.Equal(2, manifestAttempts);
    }

    [Fact]
    public async Task Webhooks_RetryTransientFailuresAndReplayFullJsonPayloadIntact()
    {
        var prevDiscord = Environment.GetEnvironmentVariable("DISCORD_WEBHOOK_URL");
        var prevWebhook = Environment.GetEnvironmentVariable("WEBHOOK_URL");

        try
        {
            // Discord webhook
            Environment.SetEnvironmentVariable("DISCORD_WEBHOOK_URL", "https://discord.example/api/webhooks/123/secret");
            var discordBodies = new List<string>();

            var discordHandler = new AsyncResponderHandler(async (req, ct) =>
            {
                var body = req.Content is null ? string.Empty : await req.Content.ReadAsStringAsync(ct);
                discordBodies.Add(body);

                return discordBodies.Count switch
                {
                    1 => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
                    2 => throw new HttpRequestException("Connection reset by peer"),
                    _ => new HttpResponseMessage(HttpStatusCode.NoContent)
                };
            });

            await using (var discordProvider = BuildProvider(discordHandler))
            {
                var discord = new DiscordNotificationHelper(
                    NullLogger<DiscordNotificationHelper>.Instance,
                    discordProvider.GetRequiredService<IHttpClientFactory>());

                var summary = new UpdateSummary { TotalDuration = TimeSpan.FromSeconds(5) };
                summary.UpToDate.Add("nginx");
                await discord.SendSummary(summary);
            }

            Assert.Equal(3, discordBodies.Count);
            Assert.All(discordBodies, body =>
            {
                Assert.False(string.IsNullOrWhiteSpace(body));
                using var doc = JsonDocument.Parse(body);
                Assert.Equal("MobySync", doc.RootElement.GetProperty("username").GetString());
            });
            Assert.Equal(discordBodies[0], discordBodies[1]);
            Assert.Equal(discordBodies[0], discordBodies[2]);

            // Generic webhook
            Environment.SetEnvironmentVariable("WEBHOOK_URL", "https://webhook.example/notify");
            var webhookBodies = new List<string>();

            var webhookHandler = new AsyncResponderHandler(async (req, ct) =>
            {
                var body = req.Content is null ? string.Empty : await req.Content.ReadAsStringAsync(ct);
                webhookBodies.Add(body);

                return webhookBodies.Count switch
                {
                    1 => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
                    2 => throw new HttpRequestException("Temporary socket error"),
                    _ => new HttpResponseMessage(HttpStatusCode.OK)
                };
            });

            await using (var webhookProvider = BuildProvider(webhookHandler))
            {
                var webhook = new GenericWebhookNotificationHelper(
                    NullLogger<GenericWebhookNotificationHelper>.Instance,
                    webhookProvider.GetRequiredService<IHttpClientFactory>());

                var summary = new UpdateSummary { TotalDuration = TimeSpan.FromSeconds(5) };
                summary.UpToDate.Add("redis");
                await webhook.SendSummary(summary);
            }

            Assert.Equal(3, webhookBodies.Count);
            Assert.All(webhookBodies, body =>
            {
                Assert.False(string.IsNullOrWhiteSpace(body));
                using var doc = JsonDocument.Parse(body);
                Assert.Equal("update_cycle", doc.RootElement.GetProperty("event").GetString());
            });
            Assert.Equal(webhookBodies[0], webhookBodies[1]);
            Assert.Equal(webhookBodies[0], webhookBodies[2]);
        }
        finally
        {
            Environment.SetEnvironmentVariable("DISCORD_WEBHOOK_URL", prevDiscord);
            Environment.SetEnvironmentVariable("WEBHOOK_URL", prevWebhook);
        }
    }

    [Fact]
    public async Task GetManifestDigest_InsecurePlainHttpRegistry_HungHttpsFallsBackImmediatelyToHttp()
    {
        var httpsProbeCalls = 0;
        var httpProbeCalls = 0;

        var handler = new AsyncResponderHandler(async (req, ct) =>
        {
            var url = req.RequestUri!.ToString();

            if (url == "https://registry.lab:5000/v2/")
            {
                httpsProbeCalls++;
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }

            if (url == "http://registry.lab:5000/v2/")
            {
                httpProbeCalls++;
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            if (url == "http://registry.lab:5000/v2/team/app/manifests/latest")
                return ManifestResponse();

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var settings = new HttpResilienceSettings
        {
            MaxRetryAttempts = 3,
            BaseDelay = TimeSpan.Zero,
            UseJitter = false,
            AttemptTimeout = TimeSpan.FromMilliseconds(60),
            TotalTimeout = TimeSpan.FromSeconds(5)
        };

        await using var provider = BuildProvider(handler, settings);
        var helper = new RegistryHelper(NullLogger<RegistryHelper>.Instance, provider.GetRequiredService<IHttpClientFactory>());

        var digest = await helper.GetManifestDigest("registry.lab:5000/team/app", "latest", new AuthConfig(), insecureRegistry: true);

        Assert.Equal(Digest, digest);
        Assert.Equal(1, httpsProbeCalls);
        Assert.Equal(1, httpProbeCalls);
    }

    [Fact]
    public async Task GetManifestDigest_RepeatedFailuresOnOneRegistry_DoNotTripSharedCircuitBreakerForOthers()
    {
        var deadCalls = 0;
        var ghcrCalls = 0;

        var handler = new AsyncResponderHandler((req, _) =>
        {
            var url = req.RequestUri!.ToString();

            if (req.RequestUri.Authority == "dead.registry.lab:5000")
            {
                deadCalls++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }

            if (url == "https://ghcr.io/v2/")
            {
                ghcrCalls++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }

            if (url == "https://ghcr.io/v2/org/app/manifests/latest")
                return Task.FromResult(ManifestResponse());

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        await using var provider = BuildProvider(handler);
        var helper = new RegistryHelper(NullLogger<RegistryHelper>.Instance, provider.GetRequiredService<IHttpClientFactory>());

        for (var i = 0; i < 6; i++)
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                helper.GetManifestDigest("dead.registry.lab:5000/team/app", "latest", new AuthConfig()));
            Assert.Contains("503", ex.Message);
        }

        Assert.Equal(24, deadCalls); // 6 checks * (1 initial + 3 retries)
        var digest = await helper.GetManifestDigest("ghcr.io/org/app", "latest", new AuthConfig());
        Assert.Equal(Digest, digest);
        Assert.Equal(1, ghcrCalls);
    }
}
