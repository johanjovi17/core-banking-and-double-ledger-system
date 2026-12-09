namespace CoreBanking.Api.Models;

public class Transaction
{
    public Guid Id { get; set; }

    public Guid? OriginalTransactionId { get; set; }

    public Transaction? OriginalTransaction { get; set; }

    public Transaction? Reversal { get; set; }

    public Guid? SourceAccountId { get; set; }

    public Account? SourceAccount { get; set; }

    public Guid? DestinationAccountId { get; set; }

    public Account? DestinationAccount { get; set; }

    public long Amount { get; set; }

    public TransactionType Type { get; set; }

    public TransactionStatus Status { get; set; }

    public string? Description { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public ICollection<LedgerEntry> LedgerEntries { get; } = new List<LedgerEntry>();
}
