using CoreBanking.Api.Data;
using CoreBanking.Api.DTOs;
using CoreBanking.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace CoreBanking.Api.Services;

public sealed class TransferService
{
    private readonly ApplicationDbContext _context;
    private readonly LedgerPostingService _ledgerPostingService;

    public TransferService(
        ApplicationDbContext context,
        LedgerPostingService ledgerPostingService)
    {
        _context = context;
        _ledgerPostingService = ledgerPostingService;
    }

    public async Task<TransferResponseDto> TransferAsync(
        Guid customerId,
        Guid sourceAccountId,
        TransferRequestDto request,
        CancellationToken cancellationToken = default)
    {
        await using var databaseTransaction = await _context.Database
            .BeginTransactionAsync(cancellationToken);

        try
        {
            if (request.Amount <= 0)
            {
                throw new TransferException(TransferError.InvalidAmount);
            }

            if (request.DestinationAccountId is not Guid destinationAccountId
                || destinationAccountId == Guid.Empty)
            {
                throw new TransferException(TransferError.InvalidDestinationAccountId);
            }

            var sourceAccount = await _context.Accounts.SingleOrDefaultAsync(
                account => account.Id == sourceAccountId && account.UserId == customerId,
                cancellationToken);
            if (sourceAccount is null)
            {
                throw new TransferException(TransferError.SourceAccountNotFound);
            }

            var destinationAccount = await _context.Accounts.SingleOrDefaultAsync(
                account => account.Id == destinationAccountId,
                cancellationToken);
            if (destinationAccount is null)
            {
                throw new TransferException(TransferError.DestinationAccountNotFound);
            }

            if (sourceAccount.Id == destinationAccount.Id)
            {
                throw new TransferException(TransferError.SameAccount);
            }

            if (sourceAccount.Status != AccountStatus.Active
                || destinationAccount.Status != AccountStatus.Active)
            {
                throw new TransferException(TransferError.AccountNotActive);
            }

            if (!string.Equals(
                    sourceAccount.Currency,
                    destinationAccount.Currency,
                    StringComparison.Ordinal))
            {
                throw new TransferException(TransferError.CurrencyMismatch);
            }

            if (sourceAccount.Balance < request.Amount)
            {
                throw new TransferException(TransferError.InsufficientBalance);
            }

            var transaction = new Transaction
            {
                Id = Guid.NewGuid(),
                SourceAccountId = sourceAccount.Id,
                DestinationAccountId = destinationAccount.Id,
                Amount = request.Amount,
                Type = TransactionType.Transfer,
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
                        AccountId = sourceAccount.Id,
                        EntryType = LedgerEntryType.Debit,
                        Amount = request.Amount
                    },
                    new LedgerPostingLine
                    {
                        AccountId = destinationAccount.Id,
                        EntryType = LedgerEntryType.Credit,
                        Amount = request.Amount
                    }
                ],
                cancellationToken);

            await databaseTransaction.CommitAsync(cancellationToken);

            return new TransferResponseDto
            {
                Id = transaction.Id,
                SourceAccountId = sourceAccount.Id,
                DestinationAccountId = destinationAccount.Id,
                Amount = transaction.Amount,
                Currency = sourceAccount.Currency,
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
