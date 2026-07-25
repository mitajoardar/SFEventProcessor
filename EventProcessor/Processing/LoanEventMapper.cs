using System.Text.Json.Nodes;
using LoanEventProcessor.Models;

namespace LoanEventProcessor.Processing;

/// <summary>
/// Converts a raw Bayeux <see cref="JsonObject"/> message
/// (<c>channel</c>, <c>data.event.replayId</c>, <c>data.payload</c>) into a
/// typed <see cref="LoanEligibilityRequest"/>. Does not validate values or
/// apply business rules - malformed/missing fields simply map to
/// <see langword="null"/>.
/// </summary>
internal sealed class LoanEventMapper
{
    private readonly Config _config;

    public LoanEventMapper(Config config)
    {
        _config = config;
    }

    public LoanEligibilityRequest Map(JsonObject message)
    {
        var data = message["data"]?.AsObject();
        var eventInfo = data?["event"]?.AsObject();
        var payload = data?["payload"]?.AsObject();

        return new LoanEligibilityRequest
        {
            ApplicationId = GetString(payload, _config.IncomingFieldApplicationId),
            ApplicantName = GetString(payload, _config.IncomingFieldApplicantName),
            MonthlyIncome = GetDecimal(payload, _config.IncomingFieldMonthlyIncome),
            ExistingEmi = GetDecimal(payload, _config.IncomingFieldExistingEmi),
            CreditScore = GetInt32(payload, _config.IncomingFieldCreditScore),
            EmploymentStatus = GetString(payload, _config.IncomingFieldEmploymentStatus),
            LoanTenure = GetInt32(payload, _config.IncomingFieldLoanTenure),
            RequestedLoanAmount = GetDecimal(payload, _config.IncomingFieldRequestedLoanAmount),
            CreatedDate = GetDateTime(payload, _config.IncomingFieldCreatedDate),
            CreatedById = GetString(payload, _config.IncomingFieldCreatedById),
            ReplayId = eventInfo?["replayId"]?.GetValue<long>() ?? -1
        };
    }

    private static string? GetString(JsonObject? obj, string key) =>
        obj?[key]?.GetValue<string>();

    private static decimal? GetDecimal(JsonObject? obj, string key)
    {
        var node = obj?[key];
        if (node is null)
        {
            return null;
        }

        return decimal.TryParse(node.ToString(), out var value) ? value : null;
    }

    private static int? GetInt32(JsonObject? obj, string key)
    {
        var node = obj?[key];
        if (node is null)
        {
            return null;
        }

        return int.TryParse(node.ToString(), out var value) ? value : null;
    }

    private static DateTime? GetDateTime(JsonObject? obj, string key)
    {
        var node = obj?[key];
        if (node is null)
        {
            return null;
        }

        return DateTime.TryParse(node.ToString(), out var value) ? value : null;
    }
}
