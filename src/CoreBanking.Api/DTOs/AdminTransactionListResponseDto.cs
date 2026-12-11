namespace CoreBanking.Api.DTOs;

public sealed class AdminTransactionListResponseDto
{
    public int TotalCount { get; init; }

    public int Page { get; init; }

    public int PageSize { get; init; }

    public IReadOnlyList<AdminTransactionDto> Items { get; init; } = [];
}
