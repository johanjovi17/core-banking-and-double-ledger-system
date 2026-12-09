namespace CoreBanking.Api.Models;

public class LedgerAccount
{
    public Guid Id { get; set; }

    public string Code { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public LedgerAccountType AccountType { get; set; }

    public string Currency { get; set; } = string.Empty;

    public long Balance { get; set; }

    public long Version { get; set; } = 1;

    public bool IsActive { get; set; } = true;

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public ICollection<LedgerEntry> LedgerEntries { get; } = new List<LedgerEntry>();
}
