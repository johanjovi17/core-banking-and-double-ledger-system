using CoreBanking.Api.Data;
using CoreBanking.Api.DTOs;
using Microsoft.EntityFrameworkCore;

namespace CoreBanking.Api.Services;

public sealed class AccountRetrievalService
{
    private readonly ApplicationDbContext _context;

    public AccountRetrievalService(ApplicationDbContext context)
    {
        _context = context;
    }

    public async Task<IReadOnlyList<AccountResponseDto>> GetForUserAsync(
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        var accounts = _context.Accounts
            .AsNoTracking()
            .Where(account => account.UserId == userId)
            .Select(account => new AccountResponseDto
            {
                Id = account.Id,
                AccountNumber = account.AccountNumber,
                AccountType = account.AccountType,
                Currency = account.Currency,
                Balance = account.Balance,
                Status = account.Status,
                CreatedAt = account.CreatedAt
            });

        if (_context.Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite")
        {
            // SQLite cannot translate DateTimeOffset ordering; PostgreSQL orders server-side.
            return (await accounts.ToListAsync(cancellationToken))
                .OrderByDescending(account => account.CreatedAt)
                .ToArray();
        }

        return await accounts
            .OrderByDescending(account => account.CreatedAt)
            .ToListAsync(cancellationToken);
    }

    public async Task<AccountResponseDto?> GetForUserAsync(
        Guid accountId,
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        return await _context.Accounts
            .AsNoTracking()
            .Where(account => account.Id == accountId && account.UserId == userId)
            .Select(account => new AccountResponseDto
            {
                Id = account.Id,
                AccountNumber = account.AccountNumber,
                AccountType = account.AccountType,
                Currency = account.Currency,
                Balance = account.Balance,
                Status = account.Status,
                CreatedAt = account.CreatedAt
            })
            .SingleOrDefaultAsync(cancellationToken);
    }
}
