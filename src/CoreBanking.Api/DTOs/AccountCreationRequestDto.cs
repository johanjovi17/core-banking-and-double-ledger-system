using System.ComponentModel.DataAnnotations;
using CoreBanking.Api.Models;

namespace CoreBanking.Api.DTOs;

public sealed class AccountCreationRequestDto
{
    [Required]
    [EnumDataType(typeof(AccountType))]
    public AccountType? AccountType { get; init; }

    [Required]
    [RegularExpression(@"\A(?:INR|USD)\z")]
    public string? Currency { get; init; }
}
