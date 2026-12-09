using System.Data.Common;
using CoreBanking.Api.Data;
using CoreBanking.Api.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CoreBanking.Api.Services;

public sealed class LedgerPostingService
{
    private const string PostingAnchorIndexName =
        "UX_LedgerEntries_PostingAnchor_TransactionId";

    private readonly ApplicationDbContext _context;

    public LedgerPostingService(ApplicationDbContext context)
    {
        _context = context;
    }

    public async Task PostAsync(
        Guid transactionId,
        IReadOnlyCollection<LedgerPostingLine> postingLines,
        CancellationToken cancellationToken = default)
    {
        await using var databaseTransaction = await _context.Database
            .BeginTransactionAsync(cancellationToken);

        try
        {
            await PostWithinCurrentTransactionAsync(
                transactionId,
                postingLines,
                cancellationToken);
            await databaseTransaction.CommitAsync(cancellationToken);
        }
        catch
        {
            await databaseTransaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    internal async Task PostWithinCurrentTransactionAsync(
        Guid transactionId,
        IReadOnlyCollection<LedgerPostingLine> postingLines,
        CancellationToken cancellationToken = default)
    {
        if (_context.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException(
                "Ledger posting requires an active database transaction.");
        }

        try
        {
            var transaction = await _context.Transactions.SingleOrDefaultAsync(
                candidate => candidate.Id == transactionId,
                cancellationToken);
            if (transaction is null)
            {
                throw new LedgerPostingValidationException("The transaction does not exist.");
            }

            if (transaction.Status == TransactionStatus.Completed
                || await _context.LedgerEntries.AnyAsync(
                    entry => entry.TransactionId == transactionId,
                    cancellationToken))
            {
                throw new LedgerPostingConflictException(
                    "The transaction has already been posted.");
            }

            if (transaction.Status != TransactionStatus.Pending)
            {
                throw new LedgerPostingValidationException(
                    "Only pending transactions can be posted.");
            }

            var lines = postingLines.ToArray();
            ValidateLines(lines);

            var customerAccountIds = lines
                .Where(line => line.AccountId.HasValue)
                .Select(line => line.AccountId!.Value)
                .Distinct()
                .ToArray();
            var ledgerAccountIds = lines
                .Where(line => line.LedgerAccountId.HasValue)
                .Select(line => line.LedgerAccountId!.Value)
                .Distinct()
                .ToArray();

            var accounts = await _context.Accounts
                .Where(account => customerAccountIds.Contains(account.Id))
                .ToDictionaryAsync(account => account.Id, cancellationToken);
            var ledgerAccounts = await _context.LedgerAccounts
                .Where(account => ledgerAccountIds.Contains(account.Id))
                .ToDictionaryAsync(account => account.Id, cancellationToken);

            if (accounts.Count != customerAccountIds.Length)
            {
                throw new LedgerPostingValidationException(
                    "A referenced customer account does not exist.");
            }

            if (ledgerAccounts.Count != ledgerAccountIds.Length)
            {
                throw new LedgerPostingValidationException(
                    "A referenced internal ledger account does not exist.");
            }

            if (accounts.Values.Any(account => account.Status != AccountStatus.Active))
            {
                throw new LedgerPostingValidationException(
                    "Frozen customer accounts cannot be posted.");
            }

            if (ledgerAccounts.Values.Any(account => !account.IsActive))
            {
                throw new LedgerPostingValidationException(
                    "Inactive internal ledger accounts cannot be posted.");
            }

            var currencies = accounts.Values.Select(account => account.Currency)
                .Concat(ledgerAccounts.Values.Select(account => account.Currency))
                .Distinct(StringComparer.Ordinal)
                .Take(2)
                .Count();
            if (currencies != 1)
            {
                throw new LedgerPostingValidationException(
                    "All posting lines must use the same currency.");
            }

            ValidateBalanced(lines);
            ValidateSufficientCustomerBalances(lines, accounts);
            ValidateSufficientAssetBalances(lines, ledgerAccounts);
            ApplyPosting(lines, accounts, ledgerAccounts, transaction);

            await _context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException exception)
        {
            throw new LedgerPostingConflictException(
                "The transaction or an account changed during posting. Retry with current data.",
                exception);
        }
        catch (OverflowException)
        {
            throw new LedgerPostingValidationException(
                "Posting balances exceed the supported monetary range.");
        }
        catch (DbUpdateException exception) when (IsPostingAnchorConflict(exception))
        {
            throw new LedgerPostingConflictException(
                "The transaction has already been posted.",
                exception);
        }
    }

    private static void ValidateLines(IReadOnlyCollection<LedgerPostingLine> lines)
    {
        if (lines.Count < 2)
        {
            throw new LedgerPostingValidationException(
                "A posting must contain at least two lines.");
        }

        foreach (var line in lines)
        {
            if (line.Amount <= 0)
            {
                throw new LedgerPostingValidationException(
                    "Every posting amount must be greater than zero.");
            }

            if (line.EntryType is not (LedgerEntryType.Debit or LedgerEntryType.Credit))
            {
                throw new LedgerPostingValidationException(
                    "Every posting line must be a debit or credit.");
            }

            if (line.AccountId.HasValue == line.LedgerAccountId.HasValue)
            {
                throw new LedgerPostingValidationException(
                    "Each posting line must reference exactly one account.");
            }
        }
    }

    private static void ValidateBalanced(IReadOnlyCollection<LedgerPostingLine> lines)
    {
        long debits = 0;
        long credits = 0;
        try
        {
            foreach (var line in lines)
            {
                if (line.EntryType == LedgerEntryType.Debit)
                {
                    debits = checked(debits + line.Amount);
                }
                else
                {
                    credits = checked(credits + line.Amount);
                }
            }
        }
        catch (OverflowException)
        {
            throw new LedgerPostingValidationException(
                "Posting totals exceed the supported monetary range.");
        }

        if (debits != credits)
        {
            throw new LedgerPostingValidationException(
                "Total debits must equal total credits.");
        }
    }

    private static void ValidateSufficientCustomerBalances(
        IReadOnlyCollection<LedgerPostingLine> lines,
        IReadOnlyDictionary<Guid, Account> accounts)
    {
        try
        {
            foreach (var accountLines in lines
                         .Where(line => line.AccountId.HasValue
                             && line.EntryType == LedgerEntryType.Debit)
                         .GroupBy(line => line.AccountId!.Value))
            {
                var requiredBalance = accountLines.Aggregate(
                    0L,
                    (total, line) => checked(total + line.Amount));
                if (accounts[accountLines.Key].Balance < requiredBalance)
                {
                    throw new LedgerPostingValidationException(
                        "A customer account has insufficient balance.");
                }
            }
        }
        catch (OverflowException)
        {
            throw new LedgerPostingValidationException(
                "Customer debit total exceeds the supported monetary range.");
        }
    }

    private static void ValidateSufficientAssetBalances(
        IReadOnlyCollection<LedgerPostingLine> lines,
        IReadOnlyDictionary<Guid, LedgerAccount> ledgerAccounts)
    {
        try
        {
            foreach (var accountLines in lines
                         .Where(line => line.LedgerAccountId.HasValue)
                         .GroupBy(line => line.LedgerAccountId!.Value))
            {
                var account = ledgerAccounts[accountLines.Key];
                if (account.AccountType != LedgerAccountType.Asset)
                {
                    continue;
                }

                var totalCredits = accountLines
                    .Where(line => line.EntryType == LedgerEntryType.Credit)
                    .Aggregate(
                        0L,
                        (total, line) => checked(total + line.Amount));
                var totalDebits = accountLines
                    .Where(line => line.EntryType == LedgerEntryType.Debit)
                    .Aggregate(
                        0L,
                        (total, line) => checked(total + line.Amount));
                var netDecrease = checked(totalCredits - totalDebits);
                var resultingBalance = checked(account.Balance - netDecrease);
                if (resultingBalance < 0)
                {
                    throw new LedgerPostingValidationException(
                        "An internal Asset account has insufficient balance.");
                }
            }
        }
        catch (OverflowException)
        {
            throw new LedgerPostingValidationException(
                "Internal Asset balance change exceeds the supported monetary range.");
        }
    }

    private void ApplyPosting(
        IReadOnlyList<LedgerPostingLine> lines,
        IReadOnlyDictionary<Guid, Account> accounts,
        IReadOnlyDictionary<Guid, LedgerAccount> ledgerAccounts,
        Transaction transaction)
    {
        var orderedLines = OrderAssetPostingLines(lines, ledgerAccounts);
        var customerBalances = accounts.ToDictionary(pair => pair.Key, pair => pair.Value.Balance);
        var internalBalances = ledgerAccounts.ToDictionary(pair => pair.Key, pair => pair.Value.Balance);
        var now = DateTimeOffset.UtcNow;
        var entries = new List<LedgerEntry>(lines.Count);

        foreach (var (line, originalIndex) in orderedLines)
        {
            long balanceAfter;
            if (line.AccountId is Guid accountId)
            {
                var delta = line.EntryType == LedgerEntryType.Credit
                    ? line.Amount
                    : -line.Amount;
                balanceAfter = customerBalances[accountId] = checked(
                    customerBalances[accountId] + delta);
            }
            else
            {
                var ledgerAccountId = line.LedgerAccountId!.Value;
                var accountType = ledgerAccounts[ledgerAccountId].AccountType;
                var debitIncreasesBalance = accountType is LedgerAccountType.Asset
                    or LedgerAccountType.Expense;
                var increasesBalance = line.EntryType == LedgerEntryType.Debit
                    ? debitIncreasesBalance
                    : !debitIncreasesBalance;
                var delta = increasesBalance ? line.Amount : -line.Amount;
                balanceAfter = internalBalances[ledgerAccountId] = checked(
                    internalBalances[ledgerAccountId] + delta);
            }

            entries.Add(new LedgerEntry
            {
                Id = Guid.NewGuid(),
                TransactionId = transaction.Id,
                AccountId = line.AccountId,
                LedgerAccountId = line.LedgerAccountId,
                EntryType = line.EntryType,
                Amount = line.Amount,
                BalanceAfter = balanceAfter,
                CreatedAt = now,
                IsPostingAnchor = originalIndex == 0
            });
        }

        var customerVersions = accounts.ToDictionary(
            pair => pair.Key,
            pair => checked(pair.Value.Version + 1));
        var internalVersions = ledgerAccounts.ToDictionary(
            pair => pair.Key,
            pair => checked(pair.Value.Version + 1));

        foreach (var (accountId, account) in accounts)
        {
            account.Balance = customerBalances[accountId];
            account.Version = customerVersions[accountId];
        }

        foreach (var (accountId, account) in ledgerAccounts)
        {
            account.Balance = internalBalances[accountId];
            account.Version = internalVersions[accountId];
        }

        _context.LedgerEntries.AddRange(entries);
        transaction.Status = TransactionStatus.Completed;
    }

    private static (LedgerPostingLine Line, int OriginalIndex)[] OrderAssetPostingLines(
        IReadOnlyList<LedgerPostingLine> lines,
        IReadOnlyDictionary<Guid, LedgerAccount> ledgerAccounts)
    {
        var orderedLines = new List<(LedgerPostingLine Line, int OriginalIndex)>(lines.Count);
        var included = new bool[lines.Count];

        for (var index = 0; index < lines.Count; index++)
        {
            if (included[index])
            {
                continue;
            }

            var line = lines[index];
            if (line.LedgerAccountId is Guid ledgerAccountId
                && line.EntryType == LedgerEntryType.Credit
                && ledgerAccounts[ledgerAccountId].AccountType == LedgerAccountType.Asset)
            {
                for (var candidateIndex = index + 1;
                     candidateIndex < lines.Count;
                     candidateIndex++)
                {
                    var candidate = lines[candidateIndex];
                    if (!included[candidateIndex]
                        && candidate.LedgerAccountId == ledgerAccountId
                        && candidate.EntryType == LedgerEntryType.Debit)
                    {
                        orderedLines.Add((candidate, candidateIndex));
                        included[candidateIndex] = true;
                    }
                }
            }

            orderedLines.Add((line, index));
            included[index] = true;
        }

        return orderedLines.ToArray();
    }

    private bool IsPostingAnchorConflict(DbUpdateException exception)
    {
        if (_context.Database.IsNpgsql())
        {
            return FindInnerException<PostgresException>(exception) is
            {
                SqlState: PostgresErrorCodes.UniqueViolation,
                ConstraintName: PostingAnchorIndexName
            };
        }

        if (_context.Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite")
        {
            var sqliteException = FindInnerException<DbException>(exception);
            return sqliteException?.Message.Contains(
                "LedgerEntries.TransactionId",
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
