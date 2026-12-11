namespace CoreBanking.Api.DTOs;

public sealed class AdminAccountListResponseDto
{
    public int TotalCount { get; init; }

    public int Page { get; init; }

    public int PageSize { get; init; }

    public IReadOnlyList<AdminAccountDto> Items { get; init; } = [];
}
