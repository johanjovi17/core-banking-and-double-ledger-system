namespace CoreBanking.Api.DTOs;

public sealed class AdminCurrencyBalanceTotalDto
{
    public string Currency { get; init; } = string.Empty;

    public long TotalBalance { get; init; }
}
