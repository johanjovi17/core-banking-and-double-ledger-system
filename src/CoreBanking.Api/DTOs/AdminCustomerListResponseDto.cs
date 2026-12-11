namespace CoreBanking.Api.DTOs;

public sealed class AdminCustomerListResponseDto
{
    public int TotalCount { get; init; }

    public int Page { get; init; }

    public int PageSize { get; init; }

    public IReadOnlyList<AdminCustomerListItemDto> Items { get; init; } = [];
}
