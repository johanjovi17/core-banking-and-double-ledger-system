namespace CoreBanking.Api.DTOs;

public sealed class LedgerBalanceDiscrepancyDto
{
    public string AccountCategory { get; init; } = string.Empty;

    public Guid AccountId { get; init; }

    public string Currency { get; init; } = string.Empty;

    public long StoredBalance { get; init; }

    public long CalculatedBalance { get; init; }

    public long Difference { get; init; }
}
