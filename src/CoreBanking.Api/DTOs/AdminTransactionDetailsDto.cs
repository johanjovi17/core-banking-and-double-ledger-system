using CoreBanking.Api.Models;

namespace CoreBanking.Api.DTOs;

public sealed class AdminTransactionDetailsDto
{
    public Guid Id { get; init; }

    public Guid? SourceAccountId { get; init; }

    public Guid? DestinationAccountId { get; init; }

    public long Amount { get; init; }

    public string Currency { get; init; } = string.Empty;

    public TransactionType Type { get; init; }

    public TransactionStatus Status { get; init; }

    public string? Description { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public IReadOnlyList<AdminLedgerEntryDto> LedgerEntries { get; init; } = [];
}
