namespace LoanEventProcessor;

/// <summary>
/// Typed, validated snapshot of process configuration, parsed once from
/// environment variables at startup via <see cref="FromEnvironment"/>.
/// NOTE: this type intentionally lives in the <c>LoanEventProcessor</c>
/// namespace rather than <c>LoanEventProcessor.Models</c>, even though the
/// file sits under the <c>Models/</c> folder.
/// </summary>
internal sealed class Config
{
    public required string LoginUrl { get; init; }

    public required string Username { get; init; }

    /// <summary>Connected App consumer key.</summary>
    public required string ClientId { get; init; }

    /// <summary>Present for OAuth flows not currently implemented.</summary>
    public string? ClientSecret { get; init; }

    public required string AuthMode { get; init; }

    /// <summary>Required when <see cref="AuthMode"/> is <c>"jwt"</c>.</summary>
    public string? JwtPrivateKeyPath { get; init; }

    /// <summary>Password for the <c>.pfx</c> referenced by <see cref="JwtPrivateKeyPath"/>.</summary>
    public string? JwtPrivateKeyPassword { get; init; }

    /// <summary>CometD channel for the inbound loan eligibility request event.</summary>
    public required string IncomingEventChannel { get; init; }

    /// <summary>
    /// Field API names on the inbound loan eligibility request payload that
    /// <c>LoanEventMapper</c> reads from. Configurable rather than hardcoded
    /// because the exact <c>__c</c> names are org-specific and cannot be
    /// inferred.
    /// </summary>
    public required string IncomingFieldApplicationId { get; init; }

    public required string IncomingFieldApplicantName { get; init; }

    public required string IncomingFieldMonthlyIncome { get; init; }

    public required string IncomingFieldExistingEmi { get; init; }

    public required string IncomingFieldCreditScore { get; init; }

    public required string IncomingFieldEmploymentStatus { get; init; }

    public required string IncomingFieldLoanTenure { get; init; }

    public required string IncomingFieldRequestedLoanAmount { get; init; }

    public required string IncomingFieldCreatedDate { get; init; }

    public required string IncomingFieldCreatedById { get; init; }

    /// <summary>sObject API name for the outbound loan eligibility response event.</summary>
    public required string OutgoingEventObject { get; init; }

    /// <summary>
    /// Field API names on <see cref="OutgoingEventObject"/> that
    /// <c>PublishClient</c> writes into. Configurable rather than hardcoded
    /// because the exact <c>__c</c> names are org-specific and cannot be
    /// inferred - see SKILLS.md's note that <c>PublishClient</c>'s anonymous
    /// payload object is the only place that maps to Salesforce field names.
    /// </summary>
    public required string OutgoingFieldApplicationId { get; init; }

    public required string OutgoingFieldAssessmentDate { get; init; }

    public required string OutgoingFieldEligibilityStatus { get; init; }

    public required string OutgoingFieldReason { get; init; }

    public required string OutgoingFieldDebtToIncomeRatio { get; init; }

    public required string OutgoingFieldRiskCategory { get; init; }

    public required string OutgoingFieldRecommendedLoanAmount { get; init; }

    public required IReadOnlySet<string> EmploymentStatusValues { get; init; }

    public required IReadOnlySet<string> LoanTenureValues { get; init; }

    public required string ReplayStorePath { get; init; }

    /// <summary>No corresponding environment variable - change only by editing this default.</summary>
    public string ApiVersion { get; init; } = "60.0";

    public static Config FromEnvironment()
    {
        static string Req(string name)
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new InvalidOperationException($"Missing required environment variable '{name}'.");
            }

            return value;
        }

        static string Opt(string name, string fallback)
        {
            var value = Environment.GetEnvironmentVariable(name);
            return string.IsNullOrWhiteSpace(value) ? fallback : value;
        }

        static string? OptNullable(string name)
        {
            var value = Environment.GetEnvironmentVariable(name);
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }

        static IReadOnlySet<string> RequiredPicklistValues(string name)
        {
            var raw = Req(name);
            return raw
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        static IReadOnlySet<string> PicklistValues(string name, string fallback)
        {
            var raw = Opt(name, fallback);
            return raw
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        var config = new Config
        {
            LoginUrl = Opt("SF_LOGIN_URL", "https://login.salesforce.com"),
            Username = Req("SF_USERNAME"),
            ClientId = Req("SF_CLIENT_ID"),
            ClientSecret = OptNullable("SF_CLIENT_SECRET"),
            AuthMode = Opt("SF_AUTH_MODE", "jwt"),
            JwtPrivateKeyPath = OptNullable("SF_JWT_PRIVATE_KEY_PATH"),
            JwtPrivateKeyPassword = OptNullable("SF_JWT_PRIVATE_KEY_PASSWORD"),
            IncomingEventChannel = Opt("INCOMING_EVENT_CHANNEL", "/event/Loan_Management__e"),
            IncomingFieldApplicationId = Opt("INCOMING_FIELD_APPLICATION_ID", "ApplicationId__c"),
            IncomingFieldApplicantName = Opt("INCOMING_FIELD_APPLICANT_NAME", "Applicant_Name__c"),
            IncomingFieldMonthlyIncome = Opt("INCOMING_FIELD_MONTHLY_INCOME", "Monthly_Income__c"),
            IncomingFieldExistingEmi = Opt("INCOMING_FIELD_EXISTING_EMI", "Existing_EMI__c"),
            IncomingFieldCreditScore = Opt("INCOMING_FIELD_CREDIT_SCORE", "Credit_Score__c"),
            IncomingFieldEmploymentStatus = Opt("INCOMING_FIELD_EMPLOYMENT_STATUS", "Employment_Status__c"),
            IncomingFieldLoanTenure = Opt("INCOMING_FIELD_LOAN_TENURE", "Loan_Tenure__c"),
            IncomingFieldRequestedLoanAmount = Opt("INCOMING_FIELD_REQUESTED_LOAN_AMOUNT", "Requested_Loan_Amount__c"),
            IncomingFieldCreatedDate = Opt("INCOMING_FIELD_CREATED_DATE", "CreatedDate"),
            IncomingFieldCreatedById = Opt("INCOMING_FIELD_CREATED_BY_ID", "CreatedById"),
            OutgoingEventObject = Opt("OUTGOING_EVENT_OBJECT", "LoanEligibilityResponse__e"),
            OutgoingFieldApplicationId = Opt("OUTGOING_FIELD_APPLICATION_ID", "ApplicationId__c"),
            OutgoingFieldAssessmentDate = Opt("OUTGOING_FIELD_ASSESSMENT_DATE", "Assessment_Date__c"),
            OutgoingFieldEligibilityStatus = Opt("OUTGOING_FIELD_ELIGIBILITY_STATUS", "Eligibility_Status__c"),
            OutgoingFieldReason = Opt("OUTGOING_FIELD_REASON", "Reason__c"),
            OutgoingFieldDebtToIncomeRatio = Opt("OUTGOING_FIELD_DEBT_TO_INCOME_RATIO", "Debt_to_Income_Ratio__c"),
            OutgoingFieldRiskCategory = Opt("OUTGOING_FIELD_RISK_CATEGORY", "Risk_Category__c"),
            OutgoingFieldRecommendedLoanAmount = Opt("OUTGOING_FIELD_RECOMMENDED_LOAN_AMOUNT", "Recommended_Loan_Amount__c"),
            EmploymentStatusValues = RequiredPicklistValues("VALID_EMPLOYMENT_STATUSES"),
            LoanTenureValues = PicklistValues("VALID_LOAN_TENURES", "12,24,36,48,60"),
            ReplayStorePath = Opt("REPLAY_STORE_PATH", ".replay-id.json")
        };

        if (config.AuthMode.Equals("jwt", StringComparison.OrdinalIgnoreCase) &&
            string.IsNullOrWhiteSpace(config.JwtPrivateKeyPath))
        {
            throw new InvalidOperationException(
                "SF_JWT_PRIVATE_KEY_PATH is required when SF_AUTH_MODE is 'jwt'.");
        }

        return config;
    }
}
