using CoreBanking.Api.Data;
using CoreBanking.Api.DTOs;
using CoreBanking.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace CoreBanking.Api.Services;

public sealed class TransactionHistoryService
{
    private readonly ApplicationDbContext _context;

    public TransactionHistoryService(ApplicationDbContext context)
    {
        _context = context;
    }

    public async Task<TransactionHistoryResponseDto> GetForCustomerAsync(
        Guid customerId,
        int page,
        int pageSize,
        Guid? accountId,
        TransactionType? transactionType,
        TransactionStatus? transactionStatus,
        DateTimeOffset? fromDateUtc,
        DateTimeOffset? toDateExclusiveUtc,
        CancellationToken cancellationToken = default)
    {
        if (page < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(page));
        }

        if (pageSize is < 1 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(pageSize));
        }

        var offset = (long)(page - 1) * pageSize;
        if (offset > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(page));
        }

        var transactions = GetTransactionsForCustomer(customerId);

        if (accountId is { } requestedAccountId)
        {
            transactions = transactions.Where(transaction =>
                (transaction.SourceAccountId == requestedAccountId
                    && transaction.SourceAccount != null
                    && transaction.SourceAccount.UserId == customerId)
                || (transaction.DestinationAccountId == requestedAccountId
                    && transaction.DestinationAccount != null
                    && transaction.DestinationAccount.UserId == customerId));
        }

        if (transactionType is { } type)
        {
            transactions = transactions.Where(transaction => transaction.Type == type);
        }

        if (transactionStatus is { } status)
        {
            transactions = transactions.Where(transaction => transaction.Status == status);
        }

        if (fromDateUtc is { } from)
        {
            transactions = transactions.Where(transaction => transaction.CreatedAt >= from);
        }

        if (toDateExclusiveUtc is { } to)
        {
            transactions = transactions.Where(transaction => transaction.CreatedAt < to);
        }

        var totalCount = await transactions.CountAsync(cancellationToken);

        var items = await transactions
            .OrderByDescending(transaction => transaction.CreatedAt)
            .ThenByDescending(transaction => transaction.Id)
            .Skip((int)offset)
            .Take(pageSize)
            .Select(transaction => new TransactionHistoryItemDto
            {
                Id = transaction.Id,
                SourceAccountId = transaction.SourceAccountId,
                DestinationAccountId = transaction.DestinationAccountId,
                Amount = transaction.Amount,
                Currency = transaction.SourceAccount != null
                    && transaction.SourceAccount.UserId == customerId
                        ? transaction.SourceAccount.Currency
                        : transaction.DestinationAccount!.Currency,
                TransactionType = transaction.Type,
                TransactionStatus = transaction.Status,
                Description = transaction.Description,
                CreatedAt = transaction.CreatedAt
            })
            .ToListAsync(cancellationToken);

        return new TransactionHistoryResponseDto
        {
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize,
            Items = items
        };
    }

    public Task<TransactionHistoryItemDto?> GetForCustomerByIdAsync(
        Guid customerId,
        Guid transactionId,
        CancellationToken cancellationToken = default) =>
        GetTransactionsForCustomer(customerId)
            .Where(transaction => transaction.Id == transactionId)
            .Select(transaction => new TransactionHistoryItemDto
            {
                Id = transaction.Id,
                SourceAccountId = transaction.SourceAccountId,
                DestinationAccountId = transaction.DestinationAccountId,
                Amount = transaction.Amount,
                Currency = transaction.SourceAccount != null
                    && transaction.SourceAccount.UserId == customerId
                        ? transaction.SourceAccount.Currency
                        : transaction.DestinationAccount!.Currency,
                TransactionType = transaction.Type,
                TransactionStatus = transaction.Status,
                Description = transaction.Description,
                CreatedAt = transaction.CreatedAt
            })
            .SingleOrDefaultAsync(cancellationToken);

    private IQueryable<Transaction> GetTransactionsForCustomer(Guid customerId) =>
        _context.Transactions
            .AsNoTracking()
            .Where(transaction =>
                (transaction.SourceAccount != null
                    && transaction.SourceAccount.UserId == customerId)
                || (transaction.DestinationAccount != null
                    && transaction.DestinationAccount.UserId == customerId));
}
