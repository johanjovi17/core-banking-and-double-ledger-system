using CoreBanking.Api.Data;
using CoreBanking.Api.Models;
using CoreBanking.Api.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace CoreBanking.Api.Tests;

public sealed class LedgerPostingServiceTests
{
    private static readonly Guid CustomerAccountId =
        Guid.Parse("40000000-0000-0000-0000-000000000001");

    private static readonly Guid FrozenAccountId =
        Guid.Parse("40000000-0000-0000-0000-000000000002");

    private static readonly Guid UsdAccountId =
        Guid.Parse("40000000-0000-0000-0000-000000000003");

    private static readonly Guid AssetLedgerAccountId =
        Guid.Parse("50000000-0000-0000-0000-000000000001");

    private static readonly Guid LiabilityLedgerAccountId =
        Guid.Parse("50000000-0000-0000-0000-000000000002");

    private static readonly Guid EquityLedgerAccountId =
        Guid.Parse("50000000-0000-0000-0000-000000000003");

    private static readonly Guid UsdLedgerAccountId =
        Guid.Parse("50000000-0000-0000-0000-000000000004");

    private static readonly Guid InactiveLedgerAccountId =
        Guid.Parse("50000000-0000-0000-0000-000000000005");

    private static readonly Guid IncomeLedgerAccountId =
        Guid.Parse("50000000-0000-0000-0000-000000000006");

    private static readonly Guid ExpenseLedgerAccountId =
        Guid.Parse("50000000-0000-0000-0000-000000000007");

    [Fact]
    public async Task Balanced_posting_updates_balances_entries_versions_and_transaction_status()
    {
        await using var database = await TestDatabase.CreateAsync();
        var transactionId = await database.AddTransactionAsync();

        await PostAsync(
            database,
            transactionId,
            CustomerLine(CustomerAccountId, LedgerEntryType.Debit, 100),
            LedgerLine(LiabilityLedgerAccountId, LedgerEntryType.Credit, 100));

        await using var context = database.CreateContext();
        var customer = await context.Accounts.SingleAsync(account => account.Id == CustomerAccountId);
        var liability = await context.LedgerAccounts
            .SingleAsync(account => account.Id == LiabilityLedgerAccountId);
        var transaction = await context.Transactions.SingleAsync(item => item.Id == transactionId);
        var entries = await context.LedgerEntries
            .Where(entry => entry.TransactionId == transactionId)
            .OrderBy(entry => entry.IsPostingAnchor ? 0 : 1)
            .ToListAsync();

        Assert.Equal(900L, customer.Balance);
        Assert.Equal(2L, customer.Version);
        Assert.Equal(1_100L, liability.Balance);
        Assert.Equal(2L, liability.Version);
        Assert.Equal(TransactionStatus.Completed, transaction.Status);
        Assert.Equal(2, entries.Count);
        Assert.Single(entries, entry => entry.IsPostingAnchor);
        Assert.All(entries, entry =>
            Assert.NotEqual(entry.AccountId.HasValue, entry.LedgerAccountId.HasValue));
    }

    [Fact]
    public async Task Transfer_posting_updates_both_customer_accounts_and_creates_one_anchor()
    {
        await using var database = await TestDatabase.CreateAsync();
        var sourceAccountId = Guid.NewGuid();
        var destinationAccountId = Guid.NewGuid();
        await database.AddActiveCustomerAccountAsync(
            sourceAccountId,
            "123456789014",
            1_000);
        await database.AddActiveCustomerAccountAsync(
            destinationAccountId,
            "123456789015",
            250);
        var transactionId = await database.AddTransactionAsync(
            sourceAccountId: sourceAccountId,
            destinationAccountId: destinationAccountId);

        await PostAsync(
            database,
            transactionId,
            CustomerLine(sourceAccountId, LedgerEntryType.Debit, 100),
            CustomerLine(destinationAccountId, LedgerEntryType.Credit, 100));

        await using var context = database.CreateContext();
        var sourceAccount = await context.Accounts.SingleAsync(
            account => account.Id == sourceAccountId);
        var destinationAccount = await context.Accounts.SingleAsync(
            account => account.Id == destinationAccountId);
        var transaction = await context.Transactions.SingleAsync(
            item => item.Id == transactionId);
        var entries = await context.LedgerEntries
            .Where(entry => entry.TransactionId == transactionId)
            .ToListAsync();

        Assert.Equal("INR", sourceAccount.Currency);
        Assert.Equal("INR", destinationAccount.Currency);
        Assert.Equal(AccountStatus.Active, sourceAccount.Status);
        Assert.Equal(AccountStatus.Active, destinationAccount.Status);
        Assert.Equal(900L, sourceAccount.Balance);
        Assert.Equal(350L, destinationAccount.Balance);
        Assert.Equal(TransactionStatus.Completed, transaction.Status);
        Assert.Equal(2, entries.Count);
        Assert.All(entries, entry => Assert.Equal(transactionId, entry.TransactionId));
        Assert.Single(entries, entry => entry.IsPostingAnchor);
        Assert.Contains(entries, entry =>
            entry.AccountId == sourceAccountId
            && entry.EntryType == LedgerEntryType.Debit
            && entry.Amount == 100);
        Assert.Contains(entries, entry =>
            entry.AccountId == destinationAccountId
            && entry.EntryType == LedgerEntryType.Credit
            && entry.Amount == 100);
    }

    [Fact]
    public async Task Unbalanced_posting_is_rejected_without_partial_changes()
    {
        await using var database = await TestDatabase.CreateAsync();
        var transactionId = await database.AddTransactionAsync();

        await Assert.ThrowsAsync<LedgerPostingValidationException>(() =>
            PostAsync(
                database,
                transactionId,
                CustomerLine(CustomerAccountId, LedgerEntryType.Debit, 100),
                LedgerLine(LiabilityLedgerAccountId, LedgerEntryType.Credit, 99)));

        await AssertPostingUnchangedAsync(database, transactionId);
    }

    [Fact]
    public async Task Asset_credit_cannot_reduce_internal_balance_below_zero()
    {
        await using var database = await TestDatabase.CreateAsync();
        var transactionId = await database.AddTransactionAsync();

        await Assert.ThrowsAsync<LedgerPostingValidationException>(() =>
            PostAsync(
                database,
                transactionId,
                CustomerLine(CustomerAccountId, LedgerEntryType.Debit, 501),
                LedgerLine(AssetLedgerAccountId, LedgerEntryType.Credit, 501)));

        await AssertPostingUnchangedAsync(database, transactionId);
    }

    [Fact]
    public async Task Asset_debits_offset_credits_when_validating_sufficient_balance()
    {
        await using var database = await TestDatabase.CreateAsync();
        var transactionId = await database.AddTransactionAsync();

        await PostAsync(
            database,
            transactionId,
            LedgerLine(AssetLedgerAccountId, LedgerEntryType.Credit, 501),
            CustomerLine(CustomerAccountId, LedgerEntryType.Debit, 491),
            LedgerLine(AssetLedgerAccountId, LedgerEntryType.Debit, 10));

        await using var context = database.CreateContext();
        var assetAccount = await context.LedgerAccounts
            .SingleAsync(account => account.Id == AssetLedgerAccountId);
        var entries = await context.LedgerEntries
            .Where(entry => entry.TransactionId == transactionId)
            .ToArrayAsync();

        Assert.Equal(9L, assetAccount.Balance);
        Assert.Equal(3, entries.Length);
        Assert.All(
            entries.Where(entry => entry.LedgerAccountId == AssetLedgerAccountId),
            entry => Assert.True(entry.BalanceAfter >= 0));
        Assert.Contains(entries, entry =>
            entry.LedgerAccountId == AssetLedgerAccountId
            && entry.EntryType == LedgerEntryType.Debit
            && entry.Amount == 10
            && entry.BalanceAfter == 510
            && !entry.IsPostingAnchor);
        Assert.Contains(entries, entry =>
            entry.LedgerAccountId == AssetLedgerAccountId
            && entry.EntryType == LedgerEntryType.Credit
            && entry.Amount == 501
            && entry.BalanceAfter == 9
            && entry.IsPostingAnchor);
    }

    [Fact]
    public async Task Posting_with_fewer_than_two_lines_is_rejected()
    {
        await using var database = await TestDatabase.CreateAsync();
        var transactionId = await database.AddTransactionAsync();

        await Assert.ThrowsAsync<LedgerPostingValidationException>(() =>
            PostAsync(
                database,
                transactionId,
                CustomerLine(CustomerAccountId, LedgerEntryType.Credit, 100)));

        await AssertPostingUnchangedAsync(database, transactionId);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Posting_line_must_reference_exactly_one_account(
        bool hasCustomerAccount,
        bool hasLedgerAccount)
    {
        await using var database = await TestDatabase.CreateAsync();
        var transactionId = await database.AddTransactionAsync();
        var invalidLine = new LedgerPostingLine
        {
            AccountId = hasCustomerAccount ? CustomerAccountId : null,
            LedgerAccountId = hasLedgerAccount ? AssetLedgerAccountId : null,
            EntryType = LedgerEntryType.Debit,
            Amount = 100
        };

        await Assert.ThrowsAsync<LedgerPostingValidationException>(() =>
            PostAsync(
                database,
                transactionId,
                invalidLine,
                LedgerLine(LiabilityLedgerAccountId, LedgerEntryType.Credit, 100)));

        await AssertPostingUnchangedAsync(database, transactionId);
    }

    [Fact]
    public async Task Posting_rejects_an_undefined_entry_type()
    {
        await using var database = await TestDatabase.CreateAsync();
        var transactionId = await database.AddTransactionAsync();

        await Assert.ThrowsAsync<LedgerPostingValidationException>(() =>
            PostAsync(
                database,
                transactionId,
                CustomerLine(CustomerAccountId, (LedgerEntryType)99, 100),
                LedgerLine(LiabilityLedgerAccountId, LedgerEntryType.Credit, 100)));

        await AssertPostingUnchangedAsync(database, transactionId);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task Non_positive_posting_amounts_are_rejected(long amount)
    {
        await using var database = await TestDatabase.CreateAsync();
        var transactionId = await database.AddTransactionAsync();

        await Assert.ThrowsAsync<LedgerPostingValidationException>(() =>
            PostAsync(
                database,
                transactionId,
                CustomerLine(CustomerAccountId, LedgerEntryType.Debit, amount),
                LedgerLine(LiabilityLedgerAccountId, LedgerEntryType.Credit, 100)));

        await AssertPostingUnchangedAsync(database, transactionId);
    }

    [Fact]
    public async Task Currency_mismatch_is_rejected()
    {
        await using var database = await TestDatabase.CreateAsync();
        var transactionId = await database.AddTransactionAsync();

        await Assert.ThrowsAsync<LedgerPostingValidationException>(() =>
            PostAsync(
                database,
                transactionId,
                CustomerLine(CustomerAccountId, LedgerEntryType.Debit, 100),
                LedgerLine(UsdLedgerAccountId, LedgerEntryType.Credit, 100)));

        await AssertPostingUnchangedAsync(database, transactionId);
    }

    [Fact]
    public async Task Missing_customer_account_is_rejected()
    {
        await using var database = await TestDatabase.CreateAsync();
        var transactionId = await database.AddTransactionAsync();

        await Assert.ThrowsAsync<LedgerPostingValidationException>(() =>
            PostAsync(
                database,
                transactionId,
                CustomerLine(Guid.NewGuid(), LedgerEntryType.Debit, 100),
                LedgerLine(LiabilityLedgerAccountId, LedgerEntryType.Credit, 100)));

        await AssertPostingUnchangedAsync(database, transactionId);
    }

    [Fact]
    public async Task Missing_internal_ledger_account_is_rejected()
    {
        await using var database = await TestDatabase.CreateAsync();
        var transactionId = await database.AddTransactionAsync();

        await Assert.ThrowsAsync<LedgerPostingValidationException>(() =>
            PostAsync(
                database,
                transactionId,
                CustomerLine(CustomerAccountId, LedgerEntryType.Debit, 100),
                LedgerLine(Guid.NewGuid(), LedgerEntryType.Credit, 100)));

        await AssertPostingUnchangedAsync(database, transactionId);
    }

    [Fact]
    public async Task Frozen_customer_account_is_rejected()
    {
        await using var database = await TestDatabase.CreateAsync();
        var transactionId = await database.AddTransactionAsync();

        await Assert.ThrowsAsync<LedgerPostingValidationException>(() =>
            PostAsync(
                database,
                transactionId,
                CustomerLine(FrozenAccountId, LedgerEntryType.Debit, 100),
                LedgerLine(LiabilityLedgerAccountId, LedgerEntryType.Credit, 100)));

        await AssertPostingUnchangedAsync(database, transactionId);
    }

    [Fact]
    public async Task Inactive_internal_ledger_account_is_rejected()
    {
        await using var database = await TestDatabase.CreateAsync();
        var transactionId = await database.AddTransactionAsync();

        await Assert.ThrowsAsync<LedgerPostingValidationException>(() =>
            PostAsync(
                database,
                transactionId,
                CustomerLine(CustomerAccountId, LedgerEntryType.Debit, 100),
                LedgerLine(InactiveLedgerAccountId, LedgerEntryType.Credit, 100)));

        await AssertPostingUnchangedAsync(database, transactionId);
    }

    [Fact]
    public async Task Customer_debit_requires_sufficient_balance()
    {
        await using var database = await TestDatabase.CreateAsync();
        var transactionId = await database.AddTransactionAsync();

        await Assert.ThrowsAsync<LedgerPostingValidationException>(() =>
            PostAsync(
                database,
                transactionId,
                CustomerLine(CustomerAccountId, LedgerEntryType.Debit, 1_001),
                LedgerLine(LiabilityLedgerAccountId, LedgerEntryType.Credit, 1_001)));

        await AssertPostingUnchangedAsync(database, transactionId);
    }

    [Fact]
    public async Task Customer_credit_increases_customer_account_balance()
    {
        await using var database = await TestDatabase.CreateAsync();
        var transactionId = await database.AddTransactionAsync();

        await PostAsync(
            database,
            transactionId,
            CustomerLine(CustomerAccountId, LedgerEntryType.Credit, 75),
            LedgerLine(AssetLedgerAccountId, LedgerEntryType.Debit, 75));

        await using var context = database.CreateContext();
        Assert.Equal(
            1_075L,
            (await context.Accounts.SingleAsync(account => account.Id == CustomerAccountId)).Balance);
    }

    [Fact]
    public async Task Customer_debit_decreases_customer_account_balance()
    {
        await using var database = await TestDatabase.CreateAsync();
        var transactionId = await database.AddTransactionAsync();

        await PostAsync(
            database,
            transactionId,
            CustomerLine(CustomerAccountId, LedgerEntryType.Debit, 75),
            LedgerLine(LiabilityLedgerAccountId, LedgerEntryType.Credit, 75));

        await using var context = database.CreateContext();
        Assert.Equal(
            925L,
            (await context.Accounts.SingleAsync(account => account.Id == CustomerAccountId)).Balance);
    }

    [Fact]
    public async Task Internal_asset_debit_increases_asset_balance()
    {
        await using var database = await TestDatabase.CreateAsync();
        var transactionId = await database.AddTransactionAsync();

        await PostAsync(
            database,
            transactionId,
            LedgerLine(AssetLedgerAccountId, LedgerEntryType.Debit, 75),
            LedgerLine(EquityLedgerAccountId, LedgerEntryType.Credit, 75));

        await using var context = database.CreateContext();
        Assert.Equal(
            575L,
            (await context.LedgerAccounts.SingleAsync(account =>
                account.Id == AssetLedgerAccountId)).Balance);
    }

    [Fact]
    public async Task Internal_asset_credit_decreases_asset_balance()
    {
        await using var database = await TestDatabase.CreateAsync();
        var transactionId = await database.AddTransactionAsync();

        await PostAsync(
            database,
            transactionId,
            LedgerLine(AssetLedgerAccountId, LedgerEntryType.Credit, 75),
            LedgerLine(EquityLedgerAccountId, LedgerEntryType.Debit, 75));

        await using var context = database.CreateContext();
        Assert.Equal(
            425L,
            (await context.LedgerAccounts.SingleAsync(account =>
                account.Id == AssetLedgerAccountId)).Balance);
    }

    [Fact]
    public async Task Customer_credit_and_internal_liability_debit_follow_liability_conventions()
    {
        await using var database = await TestDatabase.CreateAsync();
        var transactionId = await database.AddTransactionAsync();

        await PostAsync(
            database,
            transactionId,
            CustomerLine(CustomerAccountId, LedgerEntryType.Credit, 40),
            LedgerLine(LiabilityLedgerAccountId, LedgerEntryType.Debit, 40));

        await using var context = database.CreateContext();
        Assert.Equal(
            1_040L,
            (await context.Accounts.SingleAsync(account => account.Id == CustomerAccountId)).Balance);
        Assert.Equal(
            960L,
            (await context.LedgerAccounts.SingleAsync(account =>
                account.Id == LiabilityLedgerAccountId)).Balance);
    }

    [Theory]
    [InlineData(LedgerAccountType.Asset, LedgerEntryType.Debit)]
    [InlineData(LedgerAccountType.Expense, LedgerEntryType.Debit)]
    [InlineData(LedgerAccountType.Liability, LedgerEntryType.Credit)]
    [InlineData(LedgerAccountType.Equity, LedgerEntryType.Credit)]
    [InlineData(LedgerAccountType.Income, LedgerEntryType.Credit)]
    public async Task Internal_account_normal_credit_or_debit_increases_balance(
        LedgerAccountType accountType,
        LedgerEntryType increasingEntryType)
    {
        await using var database = await TestDatabase.CreateAsync();
        var transactionId = await database.AddTransactionAsync();
        var (ledgerAccountId, initialBalance) = accountType switch
        {
            LedgerAccountType.Asset => (AssetLedgerAccountId, 500L),
            LedgerAccountType.Expense => (ExpenseLedgerAccountId, 500L),
            LedgerAccountType.Liability => (LiabilityLedgerAccountId, 1_000L),
            LedgerAccountType.Equity => (EquityLedgerAccountId, 2_000L),
            LedgerAccountType.Income => (IncomeLedgerAccountId, 2_000L),
            _ => throw new ArgumentOutOfRangeException(nameof(accountType))
        };
        var customerEntryType = increasingEntryType == LedgerEntryType.Debit
            ? LedgerEntryType.Credit
            : LedgerEntryType.Debit;

        await PostAsync(
            database,
            transactionId,
            CustomerLine(CustomerAccountId, customerEntryType, 30),
            LedgerLine(ledgerAccountId, increasingEntryType, 30));

        await using var context = database.CreateContext();
        Assert.Equal(
            initialBalance + 30,
            (await context.LedgerAccounts.SingleAsync(account =>
                account.Id == ledgerAccountId)).Balance);
    }

    [Fact]
    public async Task Failed_posting_leaves_balances_entries_and_transaction_status_unchanged()
    {
        await using var database = await TestDatabase.CreateAsync();
        var transactionId = await database.AddTransactionAsync();

        await Assert.ThrowsAsync<LedgerPostingValidationException>(() =>
            PostAsync(
                database,
                transactionId,
                CustomerLine(CustomerAccountId, LedgerEntryType.Debit, 100),
                LedgerLine(LiabilityLedgerAccountId, LedgerEntryType.Credit, 50)));

        await AssertPostingUnchangedAsync(database, transactionId);
    }

    [Fact]
    public async Task Successfully_posted_transaction_cannot_be_posted_again()
    {
        await using var database = await TestDatabase.CreateAsync();
        var transactionId = await database.AddTransactionAsync();
        var lines = new[]
        {
            CustomerLine(CustomerAccountId, LedgerEntryType.Debit, 50),
            LedgerLine(LiabilityLedgerAccountId, LedgerEntryType.Credit, 50)
        };
        await PostAsync(database, transactionId, lines);

        await Assert.ThrowsAsync<LedgerPostingConflictException>(() =>
            PostAsync(database, transactionId, lines));

        await using var context = database.CreateContext();
        Assert.Equal(1, await context.LedgerEntries.CountAsync(
            entry => entry.TransactionId == transactionId && entry.IsPostingAnchor));
        Assert.Equal(2, await context.LedgerEntries.CountAsync(
            entry => entry.TransactionId == transactionId));
        Assert.Equal(
            TransactionStatus.Completed,
            (await context.Transactions.SingleAsync(item => item.Id == transactionId)).Status);
    }

    [Fact]
    public async Task Missing_or_failed_transaction_cannot_be_posted()
    {
        await using var database = await TestDatabase.CreateAsync();
        var missingTransactionId = Guid.NewGuid();

        await Assert.ThrowsAsync<LedgerPostingValidationException>(() =>
            PostAsync(
                database,
                missingTransactionId,
                CustomerLine(CustomerAccountId, LedgerEntryType.Debit, 50),
                LedgerLine(LiabilityLedgerAccountId, LedgerEntryType.Credit, 50)));

        var failedTransactionId = await database.AddTransactionAsync(TransactionStatus.Failed);
        await Assert.ThrowsAsync<LedgerPostingValidationException>(() =>
            PostAsync(
                database,
                failedTransactionId,
                CustomerLine(CustomerAccountId, LedgerEntryType.Debit, 50),
                LedgerLine(LiabilityLedgerAccountId, LedgerEntryType.Credit, 50)));

        await AssertPostingUnchangedAsync(
            database,
            failedTransactionId,
            TransactionStatus.Failed);
    }

    [Fact]
    public async Task Database_requires_exactly_one_customer_or_ledger_account_reference()
    {
        await using var database = await TestDatabase.CreateAsync();
        var transactionId = await database.AddTransactionAsync();
        await using var context = database.CreateContext();

        context.LedgerEntries.Add(new LedgerEntry
        {
            Id = Guid.NewGuid(),
            TransactionId = transactionId,
            AccountId = CustomerAccountId,
            LedgerAccountId = AssetLedgerAccountId,
            EntryType = LedgerEntryType.Debit,
            Amount = 10,
            BalanceAfter = 990
        });
        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        context.ChangeTracker.Clear();

        context.LedgerEntries.Add(new LedgerEntry
        {
            Id = Guid.NewGuid(),
            TransactionId = transactionId,
            EntryType = LedgerEntryType.Debit,
            Amount = 10,
            BalanceAfter = 990
        });
        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        context.ChangeTracker.Clear();

        Assert.Empty(await context.LedgerEntries.ToListAsync());
    }

    [Fact]
    public async Task Internal_ledger_account_schema_uses_unique_codes_and_long_concurrency_version()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using var context = database.CreateContext();
        var entity = context.Model.FindEntityType(typeof(LedgerAccount));

        Assert.NotNull(entity);
        Assert.Equal(typeof(long), entity.FindProperty(nameof(LedgerAccount.Balance))!.ClrType);
        Assert.Equal("bigint", entity.FindProperty(nameof(LedgerAccount.Balance))!.GetColumnType());
        var version = entity.FindProperty(nameof(LedgerAccount.Version))!;
        Assert.Equal(typeof(long), version.ClrType);
        Assert.True(version.IsConcurrencyToken);
        Assert.Contains(entity.GetIndexes(), index =>
            index.IsUnique
            && index.Properties.Select(property => property.Name)
                .SequenceEqual([nameof(LedgerAccount.Code)]));
    }

    [Fact]
    public async Task Optimistic_concurrency_failure_is_returned_as_conflict_and_rolls_back()
    {
        await using var database = await TestDatabase.CreateAsync();
        var transactionId = await database.AddTransactionAsync();
        await using (var context = database.CreateContext(new ConcurrencyFailureInterceptor()))
        {
            var service = new LedgerPostingService(context);
            await Assert.ThrowsAsync<LedgerPostingConflictException>(() =>
                service.PostAsync(
                    transactionId,
                    [
                        CustomerLine(CustomerAccountId, LedgerEntryType.Debit, 60),
                        LedgerLine(LiabilityLedgerAccountId, LedgerEntryType.Credit, 60)
                    ]));
        }

        await AssertPostingUnchangedAsync(database, transactionId);
    }

    private static LedgerPostingLine CustomerLine(
        Guid accountId,
        LedgerEntryType entryType,
        long amount) => new()
    {
        AccountId = accountId,
        EntryType = entryType,
        Amount = amount
    };

    private static LedgerPostingLine LedgerLine(
        Guid ledgerAccountId,
        LedgerEntryType entryType,
        long amount) => new()
    {
        LedgerAccountId = ledgerAccountId,
        EntryType = entryType,
        Amount = amount
    };

    private static async Task PostAsync(
        TestDatabase database,
        Guid transactionId,
        params LedgerPostingLine[] lines)
    {
        await using var context = database.CreateContext();
        await new LedgerPostingService(context).PostAsync(transactionId, lines);
    }

    private static async Task AssertPostingUnchangedAsync(
        TestDatabase database,
        Guid transactionId,
        TransactionStatus expectedStatus = TransactionStatus.Pending)
    {
        await using var context = database.CreateContext();
        Assert.Equal(
            1_000L,
            (await context.Accounts.SingleAsync(account => account.Id == CustomerAccountId)).Balance);
        Assert.Equal(
            500L,
            (await context.LedgerAccounts.SingleAsync(account =>
                account.Id == AssetLedgerAccountId)).Balance);
        Assert.Equal(
            1_000L,
            (await context.LedgerAccounts.SingleAsync(account =>
                account.Id == LiabilityLedgerAccountId)).Balance);
        Assert.Equal(
            expectedStatus,
            (await context.Transactions.SingleAsync(item => item.Id == transactionId)).Status);
        Assert.Empty(await context.LedgerEntries
            .Where(entry => entry.TransactionId == transactionId)
            .ToListAsync());
    }

    private sealed class TestDatabase : IAsyncDisposable
    {
        private TestDatabase(SqliteConnection connection)
        {
            Connection = connection;
        }

        private SqliteConnection Connection { get; }

        public static async Task<TestDatabase> CreateAsync()
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var database = new TestDatabase(connection);
            await using var context = database.CreateContext();
            await context.Database.EnsureCreatedAsync();
            await SeedAccountsAsync(context);
            return database;
        }

        public ApplicationDbContext CreateContext(params IInterceptor[] interceptors) =>
            new(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite(Connection)
                .AddInterceptors(interceptors)
                .Options);

        public async Task<Guid> AddTransactionAsync(
            TransactionStatus status = TransactionStatus.Pending,
            Guid? sourceAccountId = null,
            Guid? destinationAccountId = null)
        {
            await using var context = CreateContext();
            var transaction = new Transaction
            {
                Id = Guid.NewGuid(),
                SourceAccountId = sourceAccountId ?? CustomerAccountId,
                DestinationAccountId = destinationAccountId ?? FrozenAccountId,
                Amount = 100,
                Type = TransactionType.Transfer,
                Status = status
            };
            context.Transactions.Add(transaction);
            await context.SaveChangesAsync();
            return transaction.Id;
        }

        public async Task AddActiveCustomerAccountAsync(
            Guid accountId,
            string accountNumber,
            long balance)
        {
            await using var context = CreateContext();
            var userId = await context.Accounts
                .Where(account => account.Id == CustomerAccountId)
                .Select(account => account.UserId)
                .SingleAsync();

            context.Accounts.Add(new Account
            {
                Id = accountId,
                UserId = userId,
                AccountNumber = accountNumber,
                AccountType = AccountType.Checking,
                Currency = "INR",
                Balance = balance,
                Status = AccountStatus.Active
            });
            await context.SaveChangesAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await Connection.DisposeAsync();
        }

        private static async Task SeedAccountsAsync(ApplicationDbContext context)
        {
            var userId = Guid.NewGuid();
            context.Users.Add(new User
            {
                Id = userId,
                FullName = "Posting Test User",
                Email = "posting-test@example.com",
                NormalizedEmail = "POSTING-TEST@EXAMPLE.COM",
                PasswordHash = "test-hash",
                Role = UserRole.Customer
            });

            context.Accounts.AddRange(
                new Account
                {
                    Id = CustomerAccountId,
                    UserId = userId,
                    AccountNumber = "123456789011",
                    AccountType = AccountType.Checking,
                    Currency = "INR",
                    Balance = 1_000
                },
                new Account
                {
                    Id = FrozenAccountId,
                    UserId = userId,
                    AccountNumber = "123456789012",
                    AccountType = AccountType.Savings,
                    Currency = "INR",
                    Balance = 1_000,
                    Status = AccountStatus.Frozen
                },
                new Account
                {
                    Id = UsdAccountId,
                    UserId = userId,
                    AccountNumber = "123456789013",
                    AccountType = AccountType.Checking,
                    Currency = "USD",
                    Balance = 1_000
                });

            context.LedgerAccounts.AddRange(
                CreateLedgerAccount(
                    AssetLedgerAccountId,
                    "CASH-INR",
                    LedgerAccountType.Asset,
                    "INR",
                    500),
                CreateLedgerAccount(
                    LiabilityLedgerAccountId,
                    "CUSTOMER-LIABILITY-INR",
                    LedgerAccountType.Liability,
                    "INR",
                    1_000),
                CreateLedgerAccount(
                    EquityLedgerAccountId,
                    "EQUITY-INR",
                    LedgerAccountType.Equity,
                    "INR",
                    2_000),
                CreateLedgerAccount(
                    UsdLedgerAccountId,
                    "CASH-USD",
                    LedgerAccountType.Asset,
                    "USD",
                    500),
                CreateLedgerAccount(
                    InactiveLedgerAccountId,
                    "INACTIVE-INR",
                    LedgerAccountType.Liability,
                    "INR",
                    1_000,
                    isActive: false),
                CreateLedgerAccount(
                    IncomeLedgerAccountId,
                    "INCOME-INR",
                    LedgerAccountType.Income,
                    "INR",
                    2_000),
                CreateLedgerAccount(
                    ExpenseLedgerAccountId,
                    "EXPENSE-INR",
                    LedgerAccountType.Expense,
                    "INR",
                    500));

            await context.SaveChangesAsync();
        }

        private static LedgerAccount CreateLedgerAccount(
            Guid id,
            string code,
            LedgerAccountType accountType,
            string currency,
            long balance,
            bool isActive = true) => new()
        {
            Id = id,
            Code = code,
            Name = code,
            AccountType = accountType,
            Currency = currency,
            Balance = balance,
            IsActive = isActive
        };
    }

    private sealed class ConcurrencyFailureInterceptor : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromException<InterceptionResult<int>>(
                new DbUpdateConcurrencyException("Simulated optimistic concurrency conflict."));
    }
}
