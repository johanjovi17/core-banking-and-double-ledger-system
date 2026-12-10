using System.ComponentModel.DataAnnotations;

namespace CoreBanking.Api.DTOs;

public sealed class TransferRequestDto
{
    [Required]
    public Guid? DestinationAccountId { get; init; }

    [Range(1, long.MaxValue)]
    public long Amount { get; init; }

    [StringLength(500)]
    public string? Description { get; init; }
}
