namespace CoreBanking.Api.DTOs;

public sealed class AdminCustomerDetailsDto
{
    public Guid Id { get; init; }

    public string FullName { get; init; } = string.Empty;

    public string Email { get; init; } = string.Empty;

    public DateTimeOffset CreatedAt { get; init; }

    public IReadOnlyList<AdminAccountDto> Accounts { get; init; } = [];
}
