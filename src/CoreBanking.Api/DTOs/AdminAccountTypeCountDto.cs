using CoreBanking.Api.Models;

namespace CoreBanking.Api.DTOs;

public sealed class AdminAccountTypeCountDto
{
    public AccountType AccountType { get; init; }

    public int Count { get; init; }
}
