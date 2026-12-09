namespace CoreBanking.Api.Models;

public sealed record LedgerPostingLine
{
    public Guid? AccountId { get; init; }

    public Guid? LedgerAccountId { get; init; }

    public LedgerEntryType EntryType { get; init; }

    public long Amount { get; init; }
}
