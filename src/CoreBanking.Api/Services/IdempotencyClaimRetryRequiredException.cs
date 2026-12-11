namespace CoreBanking.Api.Services;

/// <summary>
/// Indicates that a conflicting key could not be read in the current transaction.
/// The caller must roll back the entire outer transaction before retrying.
/// </summary>
public sealed class IdempotencyClaimRetryRequiredException : InvalidOperationException
{
    public IdempotencyClaimRetryRequiredException()
        : base(
            "The idempotency key conflicted with a record that is not visible in this transaction. " +
            "Roll back the entire outer transaction before retrying.")
    {
    }
}
