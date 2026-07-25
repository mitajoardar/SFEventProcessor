using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace LoanEventProcessor.Subscriber;

/// <summary>
/// From-scratch Bayeux protocol client talking directly to
/// <c>{instanceUrl}/cometd/{apiVersion}</c> with <see cref="HttpClient"/> and
/// <see cref="System.Text.Json.Nodes"/> - no CometD/Salesforce NuGet package
/// is used. This is a deliberate zero-third-party-dependency choice: fewer
/// unknowns to trust, and nothing to go stale or get abandoned upstream.
/// </summary>
internal sealed class CometDClient : IEventSubscriber
{
    private readonly HttpClient _httpClient;
    private readonly string _instanceUrl;
    private readonly string _apiVersion;
    private readonly ILogger<CometDClient> _logger;

    private string _accessToken;
    private string? _clientId;
    private long _messageId;

    public CometDClient(
        HttpClient httpClient,
        string instanceUrl,
        string accessToken,
        string apiVersion,
        ILogger<CometDClient> logger)
    {
        _httpClient = httpClient;
        _instanceUrl = instanceUrl.TrimEnd('/');
        _accessToken = accessToken;
        _apiVersion = apiVersion;
        _logger = logger;
    }

    private string CometDUrl => $"{_instanceUrl}/cometd/{_apiVersion}";

    /// <summary>Swaps the access token after a manual re-authentication. Call after re-authenticating.</summary>
    public void UpdateAccessToken(string accessToken) => _accessToken = accessToken;

    public async Task InitializeAsync(CancellationToken ct) => await HandshakeAsync(ct);

    private async Task HandshakeAsync(CancellationToken ct)
    {
        var request = new JsonObject
        {
            ["channel"] = "/meta/handshake",
            ["version"] = "1.0",
            ["minimumVersion"] = "1.0",
            ["supportedConnectionTypes"] = new JsonArray("long-polling"),
            ["id"] = NextMessageId()
        };

        var response = await PostAsync(new JsonArray(request), ct);
        var message = response[0]!.AsObject();

        if (message["successful"]?.GetValue<bool>() != true)
        {
            throw new InvalidOperationException($"[stream] Handshake failed: {message}");
        }

        _clientId = message["clientId"]!.GetValue<string>();
        _logger.LogInformation("[stream] Handshake succeeded, clientId={ClientId}", _clientId);
    }

    public async Task SubscribeAsync(string channel, long replayId, CancellationToken ct)
    {
        var request = new JsonObject
        {
            ["channel"] = "/meta/subscribe",
            ["clientId"] = _clientId,
            ["subscription"] = channel,
            ["id"] = NextMessageId(),
            ["ext"] = new JsonObject
            {
                ["replay"] = new JsonObject { [channel] = replayId }
            }
        };

        var response = await PostAsync(new JsonArray(request), ct);
        var message = response[0]!.AsObject();

        if (message["successful"]?.GetValue<bool>() != true)
        {
            throw new InvalidOperationException($"[stream] Subscribe failed: {message}");
        }

        _logger.LogInformation("[stream] Subscribed to {Channel} at replayId={ReplayId}", channel, replayId);
    }

    public async Task ConnectLoopAsync(
        string channel,
        Func<long> getReplayId,
        Func<JsonObject, Task> onEvent,
        CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var request = new JsonObject
                {
                    ["channel"] = "/meta/connect",
                    ["clientId"] = _clientId,
                    ["connectionType"] = "long-polling",
                    ["id"] = NextMessageId()
                };

                var response = await PostAsync(new JsonArray(request), ct);

                foreach (var node in response)
                {
                    var message = node!.AsObject();
                    var messageChannel = message["channel"]?.GetValue<string>();

                    if (messageChannel == "/meta/connect")
                    {
                        if (message["successful"]?.GetValue<bool>() != true)
                        {
                            _logger.LogWarning(
                                "[stream] /meta/connect unsuccessful, re-handshaking: {Message}", message);
                            await HandshakeAsync(ct);
                            await SubscribeAsync(channel, getReplayId(), ct);
                        }

                        continue;
                    }

                    if (messageChannel == channel && message["data"] is JsonObject)
                    {
                        await onEvent(message);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Clean shutdown - our own cancellation token was triggered.
                break;
            }
            catch (OperationCanceledException ex)
            {
                // Not our token (e.g. an HttpClient timeout) - retry /meta/connect on the same session.
                _logger.LogWarning(ex, "[stream] Connect timed out, retrying");
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                continue;
            }
            catch (HttpRequestException ex)
            {
                // Transport failure - the session itself may no longer be valid, re-establish it.
                _logger.LogWarning(ex, "[stream] Transport failure, re-handshaking after delay");
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                await HandshakeAsync(ct);
                await SubscribeAsync(channel, getReplayId(), ct);
                continue;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[stream] Unexpected error in connect loop");
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                continue;
            }
        }
    }

    private async Task<JsonArray> PostAsync(JsonArray messages, CancellationToken ct)
    {
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, CometDUrl)
        {
            Content = new StringContent(messages.ToJsonString(), Encoding.UTF8, "application/json")
        };
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);

        using var httpResponse = await _httpClient.SendAsync(httpRequest, ct);
        var body = await httpResponse.Content.ReadAsStringAsync(ct);
        httpResponse.EnsureSuccessStatusCode();

        return JsonNode.Parse(body)!.AsArray();
    }

    private string NextMessageId() => Interlocked.Increment(ref _messageId).ToString();
}
