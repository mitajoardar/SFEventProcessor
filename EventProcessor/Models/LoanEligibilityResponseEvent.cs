namespace LoanEventProcessor.Models;

/// <summary>
/// The shape published back to Salesforce. Distinct from
/// <see cref="ProcessingResult"/> even though the fields largely mirror it -
/// this is the outbound wire vocabulary (e.g. <see cref="DebtToIncomeRatio"/>
/// vs. <c>ProcessingResult.DebtToIncomePercentage</c>). <c>PublishClient</c> is
/// the only place that maps this to the actual Salesforce <c>__c</c> field
/// names.
/// </summary>
internal sealed class LoanEligibilityResponseEvent
{
    public required string? ApplicationId { get; init; }

    public required DateTime AssessmentDate { get; init; }

    public required string Eligibility { get; init; }

    public required string Reason { get; init; }

    public required decimal DebtToIncomeRatio { get; init; }

    public required string RiskCategory { get; init; }

    public decimal? RecommendedLoanAmount { get; init; }
}
