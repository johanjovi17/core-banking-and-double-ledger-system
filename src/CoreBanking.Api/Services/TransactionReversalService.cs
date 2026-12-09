using System.Data.Common;
using CoreBanking.Api.Data;
using CoreBanking.Api.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CoreBanking.Api.Services;

public sealed class TransactionReversalService
{
    private const string OriginalTransactionIndexName =
        "UX_Transactions_OriginalTransactionId";

    private readonly ApplicationDbContext _context;
    private readonly LedgerPostingService _ledgerPostingService;

    public TransactionReversalService(
        ApplicationDbContext context,
        LedgerPostingService ledgerPostingService)
    {
        _context = context;
        _ledgerPostingService = ledgerPostingService;
    }

    public async Task<Guid> ReverseAsync(
        Guid originalTransactionId,
        CancellationToken cancellationToken = default)
    {
        await using var databaseTransaction = await _context.Database
            .BeginTransactionAsync(cancellationToken);

        try
        {
            var original = await _context.Transactions
                .AsNoTracking()
                .SingleOrDefaultAsync(
                    transaction => transaction.Id == originalTransactionId,
                    cancellationToken);
            if (original is null)
            {
                throw new LedgerPostingValidationException(
                    "The transaction to reverse does not exist.");
            }

            if (original.Status != TransactionStatus.Completed)
            {
                throw new LedgerPostingValidationException(
                    "Only completed transactions can be reversed.");
            }

            if (original.OriginalTransactionId.HasValue)
            {
                throw new LedgerPostingValidationException(
                    "A reversal transaction cannot itself be reversed.");
            }

            if (await _context.Transactions.AnyAsync(
                    transaction => transaction.OriginalTransactionId == original.Id,
                    cancellationToken))
            {
                throw new LedgerPostingConflictException(
                    "The transaction has already been reversed.");
            }

            var originalEntries = await _context.LedgerEntries
                .AsNoTracking()
                .Where(entry => entry.TransactionId == original.Id)
                .OrderByDescending(entry => entry.IsPostingAnchor)
                .ThenBy(entry => entry.Id)
                .ToArrayAsync(cancellationToken);
            if (originalEntries.Length == 0)
            {
                throw new LedgerPostingValidationException(
                    "The completed transaction has no ledger entries to reverse.");
            }

            var reversalLines = originalEntries
                .Select(CreateReversalLine)
                .ToArray();
            var reversal = CreateReversalTransaction(original);

            _context.Transactions.Add(reversal);
            await _context.SaveChangesAsync(cancellationToken);

            await _ledgerPostingService.PostWithinCurrentTransactionAsync(
                reversal.Id,
                reversalLines,
                cancellationToken);

            await databaseTransaction.CommitAsync(cancellationToken);
            return reversal.Id;
        }
        catch (DbUpdateException exception) when (IsOriginalTransactionConflict(exception))
        {
            await databaseTransaction.RollbackAsync(CancellationToken.None);
            throw new LedgerPostingConflictException(
                "The transaction has already been reversed.",
                exception);
        }
        catch
        {
            await databaseTransaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    private static LedgerPostingLine CreateReversalLine(LedgerEntry entry) => new()
    {
        AccountId = entry.AccountId,
        LedgerAccountId = entry.LedgerAccountId,
        EntryType = entry.EntryType switch
        {
            LedgerEntryType.Debit => LedgerEntryType.Credit,
            LedgerEntryType.Credit => LedgerEntryType.Debit,
            _ => throw new LedgerPostingValidationException(
                "The original transaction contains an invalid ledger entry type.")
        },
        Amount = entry.Amount
    };

    private static Transaction CreateReversalTransaction(Transaction original)
    {
        var reversal = new Transaction
        {
            Id = Guid.NewGuid(),
            OriginalTransactionId = original.Id,
            Amount = original.Amount,
            Status = TransactionStatus.Pending,
            Description = $"Reversal of transaction {original.Id}"
        };

        switch (original.Type)
        {
            case TransactionType.Deposit:
                reversal.Type = TransactionType.Withdrawal;
                reversal.SourceAccountId = original.DestinationAccountId
                    ?? throw new LedgerPostingValidationException(
                        "The original deposit has no destination account.");
                break;

            case TransactionType.Withdrawal:
                reversal.Type = TransactionType.Deposit;
                reversal.DestinationAccountId = original.SourceAccountId
                    ?? throw new LedgerPostingValidationException(
                        "The original withdrawal has no source account.");
                break;

            case TransactionType.Transfer:
                reversal.Type = TransactionType.Transfer;
                reversal.SourceAccountId = original.DestinationAccountId
                    ?? throw new LedgerPostingValidationException(
                        "The original transfer has no destination account.");
                reversal.DestinationAccountId = original.SourceAccountId
                    ?? throw new LedgerPostingValidationException(
                        "The original transfer has no source account.");
                break;

            default:
                throw new LedgerPostingValidationException(
                    "The original transaction has an unsupported type.");
        }

        return reversal;
    }

    private bool IsOriginalTransactionConflict(DbUpdateException exception)
    {
        if (_context.Database.IsNpgsql())
        {
            return FindInnerException<PostgresException>(exception) is
            {
                SqlState: PostgresErrorCodes.UniqueViolation,
                ConstraintName: OriginalTransactionIndexName
            };
        }

        if (_context.Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite")
        {
            var sqliteException = FindInnerException<DbException>(exception);
            return sqliteException?.Message.Contains(
                "Transactions.OriginalTransactionId",
                StringComparison.Ordinal) == true
                && sqliteException.Message.Contains(
                    "UNIQUE constraint failed",
                    StringComparison.Ordinal);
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
