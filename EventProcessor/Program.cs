using System.Text.Json.Nodes;
using DotNetEnv;
using LoanEventProcessor;
using LoanEventProcessor.Authentication;
using LoanEventProcessor.Persistence;
using LoanEventProcessor.Processing;
using LoanEventProcessor.Publisher;
using LoanEventProcessor.Subscriber;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

// Composition root. Deliberately top-level statements with a plain
// ServiceCollection - no Startup.cs, no Host.CreateApplicationBuilder, no
// BackgroundService/IHostedService. This is a single-purpose, always-on
// process; Console.CancelKeyPress + CancellationTokenSource own shutdown.

Env.Load();
var config = Config.FromEnvironment();

var replayStorePath = Path.GetFullPath(config.ReplayStorePath);
var replayStore = new ReplayStore(replayStorePath);

var services = new ServiceCollection();
services.AddSingleton(typeof(ILogger<>), typeof(SimpleConsoleLogger<>));
services.AddSingleton(config);
services.AddSingleton(replayStore);
services.AddSingleton<HttpClient>();
services.AddSingleton<PublishClient>();
services.AddSingleton<LoanEventMapper>();
services.AddSingleton<LoanEventValidator>();
services.AddSingleton<EligibilityEngine>();
services.AddSingleton<LoanEventPipeline>();

var provider = services.BuildServiceProvider();

var logger = provider.GetRequiredService<ILogger<Program>>();
var publishClient = provider.GetRequiredService<PublishClient>();
var pipeline = provider.GetRequiredService<LoanEventPipeline>();

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    logger.LogInformation("[init] Cancellation requested, shutting down...");
    cts.Cancel();
};

// ISalesforceAuthClient is never registered in the container - it needs a
// dedicated HttpClient instance rather than the shared singleton one used by
// PublishClient.
var authHttpClient = new HttpClient();
ISalesforceAuthClient authClient = new JwtBearerAuthClient(authHttpClient, config);
var session = await authClient.LoginAsync(cts.Token);

logger.LogInformation(
    "[init] Authenticated against {InstanceUrl} as {Username}", session.InstanceUrl, config.Username);

// CometDClient mixes DI singletons (ILogger<CometDClient>) with values only
// known at runtime after login (instanceUrl, accessToken). Rather than
// registering a factory delegate, use ActivatorUtilities.CreateInstance.
static IEventSubscriber CreateEventSubscriber(
    IServiceProvider provider,
    HttpClient httpClient,
    string instanceUrl,
    string accessToken,
    string apiVersion)
{
    return ActivatorUtilities.CreateInstance<CometDClient>(
        provider, httpClient, instanceUrl, accessToken, apiVersion);
}

// A separate HttpClient from the DI singleton: CometD's /meta/connect
// long-polls and must not be subject to a default request timeout.
var cometdHttpClient = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
var subscriber = CreateEventSubscriber(
    provider, cometdHttpClient, session.InstanceUrl, session.AccessToken, config.ApiVersion);

await subscriber.InitializeAsync(cts.Token);

var startReplayId = replayStore.Get();
await subscriber.SubscribeAsync(config.IncomingEventChannel, startReplayId, cts.Token);

logger.LogInformation(
    "[init] Subscribed to {Channel} starting at replayId={ReplayId}", config.IncomingEventChannel, startReplayId);

async Task OnEvent(JsonObject message)
{
    // Per-event isolation: one bad event must not crash the subscription loop
    // or block subsequent messages. replayStore.Set is the last statement in
    // this try block - a failure anywhere upstream (including publish
    // failures) means the checkpoint is not advanced, so Salesforce will
    // redeliver the event after a restart. This is the at-least-once
    // redelivery guarantee; do not reorder Set(replayId) ahead of Publish.
    try
    {
        var (loanEvent, result) = pipeline.Process(message);

        await publishClient.PublishResultAsync(
            session.InstanceUrl, session.AccessToken, loanEvent, result, cts.Token);

        replayStore.Set(loanEvent.ReplayId);
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "[error] Failed to process event");
    }
}

// getReplayId is passed as a Func<long>, not a captured value, so every
// resubscribe call after a reconnect reads the current checkpoint rather
// than a stale snapshot from when the loop started.
await subscriber.ConnectLoopAsync(config.IncomingEventChannel, replayStore.Get, OnEvent, cts.Token);
