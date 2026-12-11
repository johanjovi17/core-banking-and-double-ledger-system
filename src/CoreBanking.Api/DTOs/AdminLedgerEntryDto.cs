using CoreBanking.Api.Models;

namespace CoreBanking.Api.DTOs;

public sealed class AdminLedgerEntryDto
{
    public Guid Id { get; init; }

    public Guid? AccountId { get; init; }

    public Guid? LedgerAccountId { get; init; }

    public LedgerEntryType EntryType { get; init; }

    public long Amount { get; init; }

    public long BalanceAfter { get; init; }

    public DateTimeOffset CreatedAt { get; init; }
}
