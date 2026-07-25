namespace LoanEventProcessor.Authentication;

/// <summary>
/// Capability to obtain a Salesforce session. <c>JwtBearerAuthClient</c> is
/// the only implementation today.
/// </summary>
internal interface ISalesforceAuthClient
{
    Task<SalesforceSession> LoginAsync(CancellationToken ct);
}
