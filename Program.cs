using MobySync.Extensions;
using MobySync.Filters;
using MobySync.Helpers;
using MobySync.Interfaces;
using MobySync.Services;

var builder = WebApplication.CreateBuilder(args);

// Register Services
builder.Services.AddSingleton<DockerHelper>();
builder.Services.AddSingleton<UpdateCoordinator>();
builder.Services.AddSingleton<CredentialsHelper>();
builder.Services.AddSingleton<RegistryHelper>();
builder.Services.AddSingleton<INotificationHelper, DiscordNotificationHelper>();
builder.Services.AddSingleton<INotificationHelper, GenericWebhookNotificationHelper>();

var selfUpdateTargetId = Environment.GetEnvironmentVariable("MOBYSYNC_SELF_UPDATE_TARGET");

if (string.IsNullOrWhiteSpace(selfUpdateTargetId))
{
    builder.Services.AddHostedService<UpdateService>();
}

builder.Services.AddHttpClient();

// Only for registries the Docker daemon is configured to treat as insecure: Docker contacts those over HTTPS
// without checking the certificate, then over plain HTTP, and MobySync's registry checks do the same
builder.Services.AddHttpClient(RegistryHelper.InsecureClientName)
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true }
    });

builder.Logging.ClearProviders();
builder.Logging.AddSystemdConsole(options =>
{
    options.IncludeScopes = false;
    options.TimestampFormat = "yyyy-MM-dd HH:mm:ss";
});

var app = builder.Build();

if (!string.IsNullOrWhiteSpace(selfUpdateTargetId))
{
    var targetImage = Environment.GetEnvironmentVariable("MOBYSYNC_SELF_TARGET_IMAGE");
    var coordinator = app.Services.GetRequiredService<UpdateCoordinator>();
    await coordinator.ExecuteSelfUpdate(selfUpdateTargetId, targetImage);
    return;
}

if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("API_KEY")))
{
    app.Logger.LogCritical("API_KEY environment variable is not set, exiting...");
    
    Environment.Exit(1);
}

app.MapGet("/health", () => Results.Ok(new { status = "healthy" }));

app.MapGroup("/api")
   .AddEndpointFilter<ApiKeyFilter>()
   .MapUpdaterEndpoints();

app.Run();
