namespace LoanEventProcessor.Models;

/// <summary>
/// The internal outcome of running <c>LoanEventPipeline</c> against a
/// <see cref="LoanEligibilityRequest"/>. This is the pipeline's internal
/// vocabulary - distinct from <see cref="LoanEligibilityResponseEvent"/>,
/// which is the outbound wire vocabulary.
/// </summary>
internal sealed class ProcessingResult
{
    public required string Eligibility { get; init; }

    public required string Reason { get; init; }

    public required decimal DebtToIncomePercentage { get; init; }

    public required string RiskCategory { get; init; }

    /// <summary>Null when the applicant is rejected.</summary>
    public decimal? RecommendedLoanAmount { get; init; }
}
