using CoreBanking.Api.Data;
using CoreBanking.Api.DTOs;
using CoreBanking.Api.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace CoreBanking.Api.Services;

public sealed class WithdrawalService
{
    private const string CashLedgerAccountCodesConfigurationKey =
        "Deposits:CashLedgerAccountCodes";

    private readonly ApplicationDbContext _context;
    private readonly LedgerPostingService _ledgerPostingService;
    private readonly IConfiguration _configuration;

    public WithdrawalService(
        ApplicationDbContext context,
        LedgerPostingService ledgerPostingService,
        IConfiguration configuration)
    {
        _context = context;
        _ledgerPostingService = ledgerPostingService;
        _configuration = configuration;
    }

    public async Task<WithdrawalResponseDto> WithdrawAsync(
        Guid customerId,
        Guid accountId,
        WithdrawalRequestDto request,
        CancellationToken cancellationToken = default)
    {
        await using var databaseTransaction = await _context.Database
            .BeginTransactionAsync(cancellationToken);

        try
        {
            if (request.Amount <= 0)
            {
                throw new WithdrawalException(WithdrawalError.InvalidAmount);
            }

            var account = await _context.Accounts.SingleOrDefaultAsync(
                candidate => candidate.Id == accountId && candidate.UserId == customerId,
                cancellationToken);
            if (account is null)
            {
                throw new WithdrawalException(WithdrawalError.AccountNotFound);
            }

            if (account.Status != AccountStatus.Active)
            {
                throw new WithdrawalException(WithdrawalError.AccountNotActive);
            }

            if (account.Balance < request.Amount)
            {
                throw new WithdrawalException(WithdrawalError.InsufficientCustomerBalance);
            }

            var cashAccountCode = _configuration[
                $"{CashLedgerAccountCodesConfigurationKey}:{account.Currency}"];
            if (string.IsNullOrWhiteSpace(cashAccountCode))
            {
                throw new WithdrawalException(WithdrawalError.CashLedgerAccountUnavailable);
            }

            var cashAccount = await _context.LedgerAccounts.SingleOrDefaultAsync(
                candidate => candidate.Code == cashAccountCode,
                cancellationToken);
            if (cashAccount is null
                || !cashAccount.IsActive
                || cashAccount.AccountType != LedgerAccountType.Asset
                || !string.Equals(
                    cashAccount.Currency,
                    account.Currency,
                    StringComparison.Ordinal))
            {
                throw new WithdrawalException(WithdrawalError.CashLedgerAccountUnavailable);
            }

            if (cashAccount.Balance < request.Amount)
            {
                throw new WithdrawalException(WithdrawalError.InsufficientCashBalance);
            }

            var transaction = new Transaction
            {
                Id = Guid.NewGuid(),
                SourceAccountId = account.Id,
                Amount = request.Amount,
                Type = TransactionType.Withdrawal,
                Status = TransactionStatus.Pending,
                Description = request.Description,
                CreatedAt = DateTimeOffset.UtcNow
            };

            _context.Transactions.Add(transaction);
            await _context.SaveChangesAsync(cancellationToken);

            await _ledgerPostingService.PostWithinCurrentTransactionAsync(
                transaction.Id,
                [
                    new LedgerPostingLine
                    {
                        AccountId = account.Id,
                        EntryType = LedgerEntryType.Debit,
                        Amount = request.Amount
                    },
                    new LedgerPostingLine
                    {
                        LedgerAccountId = cashAccount.Id,
                        EntryType = LedgerEntryType.Credit,
                        Amount = request.Amount
                    }
                ],
                cancellationToken);

            await databaseTransaction.CommitAsync(cancellationToken);

            return new WithdrawalResponseDto
            {
                Id = transaction.Id,
                SourceAccountId = account.Id,
                Amount = transaction.Amount,
                Currency = account.Currency,
                Type = transaction.Type,
                Status = transaction.Status,
                Description = transaction.Description,
                CreatedAt = transaction.CreatedAt
            };
        }
        catch
        {
            await databaseTransaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }
}
