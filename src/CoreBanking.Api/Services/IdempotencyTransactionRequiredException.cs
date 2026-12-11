namespace CoreBanking.Api.Services;

public sealed class IdempotencyTransactionRequiredException : InvalidOperationException
{
    public IdempotencyTransactionRequiredException()
        : base("An active caller-owned database transaction is required.")
    {
    }
}
