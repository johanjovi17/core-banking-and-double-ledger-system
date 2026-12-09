using CoreBanking.Api.Data;
using CoreBanking.Api.Models;
using CoreBanking.Api.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace CoreBanking.Api.Tests;

public sealed class TransactionReversalServiceTests
{
    private static readonly Guid CustomerAccountAId =
        Guid.Parse("60000000-0000-0000-0000-000000000001");

    private static readonly Guid CustomerAccountBId =
        Guid.Parse("60000000-0000-0000-0000-000000000002");

    private static readonly Guid FrozenCustomerAccountId =
        Guid.Parse("60000000-0000-0000-0000-000000000003");

    private static readonly Guid CashLedgerAccountId =
        Guid.Parse("70000000-0000-0000-0000-000000000001");

    private static readonly Guid UsdLedgerAccountId =
        Guid.Parse("70000000-0000-0000-0000-000000000002");

    [Fact]
    public async Task Deposit_reversal_creates_inverse_entries_and_preserves_original()
    {
        await AssertSuccessfulReversalAsync(
            TransactionType.Deposit,
            TransactionType.Withdrawal,
            CustomerAccountAId,
            null);
    }

    [Fact]
    public async Task Withdrawal_reversal_creates_inverse_entries_and_preserves_original()
    {
        await AssertSuccessfulReversalAsync(
            TransactionType.Withdrawal,
            TransactionType.Deposit,
            null,
            CustomerAccountAId);
    }

    [Fact]
    public async Task Transfer_reversal_swaps_accounts_and_creates_inverse_entries()
    {
        await AssertSuccessfulReversalAsync(
            TransactionType.Transfer,
            TransactionType.Transfer,
            CustomerAccountBId,
            CustomerAccountAId);
    }

    [Fact]
    public async Task Model_configures_filtered_unique_original_transaction_index()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using var context = database.CreateContext();
        var entity = context.Model.FindEntityType(typeof(Transaction));
        Assert.NotNull(entity);

        var index = Assert.Single(
            entity.GetIndexes(),
            candidate => candidate.Properties.Select(property => property.Name)
                .SequenceEqual([nameof(Transaction.OriginalTransactionId)]));

        Assert.True(index.IsUnique);
        Assert.Equal("UX_Transactions_OriginalTransactionId", index.GetDatabaseName());
        Assert.Equal(
            "\"OriginalTransactionId\" IS NOT NULL",
            index.GetFilter());
    }

    [Fact]
    public async Task Database_rejects_duplicate_original_transaction_references()
    {
        await using var database = await TestDatabase.CreateAsync();
        var originalTransactionId =
            await database.CreateAndPostOriginalAsync(TransactionType.Deposit);

        await using var context = database.CreateContext();
        context.Transactions.AddRange(
            CreateReversalTransaction(originalTransactionId),
            CreateReversalTransaction(originalTransactionId));

        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        context.ChangeTracker.Clear();
        Assert.Empty(await context.Transactions
            .Where(transaction => transaction.OriginalTransactionId == originalTransactionId)
            .ToListAsync());
    }

    [Fact]
    public async Task Completed_transaction_can_only_be_reversed_once()
    {
        await using var database = await TestDatabase.CreateAsync();
        var originalTransactionId =
            await database.CreateAndPostOriginalAsync(TransactionType.Deposit);

        await ReverseAsync(database, originalTransactionId);
        await using (var context = database.CreateContext())
        {
            await Assert.ThrowsAsync<LedgerPostingConflictException>(() =>
                new TransactionReversalService(context, new LedgerPostingService(context))
                    .ReverseAsync(originalTransactionId));
        }

        await using var verificationContext = database.CreateContext();
        Assert.Equal(
            1,
            await verificationContext.Transactions.CountAsync(
                transaction => transaction.OriginalTransactionId == originalTransactionId));
    }

    [Fact]
    public async Task Reversal_transaction_cannot_itself_be_reversed()
    {
        await using var database = await TestDatabase.CreateAsync();
        var originalTransactionId =
            await database.CreateAndPostOriginalAsync(TransactionType.Deposit);
        var reversalTransactionId = await ReverseAsync(database, originalTransactionId);

        await using var context = database.CreateContext();
        await Assert.ThrowsAsync<LedgerPostingValidationException>(() =>
            new TransactionReversalService(context, new LedgerPostingService(context))
                .ReverseAsync(reversalTransactionId));

        Assert.Empty(await context.Transactions
            .Where(transaction => transaction.OriginalTransactionId == reversalTransactionId)
            .ToListAsync());
    }

    [Theory]
    [InlineData(TransactionStatus.Pending)]
    [InlineData(TransactionStatus.Failed)]
    public async Task Non_completed_transaction_cannot_be_reversed(TransactionStatus status)
    {
        await using var database = await TestDatabase.CreateAsync();
        var transactionId = await database.CreateUnpostedTransactionAsync(
            TransactionType.Deposit,
            status);

        await using var context = database.CreateContext();
        await Assert.ThrowsAsync<LedgerPostingValidationException>(() =>
            new TransactionReversalService(context, new LedgerPostingService(context))
                .ReverseAsync(transactionId));
        Assert.Empty(await context.Transactions
            .Where(transaction => transaction.OriginalTransactionId == transactionId)
            .ToListAsync());
    }

    [Fact]
    public async Task Completed_transaction_without_ledger_entries_cannot_be_reversed()
    {
        await using var database = await TestDatabase.CreateAsync();
        var transactionId = await database.CreateUnpostedTransactionAsync(
            TransactionType.Deposit,
            TransactionStatus.Completed);

        await using var context = database.CreateContext();
        await Assert.ThrowsAsync<LedgerPostingValidationException>(() =>
            new TransactionReversalService(context, new LedgerPostingService(context))
                .ReverseAsync(transactionId));
        Assert.Empty(await context.Transactions
            .Where(transaction => transaction.OriginalTransactionId == transactionId)
            .ToListAsync());
    }

    [Fact]
    public async Task Insufficient_customer_balance_rolls_back_reversal()
    {
        await using var database = await TestDatabase.CreateAsync();
        var originalTransactionId =
            await database.CreateAndPostOriginalAsync(TransactionType.Deposit);
        await database.SetCustomerBalanceAsync(CustomerAccountAId, 0);

        await using var context = database.CreateContext();
        await Assert.ThrowsAsync<LedgerPostingValidationException>(() =>
            new TransactionReversalService(context, new LedgerPostingService(context))
                .ReverseAsync(originalTransactionId));

        await AssertReversalWasRolledBackAsync(
            database,
            originalTransactionId,
            expectedCustomerBalance: 0);
        await using var verificationContext = database.CreateContext();
        Assert.Equal(
            0L,
            (await verificationContext.Accounts.SingleAsync(
                account => account.Id == CustomerAccountAId)).Balance);
    }

    [Fact]
    public async Task Frozen_customer_account_rolls_back_reversal()
    {
        await using var database = await TestDatabase.CreateAsync();
        var originalTransactionId =
            await database.CreateAndPostOriginalAsync(TransactionType.Deposit);
        await database.SetCustomerStatusAsync(CustomerAccountAId, AccountStatus.Frozen);

        await using var context = database.CreateContext();
        await Assert.ThrowsAsync<LedgerPostingValidationException>(() =>
            new TransactionReversalService(context, new LedgerPostingService(context))
                .ReverseAsync(originalTransactionId));

        await AssertReversalWasRolledBackAsync(database, originalTransactionId);
    }

    [Fact]
    public async Task Inactive_internal_ledger_account_rolls_back_reversal()
    {
        await using var database = await TestDatabase.CreateAsync();
        var originalTransactionId =
            await database.CreateAndPostOriginalAsync(TransactionType.Deposit);
        await database.SetLedgerAccountActiveAsync(CashLedgerAccountId, false);

        await using var context = database.CreateContext();
        await Assert.ThrowsAsync<LedgerPostingValidationException>(() =>
            new TransactionReversalService(context, new LedgerPostingService(context))
                .ReverseAsync(originalTransactionId));

        await AssertReversalWasRolledBackAsync(database, originalTransactionId);
    }

    [Fact]
    public async Task Currency_mismatch_rolls_back_reversal()
    {
        await using var database = await TestDatabase.CreateAsync();
        var originalTransactionId =
            await database.CreateAndPostOriginalAsync(TransactionType.Deposit);
        await database.SetLedgerAccountCurrencyAsync(CashLedgerAccountId, "USD");

        await using var context = database.CreateContext();
        await Assert.ThrowsAsync<LedgerPostingValidationException>(() =>
            new TransactionReversalService(context, new LedgerPostingService(context))
                .ReverseAsync(originalTransactionId));

        await AssertReversalWasRolledBackAsync(database, originalTransactionId);
    }

    [Fact]
    public async Task Unknown_original_entry_type_is_rejected()
    {
        await using var database = await TestDatabase.CreateAsync();
        var originalTransactionId = await database.CreateUnpostedTransactionAsync(
            TransactionType.Deposit,
            TransactionStatus.Completed);
        await database.AddLedgerEntryAsync(
            originalTransactionId,
            (LedgerEntryType)99);

        await using var context = database.CreateContext();
        await Assert.ThrowsAsync<LedgerPostingValidationException>(() =>
            new TransactionReversalService(context, new LedgerPostingService(context))
                .ReverseAsync(originalTransactionId));
        Assert.Empty(await context.Transactions
            .Where(transaction => transaction.OriginalTransactionId == originalTransactionId)
            .ToListAsync());
    }

    [Fact]
    public async Task Concurrent_reversal_attempts_cannot_create_duplicate_journals()
    {
        await using var database = await TestDatabase.CreateAsync();
        var originalTransactionId =
            await database.CreateAndPostOriginalAsync(TransactionType.Transfer);

        var attempts = await Task.WhenAll(
            AttemptReverseAsync(database, originalTransactionId),
            AttemptReverseAsync(database, originalTransactionId));

        Assert.Single(attempts, attempt => attempt.Succeeded);
        Assert.Single(attempts, attempt => !attempt.Succeeded);
        var failedAttempt = Assert.Single(attempts, attempt => !attempt.Succeeded);
        Assert.True(
            failedAttempt.Exception is LedgerPostingConflictException
                || IsSqliteWriteConflict(failedAttempt.Exception),
            $"Unexpected concurrent reversal failure: {failedAttempt.Exception}");

        await using var context = database.CreateContext();
        var reversal = await context.Transactions.SingleAsync(
            transaction => transaction.OriginalTransactionId == originalTransactionId);
        Assert.Equal(TransactionStatus.Completed, reversal.Status);
        Assert.Equal(
            4,
            await context.LedgerEntries.CountAsync(
                entry => entry.TransactionId == originalTransactionId
                    || entry.TransactionId == reversal.Id));
    }

    private static async Task AssertSuccessfulReversalAsync(
        TransactionType originalType,
        TransactionType expectedReversalType,
        Guid? expectedReversalSource,
        Guid? expectedReversalDestination)
    {
        await using var database = await TestDatabase.CreateAsync();
        var originalTransactionId =
            await database.CreateAndPostOriginalAsync(originalType);

        TransactionSnapshot originalBefore;
        EntrySnapshot[] originalEntriesBefore;
        await using (var context = database.CreateContext())
        {
            originalBefore = await ReadTransactionSnapshotAsync(
                context,
                originalTransactionId);
            originalEntriesBefore = await ReadEntrySnapshotsAsync(
                context,
                originalTransactionId);
        }

        var reversalTransactionId = await ReverseAsync(database, originalTransactionId);

        await using var verificationContext = database.CreateContext();
        var originalAfter = await ReadTransactionSnapshotAsync(
            verificationContext,
            originalTransactionId);
        var reversal = await verificationContext.Transactions
            .AsNoTracking()
            .SingleAsync(transaction => transaction.Id == reversalTransactionId);
        var originalEntriesAfter = await ReadEntrySnapshotsAsync(
            verificationContext,
            originalTransactionId);
        var reversalEntries = await verificationContext.LedgerEntries
            .AsNoTracking()
            .Where(entry => entry.TransactionId == reversalTransactionId)
            .ToListAsync();

        Assert.Equal(originalBefore, originalAfter);
        Assert.Equal(TransactionStatus.Completed, originalAfter.Status);
        Assert.Equal(originalTransactionId, reversal.OriginalTransactionId);
        Assert.Equal(TransactionStatus.Completed, reversal.Status);
        Assert.Equal(expectedReversalType, reversal.Type);
        Assert.Equal(expectedReversalSource, reversal.SourceAccountId);
        Assert.Equal(expectedReversalDestination, reversal.DestinationAccountId);
        Assert.Equal(originalBefore.Amount, reversal.Amount);
        Assert.Equal(originalEntriesBefore, originalEntriesAfter);
        Assert.Equal(originalEntriesBefore.Length, reversalEntries.Count);
        Assert.Single(reversalEntries, entry => entry.IsPostingAnchor);

        foreach (var originalEntry in originalEntriesBefore)
        {
            var reversedEntryType = Invert(originalEntry.EntryType);
            var reversalEntry = Assert.Single(
                reversalEntries,
                entry => entry.AccountId == originalEntry.AccountId
                    && entry.LedgerAccountId == originalEntry.LedgerAccountId
                    && entry.Amount == originalEntry.Amount
                    && entry.EntryType == reversedEntryType);

            Assert.NotEqual(originalEntry.Id, reversalEntry.Id);
            Assert.Equal(reversalTransactionId, reversalEntry.TransactionId);
        }

        Assert.Equal(
            1_000L,
            (await verificationContext.Accounts.SingleAsync(
                account => account.Id == CustomerAccountAId)).Balance);
        Assert.Equal(
            1_000L,
            (await verificationContext.Accounts.SingleAsync(
                account => account.Id == CustomerAccountBId)).Balance);
        Assert.Equal(
            10_000L,
            (await verificationContext.LedgerAccounts.SingleAsync(
                account => account.Id == CashLedgerAccountId)).Balance);
    }

    private static LedgerEntryType Invert(LedgerEntryType entryType) => entryType switch
    {
        LedgerEntryType.Debit => LedgerEntryType.Credit,
        LedgerEntryType.Credit => LedgerEntryType.Debit,
        _ => throw new InvalidOperationException("Unexpected test entry type.")
    };

    private static Transaction CreateReversalTransaction(Guid originalTransactionId) => new()
    {
        Id = Guid.NewGuid(),
        OriginalTransactionId = originalTransactionId,
        SourceAccountId = CustomerAccountAId,
        Amount = 100,
        Type = TransactionType.Withdrawal,
        Status = TransactionStatus.Pending
    };

    private static async Task<Guid> ReverseAsync(
        TestDatabase database,
        Guid originalTransactionId)
    {
        await using var context = database.CreateContext();
        return await new TransactionReversalService(
                context,
                new LedgerPostingService(context))
            .ReverseAsync(originalTransactionId);
    }

    private static async Task<AttemptResult> AttemptReverseAsync(
        TestDatabase database,
        Guid originalTransactionId)
    {
        try
        {
            await ReverseAsync(database, originalTransactionId);
            return new AttemptResult(true, null);
        }
        catch (Exception exception)
        {
            return new AttemptResult(false, exception);
        }
    }

    private static bool IsSqliteWriteConflict(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is SqliteException { SqliteErrorCode: 5 or 6 })
            {
                return true;
            }
        }

        return false;
    }

    private static async Task AssertReversalWasRolledBackAsync(
        TestDatabase database,
        Guid originalTransactionId,
        long expectedCustomerBalance = 1_100)
    {
        await using var context = database.CreateContext();
        Assert.Empty(await context.Transactions
            .Where(transaction => transaction.OriginalTransactionId == originalTransactionId)
            .ToListAsync());
        Assert.Equal(
            2,
            await context.LedgerEntries.CountAsync(
                entry => entry.TransactionId == originalTransactionId));
        Assert.Equal(
            TransactionStatus.Completed,
            (await context.Transactions.SingleAsync(
                transaction => transaction.Id == originalTransactionId)).Status);
        Assert.Equal(
            expectedCustomerBalance,
            (await context.Accounts.SingleAsync(
                account => account.Id == CustomerAccountAId)).Balance);
        Assert.Equal(
            10_100L,
            (await context.LedgerAccounts.SingleAsync(
                account => account.Id == CashLedgerAccountId)).Balance);
    }

    private static async Task<TransactionSnapshot> ReadTransactionSnapshotAsync(
        ApplicationDbContext context,
        Guid transactionId)
    {
        var transaction = await context.Transactions
            .AsNoTracking()
            .SingleAsync(item => item.Id == transactionId);
        return new TransactionSnapshot(
            transaction.Id,
            transaction.OriginalTransactionId,
            transaction.SourceAccountId,
            transaction.DestinationAccountId,
            transaction.Amount,
            transaction.Type,
            transaction.Status,
            transaction.Description,
            transaction.CreatedAt);
    }

    private static async Task<EntrySnapshot[]> ReadEntrySnapshotsAsync(
        ApplicationDbContext context,
        Guid transactionId) =>
        await context.LedgerEntries
            .AsNoTracking()
            .Where(entry => entry.TransactionId == transactionId)
            .OrderBy(entry => entry.Id)
            .Select(entry => new EntrySnapshot(
                entry.Id,
                entry.TransactionId,
                entry.AccountId,
                entry.LedgerAccountId,
                entry.EntryType,
                entry.Amount,
                entry.BalanceAfter,
                entry.CreatedAt,
                entry.IsPostingAnchor))
            .ToArrayAsync();

    private sealed record AttemptResult(bool Succeeded, Exception? Exception);

    private sealed record TransactionSnapshot(
        Guid Id,
        Guid? OriginalTransactionId,
        Guid? SourceAccountId,
        Guid? DestinationAccountId,
        long Amount,
        TransactionType Type,
        TransactionStatus Status,
        string? Description,
        DateTimeOffset CreatedAt);

    private sealed record EntrySnapshot(
        Guid Id,
        Guid TransactionId,
        Guid? AccountId,
        Guid? LedgerAccountId,
        LedgerEntryType EntryType,
        long Amount,
        long BalanceAfter,
        DateTimeOffset CreatedAt,
        bool IsPostingAnchor);

    private sealed class TestDatabase : IAsyncDisposable
    {
        private readonly string _connectionString;
        private readonly SqliteConnection _keeperConnection;

        private TestDatabase(string connectionString, SqliteConnection keeperConnection)
        {
            _connectionString = connectionString;
            _keeperConnection = keeperConnection;
        }

        public static async Task<TestDatabase> CreateAsync()
        {
            var connectionString =
                $"Data Source=LedgerReversalTests-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
            var keeperConnection = new SqliteConnection(connectionString);
            await keeperConnection.OpenAsync();
            var database = new TestDatabase(connectionString, keeperConnection);

            await using var context = database.CreateContext();
            await context.Database.EnsureCreatedAsync();
            await SeedAccountsAsync(context);
            return database;
        }

        public ApplicationDbContext CreateContext() =>
            new(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite(_connectionString)
                .Options);

        public async Task<Guid> CreateAndPostOriginalAsync(TransactionType type)
        {
            var transaction = CreateTransaction(type, TransactionStatus.Pending);
            await using var context = CreateContext();
            context.Transactions.Add(transaction);
            await context.SaveChangesAsync();

            await new LedgerPostingService(context).PostAsync(
                transaction.Id,
                CreateOriginalLines(type));
            return transaction.Id;
        }

        public async Task<Guid> CreateUnpostedTransactionAsync(
            TransactionType type,
            TransactionStatus status)
        {
            var transaction = CreateTransaction(type, status);
            await using var context = CreateContext();
            context.Transactions.Add(transaction);
            await context.SaveChangesAsync();
            return transaction.Id;
        }

        public async Task AddLedgerEntryAsync(
            Guid transactionId,
            LedgerEntryType entryType)
        {
            await using var context = CreateContext();
            context.LedgerEntries.Add(new LedgerEntry
            {
                Id = Guid.NewGuid(),
                TransactionId = transactionId,
                AccountId = CustomerAccountAId,
                EntryType = entryType,
                Amount = 100,
                BalanceAfter = 1_100
            });
            await context.SaveChangesAsync();
        }

        public async Task SetCustomerBalanceAsync(Guid accountId, long balance)
        {
            await using var context = CreateContext();
            var account = await context.Accounts.SingleAsync(item => item.Id == accountId);
            account.Balance = balance;
            account.Version++;
            await context.SaveChangesAsync();
        }

        public async Task SetCustomerStatusAsync(Guid accountId, AccountStatus status)
        {
            await using var context = CreateContext();
            var account = await context.Accounts.SingleAsync(item => item.Id == accountId);
            account.Status = status;
            await context.SaveChangesAsync();
        }

        public async Task SetLedgerAccountActiveAsync(Guid ledgerAccountId, bool isActive)
        {
            await using var context = CreateContext();
            var account = await context.LedgerAccounts
                .SingleAsync(item => item.Id == ledgerAccountId);
            account.IsActive = isActive;
            await context.SaveChangesAsync();
        }

        public async Task SetLedgerAccountCurrencyAsync(
            Guid ledgerAccountId,
            string currency)
        {
            await using var context = CreateContext();
            var account = await context.LedgerAccounts
                .SingleAsync(item => item.Id == ledgerAccountId);
            account.Currency = currency;
            await context.SaveChangesAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await _keeperConnection.DisposeAsync();
        }

        private static Transaction CreateTransaction(
            TransactionType type,
            TransactionStatus status)
        {
            var transaction = new Transaction
            {
                Id = Guid.NewGuid(),
                Amount = 100,
                Type = type,
                Status = status
            };

            switch (type)
            {
                case TransactionType.Deposit:
                    transaction.DestinationAccountId = CustomerAccountAId;
                    break;
                case TransactionType.Withdrawal:
                    transaction.SourceAccountId = CustomerAccountAId;
                    break;
                case TransactionType.Transfer:
                    transaction.SourceAccountId = CustomerAccountAId;
                    transaction.DestinationAccountId = CustomerAccountBId;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(type));
            }

            return transaction;
        }

        private static IReadOnlyCollection<LedgerPostingLine> CreateOriginalLines(
            TransactionType type) =>
            type switch
            {
                TransactionType.Deposit =>
                [
                    CustomerLine(CustomerAccountAId, LedgerEntryType.Credit),
                    LedgerLine(CashLedgerAccountId, LedgerEntryType.Debit)
                ],
                TransactionType.Withdrawal =>
                [
                    CustomerLine(CustomerAccountAId, LedgerEntryType.Debit),
                    LedgerLine(CashLedgerAccountId, LedgerEntryType.Credit)
                ],
                TransactionType.Transfer =>
                [
                    CustomerLine(CustomerAccountAId, LedgerEntryType.Debit),
                    CustomerLine(CustomerAccountBId, LedgerEntryType.Credit)
                ],
                _ => throw new ArgumentOutOfRangeException(nameof(type))
            };

        private static LedgerPostingLine CustomerLine(
            Guid accountId,
            LedgerEntryType entryType) => new()
        {
            AccountId = accountId,
            EntryType = entryType,
            Amount = 100
        };

        private static LedgerPostingLine LedgerLine(
            Guid accountId,
            LedgerEntryType entryType) => new()
        {
            LedgerAccountId = accountId,
            EntryType = entryType,
            Amount = 100
        };

        private static async Task SeedAccountsAsync(ApplicationDbContext context)
        {
            var userId = Guid.NewGuid();
            context.Users.Add(new User
            {
                Id = userId,
                FullName = "Reversal Test User",
                Email = "reversal-test@example.com",
                NormalizedEmail = "REVERSAL-TEST@EXAMPLE.COM",
                PasswordHash = "test-hash",
                Role = UserRole.Customer
            });

            context.Accounts.AddRange(
                CreateCustomerAccount(
                    CustomerAccountAId,
                    userId,
                    "123456789021",
                    AccountStatus.Active),
                CreateCustomerAccount(
                    CustomerAccountBId,
                    userId,
                    "123456789022",
                    AccountStatus.Active),
                CreateCustomerAccount(
                    FrozenCustomerAccountId,
                    userId,
                    "123456789023",
                    AccountStatus.Frozen));
            context.LedgerAccounts.AddRange(
                CreateLedgerAccount(
                    CashLedgerAccountId,
                    "REVERSAL-CASH-INR",
                    LedgerAccountType.Asset,
                    "INR"),
                CreateLedgerAccount(
                    UsdLedgerAccountId,
                    "REVERSAL-CASH-USD",
                    LedgerAccountType.Asset,
                    "USD"));
            await context.SaveChangesAsync();
        }

        private static Account CreateCustomerAccount(
            Guid id,
            Guid userId,
            string accountNumber,
            AccountStatus status) => new()
        {
            Id = id,
            UserId = userId,
            AccountNumber = accountNumber,
            AccountType = AccountType.Checking,
            Currency = "INR",
            Balance = 1_000,
            Status = status
        };

        private static LedgerAccount CreateLedgerAccount(
            Guid id,
            string code,
            LedgerAccountType accountType,
            string currency) => new()
        {
            Id = id,
            Code = code,
            Name = code,
            AccountType = accountType,
            Currency = currency,
            Balance = 10_000
        };
    }
}
