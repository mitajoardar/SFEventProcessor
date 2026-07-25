using System.Text.Json.Nodes;

namespace LoanEventProcessor.Subscriber;

/// <summary>
/// Transport-agnostic contract for subscribing to a Salesforce event stream
/// and delivering messages as <see cref="JsonObject"/>. <c>CometDClient</c>
/// is the only implementation today; the interface exists as a seam for a
/// future transport (e.g. the Salesforce Pub/Sub API over gRPC) without
/// reshaping <c>LoanEventPipeline</c> or <c>Program.cs</c>'s event-processing
/// closure. Any new implementation must normalize its wire format into the
/// same Bayeux-style <see cref="JsonObject"/> shape <c>CometDClient</c>
/// produces (<c>channel</c>, <c>data.event.replayId</c>, <c>data.payload</c>).
/// </summary>
internal interface IEventSubscriber
{
    Task InitializeAsync(CancellationToken ct);

    Task SubscribeAsync(string channel, long replayId, CancellationToken ct);

    Task ConnectLoopAsync(string channel, Func<long> getReplayId, Func<JsonObject, Task> onEvent, CancellationToken ct);

    /// <summary>Swaps the access token after a manual re-authentication. Call after re-authenticating.</summary>
    void UpdateAccessToken(string accessToken);
}
