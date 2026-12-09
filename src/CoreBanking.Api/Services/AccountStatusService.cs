using CoreBanking.Api.Data;
using CoreBanking.Api.DTOs;
using CoreBanking.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace CoreBanking.Api.Services;

public sealed class AccountStatusService
{
    private readonly ApplicationDbContext _context;

    public AccountStatusService(ApplicationDbContext context)
    {
        _context = context;
    }

    public async Task<AccountResponseDto?> SetStatusAsync(
        Guid accountId,
        AccountStatus status,
        CancellationToken cancellationToken = default)
    {
        var account = await _context.Accounts.SingleOrDefaultAsync(
            candidate => candidate.Id == accountId,
            cancellationToken);
        if (account is null)
        {
            return null;
        }

        if (account.Status != status)
        {
            account.Status = status;
            account.Version = checked(account.Version + 1);
            await _context.SaveChangesAsync(cancellationToken);
        }

        return new AccountResponseDto
        {
            Id = account.Id,
            AccountNumber = account.AccountNumber,
            AccountType = account.AccountType,
            Currency = account.Currency,
            Balance = account.Balance,
            Status = account.Status,
            CreatedAt = account.CreatedAt
        };
    }
}
