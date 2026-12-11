using System.Data;
using CoreBanking.Api.Data;
using CoreBanking.Api.DTOs;
using CoreBanking.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace CoreBanking.Api.Services;

public sealed class TransactionReconciliationService
{
    private readonly ApplicationDbContext _context;

    public TransactionReconciliationService(ApplicationDbContext context)
    {
        _context = context;
    }

    public async Task<TransactionReconciliationReportDto> ReconcileAsync(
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

        var transactions = await _context.Transactions
            .AsNoTracking()
            .OrderBy(transaction => transaction.Id)
            .Select(transaction => new TransactionSnapshot(
                transaction.Id,
                transaction.OriginalTransactionId,
                transaction.SourceAccountId,
                transaction.DestinationAccountId,
                transaction.SourceAccount == null
                    ? null
                    : transaction.SourceAccount.Currency,
                transaction.DestinationAccount == null
                    ? null
                    : transaction.DestinationAccount.Currency,
                transaction.Amount,
                transaction.Type,
                transaction.Status))
            .ToListAsync(cancellationToken);
        var totals = await _context.LedgerEntries
            .AsNoTracking()
            .GroupBy(entry => entry.TransactionId)
            .Select(group => new TransactionLedgerTotals(
                group.Key,
                group.Count(),
                group.Sum(entry =>
                    entry.EntryType == LedgerEntryType.Debit ? entry.Amount : 0L),
                group.Sum(entry =>
                    entry.EntryType == LedgerEntryType.Credit ? entry.Amount : 0L)))
            .ToListAsync(cancellationToken);
        var ledgerLines = await _context.LedgerEntries
            .AsNoTracking()
            .GroupBy(entry => new
            {
                entry.TransactionId,
                entry.AccountId,
                entry.LedgerAccountId,
                entry.EntryType
            })
            .Select(group => new LedgerLineSummary(
                group.Key.TransactionId,
                group.Key.AccountId,
                group.Key.LedgerAccountId,
                group.Key.EntryType,
                group.Count(),
                group.Sum(entry => entry.Amount)))
            .ToListAsync(cancellationToken);
        var ledgerAccounts = await _context.LedgerAccounts
            .AsNoTracking()
            .Select(account => new LedgerAccountSnapshot(
                account.Id,
                account.AccountType,
                account.Currency))
            .ToDictionaryAsync(account => account.Id, cancellationToken);

        await snapshot.CommitAsync(cancellationToken);

        var transactionsById = transactions.ToDictionary(transaction => transaction.Id);
        var totalsByTransactionId = totals.ToDictionary(total => total.TransactionId);
        var linesByTransactionId = ledgerLines
            .GroupBy(line => line.TransactionId)
            .ToDictionary(group => group.Key, group => group.ToArray());
        var anomalies = new List<TransactionReconciliationAnomalyDto>();

        foreach (var transaction in transactions)
        {
            var transactionTotals = totalsByTransactionId.GetValueOrDefault(transaction.Id);
            var lines = linesByTransactionId.GetValueOrDefault(transaction.Id) ?? [];
            var debitCreditDifference = checked(
                transactionTotals.DebitTotal - transactionTotals.CreditTotal);

            var invalidReferences = GetInvalidAccountReferenceDescription(transaction);
            if (invalidReferences is not null)
            {
                AddAnomaly(
                    anomalies,
                    transaction,
                    transactionTotals,
                    debitCreditDifference,
                    "InvalidAccountReferences",
                    invalidReferences,
                    transaction.Amount);
            }

            if (transaction.Status is not (
                    TransactionStatus.Pending
                    or TransactionStatus.Completed
                    or TransactionStatus.Failed))
            {
                AddAnomaly(
                    anomalies,
                    transaction,
                    transactionTotals,
                    debitCreditDifference,
                    "InvalidTransactionStatus",
                    "The transaction has an unsupported status value.");
            }
            else if (transaction.Status == TransactionStatus.Completed
                && transactionTotals.EntryCount == 0)
            {
                AddAnomaly(
                    anomalies,
                    transaction,
                    transactionTotals,
                    debitCreditDifference,
                    "CompletedWithoutLedgerEntries",
                    "A completed transaction has no ledger entries.",
                    transaction.Amount);
            }
            else if (transaction.Status != TransactionStatus.Completed
                && transactionTotals.EntryCount > 0)
            {
                AddAnomaly(
                    anomalies,
                    transaction,
                    transactionTotals,
                    debitCreditDifference,
                    "StatusLedgerMismatch",
                    "A non-completed transaction has committed ledger entries.",
                    transaction.Amount);
            }

            if (transactionTotals.EntryCount > 0)
            {
                if (transactionTotals.DebitTotal != transactionTotals.CreditTotal)
                {
                    AddAnomaly(
                        anomalies,
                        transaction,
                        transactionTotals,
                        debitCreditDifference,
                        "UnbalancedJournal",
                        "The transaction's debit total does not equal its credit total.",
                        transaction.Amount);
                }

                if (transactionTotals.DebitTotal != transaction.Amount
                    || transactionTotals.CreditTotal != transaction.Amount)
                {
                    AddAnomaly(
                        anomalies,
                        transaction,
                        transactionTotals,
                        debitCreditDifference,
                        "TransactionAmountMismatch",
                        "Each journal side must total the transaction amount.",
                        transaction.Amount);
                }

                if (!HasValidLedgerRelationships(transaction, lines, ledgerAccounts))
                {
                    AddAnomaly(
                        anomalies,
                        transaction,
                        transactionTotals,
                        debitCreditDifference,
                        "LedgerAccountRelationshipMismatch",
                        "One or more ledger entries reference an account or entry type inconsistent with the transaction.",
                        transaction.Amount);
                }
            }

            if (transaction.OriginalTransactionId is Guid originalTransactionId)
            {
                var invalidReversalReasons = GetInvalidReversalReasons(
                    transaction,
                    transactionsById,
                    totalsByTransactionId,
                    linesByTransactionId);
                if (invalidReversalReasons.Count > 0)
                {
                    AddAnomaly(
                        anomalies,
                        transaction,
                        transactionTotals,
                        debitCreditDifference,
                        "InvalidReversalRelationship",
                        string.Join(" ", invalidReversalReasons),
                        transaction.Amount);
                }
            }
        }

        return new TransactionReconciliationReportDto
        {
            ReconciliationTimestampUtc = DateTimeOffset.UtcNow,
            TransactionsChecked = transactions.Count,
            TransactionsWithAnomalies = anomalies
                .Select(anomaly => anomaly.TransactionId)
                .Distinct()
                .Count(),
            TotalAnomalyCount = anomalies.Count,
            Anomalies = anomalies
        };
    }

    private static string? GetInvalidAccountReferenceDescription(
        TransactionSnapshot transaction) =>
        transaction.Type switch
        {
            TransactionType.Deposit
                when transaction.SourceAccountId is null
                    && transaction.DestinationAccountId is not null
                    && transaction.DestinationCurrency is not null => null,
            TransactionType.Withdrawal
                when transaction.SourceAccountId is not null
                    && transaction.DestinationAccountId is null
                    && transaction.SourceCurrency is not null => null,
            TransactionType.Transfer
                when transaction.SourceAccountId is not null
                    && transaction.DestinationAccountId is not null
                    && transaction.SourceAccountId != transaction.DestinationAccountId
                    && transaction.SourceCurrency is not null
                    && transaction.DestinationCurrency is not null
                    && string.Equals(
                        transaction.SourceCurrency,
                        transaction.DestinationCurrency,
                        StringComparison.Ordinal) => null,
            TransactionType.Transfer
                when transaction.SourceCurrency is not null
                    && transaction.DestinationCurrency is not null
                    && !string.Equals(
                        transaction.SourceCurrency,
                        transaction.DestinationCurrency,
                        StringComparison.Ordinal) =>
                "A transfer references accounts with different currencies.",
            TransactionType.Deposit or TransactionType.Withdrawal or TransactionType.Transfer =>
                "The source or destination account references do not match the transaction type.",
            _ => "The transaction has an unsupported type."
        };

    private static bool HasValidLedgerRelationships(
        TransactionSnapshot transaction,
        IReadOnlyCollection<LedgerLineSummary> lines,
        IReadOnlyDictionary<Guid, LedgerAccountSnapshot> ledgerAccounts)
    {
        var hasExpectedCustomerEntry = false;
        var hasExpectedInternalEntry = false;
        var hasSourceDebit = false;
        var hasDestinationCredit = false;

        foreach (var line in lines)
        {
            if (line.EntryType is not (LedgerEntryType.Debit or LedgerEntryType.Credit))
            {
                return false;
            }

            if (line.AccountId is Guid customerAccountId)
            {
                switch (transaction.Type)
                {
                    case TransactionType.Deposit
                        when customerAccountId == transaction.DestinationAccountId
                            && line.EntryType == LedgerEntryType.Credit:
                        hasExpectedCustomerEntry = true;
                        break;
                    case TransactionType.Withdrawal
                        when customerAccountId == transaction.SourceAccountId
                            && line.EntryType == LedgerEntryType.Debit:
                        hasExpectedCustomerEntry = true;
                        break;
                    case TransactionType.Transfer
                        when customerAccountId == transaction.SourceAccountId
                            && line.EntryType == LedgerEntryType.Debit:
                        hasSourceDebit = true;
                        break;
                    case TransactionType.Transfer
                        when customerAccountId == transaction.DestinationAccountId
                            && line.EntryType == LedgerEntryType.Credit:
                        hasDestinationCredit = true;
                        break;
                    default:
                        return false;
                }

                continue;
            }

            if (line.LedgerAccountId is not Guid ledgerAccountId
                || !ledgerAccounts.TryGetValue(ledgerAccountId, out var ledgerAccount)
                || ledgerAccount.AccountType != LedgerAccountType.Asset)
            {
                return false;
            }

            (LedgerEntryType? expectedEntryType, string? expectedCurrency) =
                transaction.Type switch
            {
                TransactionType.Deposit =>
                    ((LedgerEntryType?)LedgerEntryType.Debit, transaction.DestinationCurrency),
                TransactionType.Withdrawal =>
                    ((LedgerEntryType?)LedgerEntryType.Credit, transaction.SourceCurrency),
                _ => ((LedgerEntryType?)null, null)
            };
            if (expectedEntryType is null
                || line.EntryType != expectedEntryType
                || expectedCurrency is null
                || !string.Equals(
                    ledgerAccount.Currency,
                    expectedCurrency,
                    StringComparison.Ordinal))
            {
                return false;
            }

            hasExpectedInternalEntry = true;
        }

        return transaction.Type switch
        {
            TransactionType.Deposit or TransactionType.Withdrawal =>
                hasExpectedCustomerEntry && hasExpectedInternalEntry,
            TransactionType.Transfer => hasSourceDebit && hasDestinationCredit,
            _ => false
        };
    }

    private static List<string> GetInvalidReversalReasons(
        TransactionSnapshot reversal,
        IReadOnlyDictionary<Guid, TransactionSnapshot> transactionsById,
        IReadOnlyDictionary<Guid, TransactionLedgerTotals> totalsByTransactionId,
        IReadOnlyDictionary<Guid, LedgerLineSummary[]> linesByTransactionId)
    {
        var reasons = new List<string>();
        if (reversal.OriginalTransactionId is not Guid originalId
            || !transactionsById.TryGetValue(originalId, out var original))
        {
            reasons.Add("The referenced original transaction does not exist.");
            return reasons;
        }

        if (original.OriginalTransactionId.HasValue)
        {
            reasons.Add("A reversal cannot reference another reversal as its original.");
        }

        if (original.Status != TransactionStatus.Completed)
        {
            reasons.Add("The original transaction is not completed.");
        }

        if (!TryGetReversalReferences(
                original,
                out var expectedType,
                out var expectedSourceAccountId,
                out var expectedDestinationAccountId)
            || reversal.Type != expectedType
            || reversal.SourceAccountId != expectedSourceAccountId
            || reversal.DestinationAccountId != expectedDestinationAccountId
            || reversal.Amount != original.Amount)
        {
            reasons.Add("The reversal type, account references, or amount do not invert the original transaction.");
        }

        var reversalTotals = totalsByTransactionId.GetValueOrDefault(reversal.Id);
        if (reversal.Status == TransactionStatus.Completed || reversalTotals.EntryCount > 0)
        {
            var originalLines = linesByTransactionId.GetValueOrDefault(original.Id) ?? [];
            var reversalLines = linesByTransactionId.GetValueOrDefault(reversal.Id) ?? [];
            if (!AreInverseJournalsEquivalent(originalLines, reversalLines))
            {
                reasons.Add("The reversal journal is not an exact inverse of the original journal.");
            }
        }

        return reasons;
    }

    private static bool TryGetReversalReferences(
        TransactionSnapshot original,
        out TransactionType type,
        out Guid? sourceAccountId,
        out Guid? destinationAccountId)
    {
        switch (original.Type)
        {
            case TransactionType.Deposit:
                type = TransactionType.Withdrawal;
                sourceAccountId = original.DestinationAccountId;
                destinationAccountId = null;
                return true;
            case TransactionType.Withdrawal:
                type = TransactionType.Deposit;
                sourceAccountId = null;
                destinationAccountId = original.SourceAccountId;
                return true;
            case TransactionType.Transfer:
                type = TransactionType.Transfer;
                sourceAccountId = original.DestinationAccountId;
                destinationAccountId = original.SourceAccountId;
                return true;
            default:
                type = default;
                sourceAccountId = null;
                destinationAccountId = null;
                return false;
        }
    }

    private static bool AreInverseJournalsEquivalent(
        IReadOnlyCollection<LedgerLineSummary> originalLines,
        IReadOnlyCollection<LedgerLineSummary> reversalLines)
    {
        var expectedLines = BuildReversalLineTotals(originalLines, invertEntryTypes: true);
        var actualLines = BuildReversalLineTotals(reversalLines, invertEntryTypes: false);
        return expectedLines is not null
            && actualLines is not null
            && expectedLines.Count == actualLines.Count
            && expectedLines.All(pair =>
                actualLines.TryGetValue(pair.Key, out var totals)
                && totals == pair.Value);
    }

    private static Dictionary<ReversalLineKey, ReversalLineTotals>? BuildReversalLineTotals(
        IEnumerable<LedgerLineSummary> lines,
        bool invertEntryTypes)
    {
        var totals = new Dictionary<ReversalLineKey, ReversalLineTotals>();
        foreach (var line in lines)
        {
            var entryType = line.EntryType switch
            {
                LedgerEntryType.Debit when invertEntryTypes => LedgerEntryType.Credit,
                LedgerEntryType.Credit when invertEntryTypes => LedgerEntryType.Debit,
                LedgerEntryType.Debit or LedgerEntryType.Credit => line.EntryType,
                _ => (LedgerEntryType?)null
            };
            if (entryType is null)
            {
                return null;
            }

            var key = new ReversalLineKey(
                line.AccountId,
                line.LedgerAccountId,
                entryType.Value);
            var previous = totals.GetValueOrDefault(key);
            totals[key] = new ReversalLineTotals(
                checked(previous.EntryCount + line.EntryCount),
                checked(previous.TotalAmount + line.TotalAmount));
        }

        return totals;
    }

    private static void AddAnomaly(
        ICollection<TransactionReconciliationAnomalyDto> anomalies,
        TransactionSnapshot transaction,
        TransactionLedgerTotals totals,
        long debitCreditDifference,
        string category,
        string description,
        long? expectedAmount = null) =>
        anomalies.Add(new TransactionReconciliationAnomalyDto
        {
            TransactionId = transaction.Id,
            TransactionType = transaction.Type,
            TransactionStatus = transaction.Status,
            AnomalyCategory = category,
            Description = description,
            DebitTotal = totals.DebitTotal,
            CreditTotal = totals.CreditTotal,
            DebitCreditDifference = debitCreditDifference,
            ExpectedTransactionAmount = expectedAmount
        });

    private sealed record TransactionSnapshot(
        Guid Id,
        Guid? OriginalTransactionId,
        Guid? SourceAccountId,
        Guid? DestinationAccountId,
        string? SourceCurrency,
        string? DestinationCurrency,
        long Amount,
        TransactionType Type,
        TransactionStatus Status);

    private readonly record struct TransactionLedgerTotals(
        Guid TransactionId,
        int EntryCount,
        long DebitTotal,
        long CreditTotal);

    private sealed record LedgerLineSummary(
        Guid TransactionId,
        Guid? AccountId,
        Guid? LedgerAccountId,
        LedgerEntryType EntryType,
        int EntryCount,
        long TotalAmount);

    private sealed record LedgerAccountSnapshot(
        Guid Id,
        LedgerAccountType AccountType,
        string Currency);

    private readonly record struct ReversalLineKey(
        Guid? AccountId,
        Guid? LedgerAccountId,
        LedgerEntryType EntryType);

    private readonly record struct ReversalLineTotals(int EntryCount, long TotalAmount);
}
