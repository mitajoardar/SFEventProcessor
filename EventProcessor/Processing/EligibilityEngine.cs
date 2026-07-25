using LoanEventProcessor.Models;
using Microsoft.Extensions.Logging;

namespace LoanEventProcessor.Processing;

/// <summary>
/// Pure, deterministic loan eligibility rules engine - no I/O beyond logging.
/// Encodes actual lending policy: thresholds, the "DTI 35-50% + high score =
/// Rejected" branch, and the loan-amount downgrade rule are all intentional,
/// business-specified behavior, not a bug to "fix" as a cleanup.
/// </summary>
internal sealed class EligibilityEngine
{
    private const decimal LowDebtToIncomeThreshold = 35m;
    private const decimal MediumDebtToIncomeThreshold = 50m;
    private const int ConditionalApprovalCreditScore = 650;
    private const int ApprovalCreditScore = 750;
    private const decimal RecommendedLoanIncomeMultiplier = 24m;
    private const decimal MaximumRecommendedLoanAmount = 500_000m;

    private readonly ILogger<EligibilityEngine> _logger;

    public EligibilityEngine(ILogger<EligibilityEngine> logger)
    {
        _logger = logger;
    }

    public ProcessingResult Evaluate(LoanEligibilityRequest loanEvent)
    {
        var monthlyIncome = loanEvent.MonthlyIncome ?? 0m;
        var existingEmi = loanEvent.ExistingEmi ?? 0m;
        var creditScore = loanEvent.CreditScore ?? 0;
        var dti = monthlyIncome > 0 ? existingEmi / monthlyIncome * 100m : 100m;

        var (eligibility, reason) = GetEligibilityDecision(dti, creditScore);
        var riskCategory = GetRiskCategory(dti, creditScore);

        decimal? recommendedLoanAmount = null;

        if (eligibility != "Rejected")
        {
            var maxRecommendedLoanAmount =
                Math.Min(monthlyIncome * RecommendedLoanIncomeMultiplier, MaximumRecommendedLoanAmount);
            recommendedLoanAmount = maxRecommendedLoanAmount;

            if (eligibility == "Approved" &&
                loanEvent.RequestedLoanAmount is { } requestedLoanAmount &&
                requestedLoanAmount > maxRecommendedLoanAmount)
            {
                eligibility = "Conditionally Approved";
                reason = "Conditionally Approved: Requested loan amount exceeds the recommended limit based on monthly income.";
            }
        }

        _logger.LogInformation(
            "[eligibility] ApplicationId={ApplicationId}, DebtToIncome={DebtToIncome}, CreditScore={CreditScore}, Eligibility={Eligibility}, RiskCategory={RiskCategory}",
            loanEvent.ApplicationId, dti, creditScore, eligibility, riskCategory);

        return new ProcessingResult
        {
            Eligibility = eligibility,
            Reason = reason,
            DebtToIncomePercentage = dti,
            RiskCategory = riskCategory,
            RecommendedLoanAmount = recommendedLoanAmount
        };
    }

    private static (string Eligibility, string Reason) GetEligibilityDecision(decimal dti, int creditScore) =>
        (dti, creditScore) switch
        {
            (< LowDebtToIncomeThreshold, >= ApprovalCreditScore) => ("Approved", "Approved."),
            (< LowDebtToIncomeThreshold, >= ConditionalApprovalCreditScore) =>
                ("Conditionally Approved", "Conditionally Approved: Credit Score between 650 and 749."),
            (< LowDebtToIncomeThreshold, _) => ("Rejected", "Rejected: Credit Score below 650."),
            (< MediumDebtToIncomeThreshold, >= ApprovalCreditScore) =>
                ("Rejected", "Rejected under Q3: Debt-to-Income ratio is between 35% and 50%."),
            (< MediumDebtToIncomeThreshold, >= ConditionalApprovalCreditScore) =>
                ("Conditionally Approved", "Conditionally Approved: Debt-to-Income ratio is between 35% and 50%."),
            (< MediumDebtToIncomeThreshold, _) => ("Rejected", "Rejected: Credit Score below 650."),
            _ => ("Rejected", "Rejected: Debt-to-Income ratio is 50% or higher.")
        };

    private static string GetRiskCategory(decimal dti, int creditScore) =>
        (dti, creditScore) switch
        {
            (< LowDebtToIncomeThreshold, >= ApprovalCreditScore) => "Low",
            (< LowDebtToIncomeThreshold, >= ConditionalApprovalCreditScore) => "Medium",
            (< LowDebtToIncomeThreshold, _) => "High",
            (< MediumDebtToIncomeThreshold, >= ConditionalApprovalCreditScore) => "Medium",
            (< MediumDebtToIncomeThreshold, _) => "High",
            _ => "High"
        };
}
