using CoreBanking.Api.Models;

namespace CoreBanking.Api.Services;

public sealed record IdempotencyClaimResult(
    IdempotencyClaimOutcome Outcome,
    IdempotencyRecord Record)
{
    public int? ResponseStatusCode => Record.ResponseStatusCode;

    public string? ResponseBody => Record.ResponseBody;
}
