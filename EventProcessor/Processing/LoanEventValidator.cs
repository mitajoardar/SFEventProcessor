using LoanEventProcessor.Models;

namespace LoanEventProcessor.Processing;

/// <summary>
/// Rejects structurally/business-invalid requests before evaluation. A flat
/// sequence of early-return guard clauses - only the first failing rule is
/// returned, no aggregation of multiple errors. Does not mutate/normalize
/// the request.
/// </summary>
internal sealed class LoanEventValidator
{
    private readonly Config _config;

    public LoanEventValidator(Config config)
    {
        _config = config;
    }

    public ValidationResult Validate(LoanEligibilityRequest loanEvent)
    {
        if (string.IsNullOrWhiteSpace(loanEvent.ApplicationId))
            return ValidationResult.Invalid("Application Id is required.");
        if (string.IsNullOrWhiteSpace(loanEvent.ApplicantName))
            return ValidationResult.Invalid("Applicant Name is required.");
        if (loanEvent.MonthlyIncome is not > 0)
            return ValidationResult.Invalid("Monthly Income is required and must be greater than 0.");
        if (loanEvent.ExistingEmi is null or < 0)
            return ValidationResult.Invalid("Existing EMI is required and must be zero or greater.");
        if (loanEvent.CreditScore is null or < 300 or > 900)
            return ValidationResult.Invalid("Credit Score is required and must be between 300 and 900.");
        if (loanEvent.RequestedLoanAmount is not > 10_000)
            return ValidationResult.Invalid("Requested Loan Amount is required and must be greater than 10,000.");
        if (string.IsNullOrWhiteSpace(loanEvent.EmploymentStatus) ||
            !_config.EmploymentStatusValues.Contains(loanEvent.EmploymentStatus))
            return ValidationResult.Invalid("Employment Status is required and must be a recognized value.");
        if (loanEvent.LoanTenure is null ||
            !_config.LoanTenureValues.Contains(loanEvent.LoanTenure.Value.ToString()))
            return ValidationResult.Invalid("Loan Tenure is required and must be a recognized value.");

        return ValidationResult.Valid();
    }
}

/// <summary>The outcome of <see cref="LoanEventValidator.Validate"/>.</summary>
internal sealed record ValidationResult(bool IsValid, string? ErrorMessage)
{
    public static ValidationResult Valid() => new(true, null);

    public static ValidationResult Invalid(string errorMessage) => new(false, errorMessage);
}
