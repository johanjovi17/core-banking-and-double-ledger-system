namespace CoreBanking.Api.Services;

public enum IdempotencyClaimOutcome
{
    Acquired,
    Replay,
    Conflict,
    InProgress
}
