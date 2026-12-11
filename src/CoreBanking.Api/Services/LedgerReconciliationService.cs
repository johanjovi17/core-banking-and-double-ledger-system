using System.Data;
using CoreBanking.Api.Data;
using CoreBanking.Api.DTOs;
using CoreBanking.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace CoreBanking.Api.Services;

public sealed class LedgerReconciliationService
{
    private readonly ApplicationDbContext _context;

    public LedgerReconciliationService(ApplicationDbContext context)
    {
        _context = context;
    }

    public async Task<LedgerReconciliationReportDto> ReconcileAsync(
        CancellationToken cancellationToken = default)
    {
        var isolationLevel = _context.Database.ProviderName switch
        {
            "Npgsql.EntityFrameworkCore.PostgreSQL" => IsolationLevel.RepeatableRead,
            "Microsoft.EntityFrameworkCore.Sqlite" => IsolationLevel.Serializable,
            _ => IsolationLevel.Serializable
        };
        await using var snapshot = await _context.Database.BeginTransactionAsync(
            isolationLevel,
            cancellationToken);

        var customerAccounts = await _context.Accounts
            .AsNoTracking()
            .OrderBy(account => account.Id)
            .Select(account => new ReconciledAccount(
                account.Id,
                account.Currency,
                account.Balance))
            .ToListAsync(cancellationToken);
        var customerTotals = await _context.LedgerEntries
            .AsNoTracking()
            .Where(entry => entry.AccountId.HasValue)
            .GroupBy(entry => entry.AccountId)
            .Select(group => new LedgerEntryTotals(
                group.Key,
                group.Sum(entry =>
                    entry.EntryType == LedgerEntryType.Credit ? entry.Amount : 0L),
                group.Sum(entry =>
                    entry.EntryType == LedgerEntryType.Debit ? entry.Amount : 0L)))
            .ToListAsync(cancellationToken);

        var internalAccounts = await _context.LedgerAccounts
            .AsNoTracking()
            .OrderBy(account => account.Id)
            .Select(account => new InternalAccount(
                account.Id,
                account.Currency,
                account.Balance,
                account.AccountType))
            .ToListAsync(cancellationToken);
        var internalTotals = await _context.LedgerEntries
            .AsNoTracking()
            .Where(entry => entry.LedgerAccountId.HasValue)
            .GroupBy(entry => entry.LedgerAccountId)
            .Select(group => new LedgerEntryTotals(
                group.Key,
                group.Sum(entry =>
                    entry.EntryType == LedgerEntryType.Credit ? entry.Amount : 0L),
                group.Sum(entry =>
                    entry.EntryType == LedgerEntryType.Debit ? entry.Amount : 0L)))
            .ToListAsync(cancellationToken);

        await snapshot.CommitAsync(cancellationToken);

        var customerTotalsById = ToTotalsDictionary(customerTotals);
        var internalTotalsById = ToTotalsDictionary(internalTotals);
        var discrepancies = new List<LedgerBalanceDiscrepancyDto>();

        foreach (var account in customerAccounts)
        {
            var totals = customerTotalsById.GetValueOrDefault(account.Id);
            var calculatedBalance = checked(totals.Credits - totals.Debits);
            AddDiscrepancy(
                discrepancies,
                "Customer",
                account.Id,
                account.Currency,
                account.Balance,
                calculatedBalance);
        }

        foreach (var account in internalAccounts)
        {
            var totals = internalTotalsById.GetValueOrDefault(account.Id);
            var debitNormal = account.AccountType is LedgerAccountType.Asset
                or LedgerAccountType.Expense;
            var calculatedBalance = debitNormal
                ? checked(totals.Debits - totals.Credits)
                : checked(totals.Credits - totals.Debits);
            AddDiscrepancy(
                discrepancies,
                "Internal Ledger",
                account.Id,
                account.Currency,
                account.Balance,
                calculatedBalance);
        }

        var customerCount = customerAccounts.Count;
        var internalCount = internalAccounts.Count;
        return new LedgerReconciliationReportDto
        {
            ReconciliationTimestampUtc = DateTimeOffset.UtcNow,
            CustomerAccountsChecked = customerCount,
            InternalLedgerAccountsChecked = internalCount,
            TotalAccountsChecked = checked(customerCount + internalCount),
            DiscrepancyCount = discrepancies.Count,
            Discrepancies = discrepancies
        };
    }

    private static Dictionary<Guid, LedgerTotals> ToTotalsDictionary(
        IEnumerable<LedgerEntryTotals> entryTotals) =>
        entryTotals
            .Where(totals => totals.AccountId.HasValue)
            .ToDictionary(
                totals => totals.AccountId!.Value,
                totals => new LedgerTotals(totals.Credits, totals.Debits));

    private static void AddDiscrepancy(
        ICollection<LedgerBalanceDiscrepancyDto> discrepancies,
        string accountCategory,
        Guid accountId,
        string currency,
        long storedBalance,
        long calculatedBalance)
    {
        if (storedBalance != calculatedBalance)
        {
            discrepancies.Add(new LedgerBalanceDiscrepancyDto
            {
                AccountCategory = accountCategory,
                AccountId = accountId,
                Currency = currency,
                StoredBalance = storedBalance,
                CalculatedBalance = calculatedBalance,
                Difference = checked(storedBalance - calculatedBalance)
            });
        }
    }

    private sealed record ReconciledAccount(Guid Id, string Currency, long Balance);

    private sealed record InternalAccount(
        Guid Id,
        string Currency,
        long Balance,
        LedgerAccountType AccountType);

    private sealed record LedgerEntryTotals(Guid? AccountId, long Credits, long Debits);

    private readonly record struct LedgerTotals(long Credits, long Debits);
}
