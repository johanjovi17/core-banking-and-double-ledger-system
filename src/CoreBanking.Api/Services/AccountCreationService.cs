using CoreBanking.Api.Data;
using CoreBanking.Api.DTOs;
using CoreBanking.Api.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using System.Data.Common;

namespace CoreBanking.Api.Services;

public sealed class AccountCreationService
{
    private const int MaximumAccountNumberAttempts = 3;
    private const string AccountNumberIndexName = "IX_Accounts_AccountNumber";

    private readonly ApplicationDbContext _context;
    private readonly IAccountNumberGenerator _accountNumberGenerator;

    public AccountCreationService(
        ApplicationDbContext context,
        IAccountNumberGenerator accountNumberGenerator)
    {
        _context = context;
        _accountNumberGenerator = accountNumberGenerator;
    }

    public async Task<AccountResponseDto> CreateAsync(
        Guid userId,
        AccountCreationRequestDto request,
        CancellationToken cancellationToken = default)
    {
        for (var attempt = 1; attempt <= MaximumAccountNumberAttempts; attempt++)
        {
            var account = new Account
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                AccountNumber = _accountNumberGenerator.Generate(),
                AccountType = request.AccountType!.Value,
                Currency = request.Currency!,
                Balance = 0,
                Status = AccountStatus.Active,
                Version = 1,
                CreatedAt = DateTimeOffset.UtcNow
            };

            _context.Accounts.Add(account);
            try
            {
                await _context.SaveChangesAsync(cancellationToken);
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
            catch (DbUpdateException exception)
                when (IsAccountNumberCollision(exception))
            {
                _context.Entry(account).State = EntityState.Detached;
                if (attempt == MaximumAccountNumberAttempts)
                {
                    throw new AccountNumberGenerationException();
                }
            }
        }

        throw new AccountNumberGenerationException();
    }

    private bool IsAccountNumberCollision(DbUpdateException exception)
    {
        if (_context.Database.IsNpgsql())
        {
            return FindInnerException<PostgresException>(exception) is
            {
                SqlState: PostgresErrorCodes.UniqueViolation,
                ConstraintName: AccountNumberIndexName
            };
        }

        if (_context.Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite")
        {
            var sqliteException = FindInnerException<DbException>(exception);
            return sqliteException?.Message.Contains(
                "UNIQUE constraint failed: Accounts.AccountNumber",
                StringComparison.Ordinal) == true;
        }

        return false;
    }

    private static TException? FindInnerException<TException>(Exception exception)
        where TException : Exception
    {
        for (var current = exception.InnerException; current is not null; current = current.InnerException)
        {
            if (current is TException match)
            {
                return match;
            }
        }

        return null;
    }
}
