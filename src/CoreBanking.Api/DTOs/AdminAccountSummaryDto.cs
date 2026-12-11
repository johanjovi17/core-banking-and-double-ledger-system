namespace CoreBanking.Api.DTOs;

public sealed class AdminAccountSummaryDto
{
    public int TotalAccountCount { get; init; }

    public int ActiveAccountCount { get; init; }

    public int FrozenAccountCount { get; init; }

    public IReadOnlyList<AdminAccountTypeCountDto> AccountTypeCounts { get; init; } = [];

    public IReadOnlyList<AdminCurrencyBalanceTotalDto> CurrencyBalanceTotals { get; init; } = [];
}
