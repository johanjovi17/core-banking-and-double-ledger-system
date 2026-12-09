using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using CoreBanking.Api.Data;
using CoreBanking.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace CoreBanking.Api.Services;

public sealed class RefreshTokenService
{
    private static readonly TimeSpan TokenLifetime = TimeSpan.FromDays(7);
    private static readonly TimeSpan FamilyLifetime = TimeSpan.FromDays(30);

    private readonly ApplicationDbContext _context;

    public RefreshTokenService(ApplicationDbContext context)
    {
        _context = context;
    }

    public async Task<RefreshTokenRotationResult> CreateForLoginAsync(
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var rawToken = GenerateToken();
        var familyExpiresAt = now.Add(FamilyLifetime);
        var expiresAt = now.Add(TokenLifetime);

        _context.RefreshTokens.Add(new RefreshToken
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            TokenHash = HashToken(rawToken),
            FamilyId = Guid.NewGuid(),
            CreatedAt = now,
            ExpiresAt = expiresAt,
            FamilyExpiresAt = familyExpiresAt
        });
        await _context.SaveChangesAsync(cancellationToken);

        var user = await _context.Users.SingleAsync(
            candidate => candidate.Id == userId,
            cancellationToken);
        return new RefreshTokenRotationResult(user, rawToken, expiresAt);
    }

    public async Task<RefreshTokenRotationResult?> RotateAsync(
        string rawToken,
        CancellationToken cancellationToken = default)
    {
        var tokenHash = HashToken(rawToken);
        var current = await _context.RefreshTokens
            .AsNoTracking()
            .SingleOrDefaultAsync(
                candidate => candidate.TokenHash == tokenHash,
                cancellationToken);

        if (current is null)
        {
            return null;
        }

        if (current.RevokedAt is not null)
        {
            await using var replayTransaction = await _context.Database
                .BeginTransactionAsync(cancellationToken);
            await RevokeFamilyAsync(current.FamilyId, cancellationToken);
            await replayTransaction.CommitAsync(cancellationToken);
            return null;
        }

        var now = DateTimeOffset.UtcNow;
        if (current.ExpiresAt <= now || current.FamilyExpiresAt <= now)
        {
            return null;
        }

        var nextRawToken = GenerateToken();
        var nextTokenHash = HashToken(nextRawToken);
        var nextExpiresAt = Min(now.Add(TokenLifetime), current.FamilyExpiresAt);
        await using var transaction = await _context.Database
            .BeginTransactionAsync(cancellationToken);
        int claimed;
        try
        {
            claimed = await _context.RefreshTokens
                .Where(candidate => candidate.Id == current.Id && candidate.RevokedAt == null)
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(candidate => candidate.RevokedAt, now)
                        .SetProperty(candidate => candidate.ReplacedByTokenHash, nextTokenHash),
                    cancellationToken);
        }
        catch (DbException exception) when (IsSqliteWriteConflict(exception))
        {
            await transaction.RollbackAsync(CancellationToken.None);
            return null;
        }

        if (claimed == 0)
        {
            // This request read an active token but lost the atomic claim to another rotation.
            return null;
        }

        var user = await _context.Users
            .SingleOrDefaultAsync(candidate => candidate.Id == current.UserId, cancellationToken);
        if (user is null)
        {
            return null;
        }

        _context.RefreshTokens.Add(new RefreshToken
        {
            Id = Guid.NewGuid(),
            UserId = current.UserId,
            TokenHash = nextTokenHash,
            FamilyId = current.FamilyId,
            CreatedAt = now,
            ExpiresAt = nextExpiresAt,
            FamilyExpiresAt = current.FamilyExpiresAt
        });
        await _context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return new RefreshTokenRotationResult(user, nextRawToken, nextExpiresAt);
    }

    public async Task RevokeAsync(
        string rawToken,
        CancellationToken cancellationToken = default)
    {
        var tokenHash = HashToken(rawToken);
        var now = DateTimeOffset.UtcNow;
        await _context.RefreshTokens
            .Where(token => token.TokenHash == tokenHash && token.RevokedAt == null)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(token => token.RevokedAt, now),
                cancellationToken);
    }

    private async Task RevokeFamilyAsync(Guid familyId, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        await _context.RefreshTokens
            .Where(token => token.FamilyId == familyId && token.RevokedAt == null)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(token => token.RevokedAt, now),
                cancellationToken);
    }

    private bool IsSqliteWriteConflict(DbException exception) =>
        _context.Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite"
        && exception.ErrorCode is 5 or 6;

    private static string GenerateToken() =>
        WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    private static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static DateTimeOffset Min(DateTimeOffset first, DateTimeOffset second) =>
        first <= second ? first : second;
}
