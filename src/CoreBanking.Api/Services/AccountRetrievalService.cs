using CoreBanking.Api.Data;
using CoreBanking.Api.DTOs;
using CoreBanking.Api.Models;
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

    public async Task<AdminAccountListResponseDto> GetAllForAdminAsync(
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        var accounts = _context.Accounts.AsNoTracking();
        var totalCount = await accounts.CountAsync(cancellationToken);
        var offset = (int)((long)(page - 1) * pageSize);

        var items = await accounts
            .OrderByDescending(account => account.CreatedAt)
            .ThenByDescending(account => account.Id)
            .Skip(offset)
            .Take(pageSize)
            .Select(account => new AdminAccountDto
            {
                Id = account.Id,
                AccountNumber = account.AccountNumber,
                AccountType = account.AccountType,
                Currency = account.Currency,
                Balance = account.Balance,
                Status = account.Status,
                CreatedAt = account.CreatedAt
            })
            .ToListAsync(cancellationToken);

        return new AdminAccountListResponseDto
        {
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize,
            Items = items
        };
    }

    public async Task<AdminAccountSummaryDto> GetAdminSummaryAsync(
        CancellationToken cancellationToken = default)
    {
        var accounts = _context.Accounts.AsNoTracking();
        var totalAccountCount = await accounts.CountAsync(cancellationToken);

        var statusCounts = await accounts
            .GroupBy(account => account.Status)
            .Select(group => new
            {
                Status = group.Key,
                Count = group.Count()
            })
            .ToListAsync(cancellationToken);

        var accountTypeCounts = await accounts
            .GroupBy(account => account.AccountType)
            .Select(group => new AdminAccountTypeCountDto
            {
                AccountType = group.Key,
                Count = group.Count()
            })
            .OrderBy(group => group.AccountType)
            .ToListAsync(cancellationToken);

        var currencyBalanceTotals = await accounts
            .GroupBy(account => account.Currency)
            .Select(group => new AdminCurrencyBalanceTotalDto
            {
                Currency = group.Key,
                TotalBalance = group.Sum(account => account.Balance)
            })
            .OrderBy(group => group.Currency)
            .ToListAsync(cancellationToken);

        return new AdminAccountSummaryDto
        {
            TotalAccountCount = totalAccountCount,
            ActiveAccountCount = statusCounts
                .Where(group => group.Status == AccountStatus.Active)
                .Select(group => group.Count)
                .SingleOrDefault(),
            FrozenAccountCount = statusCounts
                .Where(group => group.Status == AccountStatus.Frozen)
                .Select(group => group.Count)
                .SingleOrDefault(),
            AccountTypeCounts = accountTypeCounts,
            CurrencyBalanceTotals = currencyBalanceTotals
        };
    }
}
