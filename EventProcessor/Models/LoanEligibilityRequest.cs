namespace LoanEventProcessor.Models;

/// <summary>
/// The inbound domain event, built field-by-field from an untyped, unvalidated
/// CometD message by <c>LoanEventMapper</c>. Every business field is nullable
/// because validation - not mapping - is where malformed/missing data becomes
/// a user-facing error.
/// </summary>
internal sealed class LoanEligibilityRequest
{
    public string? ApplicationId { get; set; }

    public string? ApplicantName { get; set; }

    public decimal? MonthlyIncome { get; set; }

    public decimal? ExistingEmi { get; set; }

    public int? CreditScore { get; set; }

    public string? EmploymentStatus { get; set; }

    public int? LoanTenure { get; set; }

    public decimal? RequestedLoanAmount { get; set; }

    public DateTime? CreatedDate { get; set; }

    public string? CreatedById { get; set; }

    /// <summary>
    /// The replay ID of the individual CometD event (<c>data.event.replayId</c>),
    /// used as the replay checkpoint value once this event is processed successfully.
    /// </summary>
    public long ReplayId { get; set; }
}
