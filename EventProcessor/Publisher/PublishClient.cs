using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LoanEventProcessor.Models;
using Microsoft.Extensions.Logging;

namespace LoanEventProcessor.Publisher;

/// <summary>
/// Translates a processed loan eligibility result into Salesforce's payload
/// shape and POSTs it to the outgoing Platform Event object, retrying on
/// failure. Does not decide whether to publish - that is the caller's job.
/// </summary>
internal sealed class PublishClient
{
    private const int MaxAttempts = 3;

    private readonly HttpClient _httpClient;
    private readonly Config _config;
    private readonly ILogger<PublishClient> _logger;

    public PublishClient(HttpClient httpClient, Config config, ILogger<PublishClient> logger)
    {
        _httpClient = httpClient;
        _config = config;
        _logger = logger;
    }

    public async Task PublishResultAsync(
        string instanceUrl,
        string accessToken,
        LoanEligibilityRequest loanEvent,
        ProcessingResult result,
        CancellationToken ct)
    {
        var responseEvent = new LoanEligibilityResponseEvent
        {
            ApplicationId = loanEvent.ApplicationId,
            AssessmentDate = DateTime.UtcNow,
            Eligibility = result.Eligibility,
            Reason = result.Reason,
            DebtToIncomeRatio = result.DebtToIncomePercentage,
            RiskCategory = result.RiskCategory,
            RecommendedLoanAmount = result.RecommendedLoanAmount
        };

        // The Salesforce field-name mapping only happens at this last moment
        // before serialization. Field API names are configured on Config
        // (see OUTGOING_FIELD_* in .env.example) rather than hardcoded, since
        // they are org-specific and cannot be inferred from the domain model.
        var payload = new Dictionary<string, object?>
        {
            [_config.OutgoingFieldApplicationId] = responseEvent.ApplicationId,
            [_config.OutgoingFieldAssessmentDate] = responseEvent.AssessmentDate,
            [_config.OutgoingFieldEligibilityStatus] = responseEvent.Eligibility,
            [_config.OutgoingFieldReason] = responseEvent.Reason,
            [_config.OutgoingFieldDebtToIncomeRatio] = responseEvent.DebtToIncomeRatio,
            [_config.OutgoingFieldRiskCategory] = responseEvent.RiskCategory,
            [_config.OutgoingFieldRecommendedLoanAmount] = responseEvent.RecommendedLoanAmount
        };

        var json = JsonSerializer.Serialize(payload);
        var url = $"{instanceUrl}/services/data/v{_config.ApiVersion}/sobjects/{_config.OutgoingEventObject}/";

        string? lastResponseBody = null;

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

            using var response = await _httpClient.SendAsync(request, ct);
            lastResponseBody = await response.Content.ReadAsStringAsync(ct);

            if (response.IsSuccessStatusCode)
            {
                _logger.LogInformation(
                    "[publish] Published result for ApplicationId={ApplicationId} on attempt {Attempt}",
                    responseEvent.ApplicationId, attempt);
                return;
            }

            _logger.LogWarning(
                "[publish] Attempt {Attempt}/{MaxAttempts} failed with status {StatusCode}: {Body}",
                attempt, MaxAttempts, response.StatusCode, lastResponseBody);

            if (attempt < MaxAttempts)
            {
                await Task.Delay(TimeSpan.FromSeconds(attempt), ct);
            }
        }

        throw new InvalidOperationException(
            $"[publish] Failed to publish result for ApplicationId={responseEvent.ApplicationId} after {MaxAttempts} attempts: {lastResponseBody}");
    }
}
