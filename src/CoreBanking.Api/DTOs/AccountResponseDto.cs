using CoreBanking.Api.Models;

namespace CoreBanking.Api.DTOs;

public sealed class AccountResponseDto
{
    public Guid Id { get; init; }

    public string AccountNumber { get; init; } = string.Empty;

    public AccountType AccountType { get; init; }

    public string Currency { get; init; } = string.Empty;

    public long Balance { get; init; }

    public AccountStatus Status { get; init; }

    public DateTimeOffset CreatedAt { get; init; }
}
