namespace CoreBanking.Api.Models;

public class IdempotencyRecord
{
    public Guid Id { get; set; }

    public Guid UserId { get; set; }

    public string IdempotencyKey { get; set; } = string.Empty;

    public string RequestHash { get; set; } = string.Empty;

    public IdempotencyRecordStatus Status { get; set; } =
        IdempotencyRecordStatus.InProgress;

    public int? ResponseStatusCode { get; set; }

    public string? ResponseBody { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset ExpiresAt { get; set; }
}
