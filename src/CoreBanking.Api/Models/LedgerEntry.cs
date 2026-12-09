namespace CoreBanking.Api.Models;

public class LedgerEntry
{
    public Guid Id { get; set; }

    public Guid TransactionId { get; set; }

    public Transaction Transaction { get; set; } = null!;

    public Guid? AccountId { get; set; }

    public Account? Account { get; set; }

    public Guid? LedgerAccountId { get; set; }

    public LedgerAccount? LedgerAccount { get; set; }

    public LedgerEntryType EntryType { get; set; }

    public long Amount { get; set; }

    public long BalanceAfter { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public bool IsPostingAnchor { get; set; }
}
