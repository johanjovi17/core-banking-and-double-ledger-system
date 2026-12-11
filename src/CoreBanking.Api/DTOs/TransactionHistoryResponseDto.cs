namespace CoreBanking.Api.DTOs;

public sealed class TransactionHistoryResponseDto
{
    public int TotalCount { get; init; }

    public int Page { get; init; }

    public int PageSize { get; init; }

    public IReadOnlyList<TransactionHistoryItemDto> Items { get; init; } = [];
}
