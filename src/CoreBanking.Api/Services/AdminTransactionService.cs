using CoreBanking.Api.Data;
using CoreBanking.Api.DTOs;
using CoreBanking.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace CoreBanking.Api.Services;

public sealed class AdminTransactionService
{
    private readonly ApplicationDbContext _context;

    public AdminTransactionService(ApplicationDbContext context)
    {
        _context = context;
    }

    public async Task<AdminTransactionListResponseDto> GetTransactionsAsync(
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        var transactions = _context.Transactions.AsNoTracking();
        var totalCount = await transactions.CountAsync(cancellationToken);
        var offset = (int)((long)(page - 1) * pageSize);

        var items = await transactions
            .OrderByDescending(transaction => transaction.CreatedAt)
            .ThenByDescending(transaction => transaction.Id)
            .Skip(offset)
            .Take(pageSize)
            .Select(transaction => new AdminTransactionDto
            {
                Id = transaction.Id,
                SourceAccountId = transaction.SourceAccountId,
                DestinationAccountId = transaction.DestinationAccountId,
                Amount = transaction.Amount,
                Currency = transaction.Type == TransactionType.Deposit
                    ? transaction.DestinationAccount!.Currency
                    : transaction.SourceAccount!.Currency,
                Type = transaction.Type,
                Status = transaction.Status,
                Description = transaction.Description,
                CreatedAt = transaction.CreatedAt
            })
            .ToListAsync(cancellationToken);

        return new AdminTransactionListResponseDto
        {
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize,
            Items = items
        };
    }

    public async Task<AdminTransactionDetailsDto?> GetTransactionAsync(
        Guid transactionId,
        CancellationToken cancellationToken = default)
    {
        var transaction = await _context.Transactions
            .AsNoTracking()
            .Where(item => item.Id == transactionId)
            .Select(item => new
            {
                item.Id,
                item.SourceAccountId,
                item.DestinationAccountId,
                item.Amount,
                Currency = item.Type == TransactionType.Deposit
                    ? item.DestinationAccount!.Currency
                    : item.SourceAccount!.Currency,
                item.Type,
                item.Status,
                item.Description,
                item.CreatedAt
            })
            .SingleOrDefaultAsync(cancellationToken);

        if (transaction is null)
        {
            return null;
        }

        var ledgerEntries = await _context.LedgerEntries
            .AsNoTracking()
            .Where(entry => entry.TransactionId == transactionId)
            .OrderBy(entry => entry.CreatedAt)
            .ThenBy(entry => entry.Id)
            .Select(entry => new AdminLedgerEntryDto
            {
                Id = entry.Id,
                AccountId = entry.AccountId,
                LedgerAccountId = entry.LedgerAccountId,
                EntryType = entry.EntryType,
                Amount = entry.Amount,
                BalanceAfter = entry.BalanceAfter,
                CreatedAt = entry.CreatedAt
            })
            .ToListAsync(cancellationToken);

        return new AdminTransactionDetailsDto
        {
            Id = transaction.Id,
            SourceAccountId = transaction.SourceAccountId,
            DestinationAccountId = transaction.DestinationAccountId,
            Amount = transaction.Amount,
            Currency = transaction.Currency,
            Type = transaction.Type,
            Status = transaction.Status,
            Description = transaction.Description,
            CreatedAt = transaction.CreatedAt,
            LedgerEntries = ledgerEntries
        };
    }
}
