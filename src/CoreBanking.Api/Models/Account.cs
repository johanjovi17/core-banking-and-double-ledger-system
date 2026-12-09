namespace CoreBanking.Api.Models;

public class Account
{
    public Guid Id { get; set; }

    public Guid UserId { get; set; }

    public string AccountNumber { get; set; } = string.Empty;

    public AccountType AccountType { get; set; }

    public string Currency { get; set; } = string.Empty;

    public long Balance { get; set; } = 0;

    public AccountStatus Status { get; set; } = AccountStatus.Active;

    public long Version { get; set; } = 1;

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
