using System.Text.Json;
using System.Text.Json.Nodes;
using LoanEventProcessor.Models;
using Microsoft.Extensions.Logging;

namespace LoanEventProcessor.Processing;

/// <summary>
/// Orchestrates Map -&gt; Validate -&gt; Evaluate, short-circuiting on invalid
/// input. Operates purely in terms of a <see cref="JsonObject"/> in and a
/// <c>(LoanEligibilityRequest, ProcessingResult)</c> tuple out - it does not
/// know about HTTP, CometD, or Salesforce field names, and it does not
/// publish or checkpoint.
/// </summary>
internal sealed class LoanEventPipeline
{
    private readonly LoanEventMapper _mapper;
    private readonly LoanEventValidator _validator;
    private readonly EligibilityEngine _eligibilityEngine;
    private readonly ILogger<LoanEventPipeline> _logger;

    public LoanEventPipeline(
        LoanEventMapper mapper,
        LoanEventValidator validator,
        EligibilityEngine eligibilityEngine,
        ILogger<LoanEventPipeline> logger)
    {
        _mapper = mapper;
        _validator = validator;
        _eligibilityEngine = eligibilityEngine;
        _logger = logger;
    }

    public (LoanEligibilityRequest LoanEvent, ProcessingResult Result) Process(JsonObject message)
    {
        var loanEvent = _mapper.Map(message);

        _logger.LogInformation(
            "[validation] Mapped event: {LoanEvent}",
            JsonSerializer.Serialize(loanEvent, new JsonSerializerOptions { WriteIndented = true }));

        var validationResult = _validator.Validate(loanEvent);
        if (!validationResult.IsValid)
        {
            _logger.LogWarning(
                "[validation] ApplicationId={ApplicationId} failed validation: {Error}",
                loanEvent.ApplicationId, validationResult.ErrorMessage);

            return (loanEvent, new ProcessingResult
            {
                Eligibility = "Assessment Failed",
                Reason = validationResult.ErrorMessage ?? "Validation failed.",
                DebtToIncomePercentage = 0m,
                RiskCategory = "N/A",
                RecommendedLoanAmount = null
            });
        }

        var result = _eligibilityEngine.Evaluate(loanEvent);
        return (loanEvent, result);
    }
}
