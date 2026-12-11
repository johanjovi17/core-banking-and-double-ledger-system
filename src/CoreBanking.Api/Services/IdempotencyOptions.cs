namespace CoreBanking.Api.Services;

public sealed class IdempotencyOptions
{
    /// <summary>
    /// Sets when records become eligible for cleanup. Expiration alone does not
    /// release the unique key; the record remains protected until it is deleted.
    /// </summary>
    public TimeSpan RetentionPeriod { get; set; } = TimeSpan.FromHours(24);
}
