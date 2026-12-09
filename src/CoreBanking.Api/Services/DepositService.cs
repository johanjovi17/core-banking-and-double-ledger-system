using CoreBanking.Api.Data;
using CoreBanking.Api.DTOs;
using CoreBanking.Api.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace CoreBanking.Api.Services;

public sealed class DepositService
{
    private const string CashLedgerAccountCodesConfigurationKey =
        "Deposits:CashLedgerAccountCodes";

    private readonly ApplicationDbContext _context;
    private readonly LedgerPostingService _ledgerPostingService;
    private readonly IConfiguration _configuration;

    public DepositService(
        ApplicationDbContext context,
        LedgerPostingService ledgerPostingService,
        IConfiguration configuration)
    {
        _context = context;
        _ledgerPostingService = ledgerPostingService;
        _configuration = configuration;
    }

    public async Task<DepositResponseDto> DepositAsync(
        Guid customerId,
        Guid accountId,
        DepositRequestDto request,
        CancellationToken cancellationToken = default)
    {
        await using var databaseTransaction = await _context.Database
            .BeginTransactionAsync(cancellationToken);

        try
        {
            if (request.Amount <= 0)
            {
                throw new DepositException(DepositError.InvalidAmount);
            }

            var account = await _context.Accounts.SingleOrDefaultAsync(
                candidate => candidate.Id == accountId && candidate.UserId == customerId,
                cancellationToken);
            if (account is null)
            {
                throw new DepositException(DepositError.AccountNotFound);
            }

            if (account.Status != AccountStatus.Active)
            {
                throw new DepositException(DepositError.AccountNotActive);
            }

            var cashAccountCode = _configuration[
                $"{CashLedgerAccountCodesConfigurationKey}:{account.Currency}"];
            if (string.IsNullOrWhiteSpace(cashAccountCode))
            {
                throw new DepositException(DepositError.CashLedgerAccountUnavailable);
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
                throw new DepositException(DepositError.CashLedgerAccountUnavailable);
            }

            var transaction = new Transaction
            {
                Id = Guid.NewGuid(),
                DestinationAccountId = account.Id,
                Amount = request.Amount,
                Type = TransactionType.Deposit,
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
                        LedgerAccountId = cashAccount.Id,
                        EntryType = LedgerEntryType.Debit,
                        Amount = request.Amount
                    },
                    new LedgerPostingLine
                    {
                        AccountId = account.Id,
                        EntryType = LedgerEntryType.Credit,
                        Amount = request.Amount
                    }
                ],
                cancellationToken);

            await databaseTransaction.CommitAsync(cancellationToken);

            return new DepositResponseDto
            {
                Id = transaction.Id,
                DestinationAccountId = account.Id,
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
