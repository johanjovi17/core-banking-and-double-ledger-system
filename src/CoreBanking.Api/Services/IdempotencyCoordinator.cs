using CoreBanking.Api.Data;
using CoreBanking.Api.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CoreBanking.Api.Services;

public sealed class IdempotencyCoordinator
{
    private const int MaximumKeyLength = 255;
    private const int MaximumResponseBodyLength = 32_768;
    private readonly ApplicationDbContext _context;
    private readonly TimeSpan _retentionPeriod;

    public IdempotencyCoordinator(
        ApplicationDbContext context,
        IOptions<IdempotencyOptions> options)
    {
        _context = context;
        _retentionPeriod = options.Value.RetentionPeriod;
        if (_retentionPeriod <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "The idempotency retention period must be positive.");
        }
    }

    /// <summary>
    /// Claims a key in the caller's active transaction. Expired records remain
    /// authoritative until cleanup actually deletes them. If a conflicting
    /// record is not visible, the caller must roll back the outer transaction
    /// before retrying.
    /// </summary>
    /// <exception cref="IdempotencyClaimRetryRequiredException">
    /// The insert conflicted, but the existing record was not visible to this transaction.
    /// </exception>
    public async Task<IdempotencyClaimResult> ClaimAsync(
        Guid userId,
        string? idempotencyKey,
        string? requestHash,
        CancellationToken cancellationToken = default)
    {
        ValidateRequest(userId, idempotencyKey, requestHash);
        EnsureActiveTransaction();

        var normalizedHash = requestHash!.ToUpperInvariant();
        var now = DateTimeOffset.UtcNow;
        var newRecord = new IdempotencyRecord
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            IdempotencyKey = idempotencyKey!,
            RequestHash = normalizedHash,
            Status = IdempotencyRecordStatus.InProgress,
            CreatedAt = now,
            ExpiresAt = now.Add(_retentionPeriod)
        };

        var insertedRows = await _context.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO "IdempotencyRecords"
                ("Id", "UserId", "IdempotencyKey", "RequestHash", "Status", "CreatedAt", "ExpiresAt")
            VALUES
                ({newRecord.Id}, {newRecord.UserId}, {newRecord.IdempotencyKey},
                 {newRecord.RequestHash}, {(int)newRecord.Status}, {newRecord.CreatedAt}, {newRecord.ExpiresAt})
            ON CONFLICT ("UserId", "IdempotencyKey") DO NOTHING
            """,
            cancellationToken);

        if (insertedRows == 1)
        {
            _context.IdempotencyRecords.Attach(newRecord);
            return new IdempotencyClaimResult(
                IdempotencyClaimOutcome.Acquired,
                newRecord);
        }

        if (insertedRows != 0)
        {
            throw new InvalidOperationException(
                $"The idempotency insert affected an unexpected number of rows: {insertedRows}.");
        }

        var existing = await _context.IdempotencyRecords
            .AsNoTracking()
            .SingleOrDefaultAsync(
                record => record.UserId == userId
                    && record.IdempotencyKey == idempotencyKey,
                cancellationToken);

        if (existing is null)
        {
            throw new IdempotencyClaimRetryRequiredException();
        }

        if (!string.Equals(
                existing.RequestHash,
                normalizedHash,
                StringComparison.OrdinalIgnoreCase))
        {
            return new IdempotencyClaimResult(
                IdempotencyClaimOutcome.Conflict,
                existing);
        }

        return existing.Status switch
        {
            IdempotencyRecordStatus.Completed
                when existing.ResponseStatusCode is not null
                    && existing.ResponseBody is not null =>
                new IdempotencyClaimResult(IdempotencyClaimOutcome.Replay, existing),
            IdempotencyRecordStatus.InProgress =>
                new IdempotencyClaimResult(IdempotencyClaimOutcome.InProgress, existing),
            IdempotencyRecordStatus.Completed =>
                throw new InvalidOperationException(
                    "A completed idempotency record has no stored response."),
            _ => throw new InvalidOperationException(
                $"The idempotency record has an unknown status: {(int)existing.Status}.")
        };
    }

    /// <summary>
    /// Persists the replayable response inside the caller's transaction without
    /// committing that transaction.
    /// </summary>
    public async Task CompleteAsync(
        IdempotencyRecord record,
        int responseStatusCode,
        string responseBody,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (responseStatusCode is < 100 or > 599)
        {
            throw new IdempotencyValidationException(
                "Response status code must be between 100 and 599.",
                nameof(responseStatusCode));
        }

        ArgumentNullException.ThrowIfNull(responseBody);
        if (GetCharacterCount(responseBody) > MaximumResponseBodyLength)
        {
            throw new IdempotencyValidationException(
                $"Response body must not exceed {MaximumResponseBodyLength} characters.",
                nameof(responseBody));
        }

        EnsureActiveTransaction();
        var entry = _context.Entry(record);
        if (entry.State == EntityState.Detached)
        {
            throw new InvalidOperationException(
                "The claimed idempotency record must be tracked by this context.");
        }

        if (record.Status != IdempotencyRecordStatus.InProgress)
        {
            throw new InvalidOperationException(
                "Only an InProgress idempotency record can be completed.");
        }

        record.Status = IdempotencyRecordStatus.Completed;
        record.ResponseStatusCode = responseStatusCode;
        record.ResponseBody = responseBody;
        await _context.SaveChangesAsync(cancellationToken);
    }

    private static void ValidateRequest(
        Guid userId,
        string? idempotencyKey,
        string? requestHash)
    {
        if (userId == Guid.Empty)
        {
            throw new IdempotencyValidationException(
                "UserId must be a non-empty GUID.",
                nameof(userId));
        }

        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new IdempotencyValidationException(
                "IdempotencyKey must not be empty or whitespace.",
                nameof(idempotencyKey));
        }

        if (idempotencyKey.Length > MaximumKeyLength)
        {
            throw new IdempotencyValidationException(
                $"IdempotencyKey must not exceed {MaximumKeyLength} characters.",
                nameof(idempotencyKey));
        }

        if (requestHash is null
            || requestHash.Length != 64
            || !requestHash.All(char.IsAsciiHexDigit))
        {
            throw new IdempotencyValidationException(
                "RequestHash must be a 64-character hexadecimal SHA-256 hash.",
                nameof(requestHash));
        }
    }

    private static int GetCharacterCount(string value)
    {
        var count = 0;
        foreach (var _ in value.EnumerateRunes())
        {
            count++;
        }

        return count;
    }

    private void EnsureActiveTransaction()
    {
        if (_context.Database.CurrentTransaction is null)
        {
            throw new IdempotencyTransactionRequiredException();
        }
    }
}
