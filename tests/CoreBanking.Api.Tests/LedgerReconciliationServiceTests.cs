using CoreBanking.Api.Data;
using CoreBanking.Api.Models;
using CoreBanking.Api.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace CoreBanking.Api.Tests;

public sealed class LedgerReconciliationServiceTests
{
    [Fact]
    public async Task Customer_balances_use_credits_minus_debits_and_report_signed_differences()
    {
        await using var database = await TestDatabase.CreateAsync();
        var correctAccount = CreateCustomerAccount(650, "INR");
        var positiveDifferenceAccount = CreateCustomerAccount(800, "USD");
        var negativeDifferenceAccount = CreateCustomerAccount(600, "EUR");
        var emptyAccount = CreateCustomerAccount(0, "GBP");
        await database.SeedAsync(
            [correctAccount, positiveDifferenceAccount, negativeDifferenceAccount, emptyAccount],
            [],
            [
                Entry(correctAccount.Id, null, LedgerEntryType.Credit, 400),
                Entry(correctAccount.Id, null, LedgerEntryType.Credit, 500),
                Entry(correctAccount.Id, null, LedgerEntryType.Debit, 250),
                Entry(positiveDifferenceAccount.Id, null, LedgerEntryType.Credit, 800),
                Entry(positiveDifferenceAccount.Id, null, LedgerEntryType.Debit, 100),
                Entry(negativeDifferenceAccount.Id, null, LedgerEntryType.Credit, 1_000),
                Entry(negativeDifferenceAccount.Id, null, LedgerEntryType.Debit, 300)
            ]);

        var report = await new LedgerReconciliationService(database.Context).ReconcileAsync();

        Assert.Equal(4, report.CustomerAccountsChecked);
        Assert.Equal(0, report.InternalLedgerAccountsChecked);
        Assert.Equal(4, report.TotalAccountsChecked);
        Assert.Equal(2, report.DiscrepancyCount);
        var discrepancies = report.Discrepancies.ToDictionary(item => item.AccountId);
        Assert.Equal(
            new { Category = "Customer", Currency = "USD", Stored = 800L, Calculated = 700L, Difference = 100L },
            new
            {
                Category = discrepancies[positiveDifferenceAccount.Id].AccountCategory,
                Currency = discrepancies[positiveDifferenceAccount.Id].Currency,
                Stored = discrepancies[positiveDifferenceAccount.Id].StoredBalance,
                Calculated = discrepancies[positiveDifferenceAccount.Id].CalculatedBalance,
                Difference = discrepancies[positiveDifferenceAccount.Id].Difference
            });
        Assert.Equal(
            new { Category = "Customer", Currency = "EUR", Stored = 600L, Calculated = 700L, Difference = -100L },
            new
            {
                Category = discrepancies[negativeDifferenceAccount.Id].AccountCategory,
                Currency = discrepancies[negativeDifferenceAccount.Id].Currency,
                Stored = discrepancies[negativeDifferenceAccount.Id].StoredBalance,
                Calculated = discrepancies[negativeDifferenceAccount.Id].CalculatedBalance,
                Difference = discrepancies[negativeDifferenceAccount.Id].Difference
            });
        Assert.DoesNotContain(report.Discrepancies, item => item.AccountId == correctAccount.Id);
        Assert.DoesNotContain(report.Discrepancies, item => item.AccountId == emptyAccount.Id);
        Assert.Equal(TimeSpan.Zero, report.ReconciliationTimestampUtc.Offset);
    }

    [Fact]
    public async Task Internal_accounts_use_their_configured_normal_balance_signs()
    {
        await using var database = await TestDatabase.CreateAsync();
        var customerAccount = CreateCustomerAccount(0, "INR");
        var ledgerAccountsWithEntries = Enum.GetValues<LedgerAccountType>()
            .Select(type => CreateLedgerAccount(type, 65, type switch
            {
                LedgerAccountType.Asset => "USD",
                LedgerAccountType.Liability => "EUR",
                LedgerAccountType.Equity => "GBP",
                LedgerAccountType.Income => "CAD",
                _ => "INR"
            }))
            .ToArray();
        var emptyLedgerAccount = CreateLedgerAccount(LedgerAccountType.Expense, 0, "JPY");
        var entries = ledgerAccountsWithEntries.SelectMany(account =>
        {
            LedgerEntrySeed[] accountEntries = account.AccountType is LedgerAccountType.Asset
                or LedgerAccountType.Expense
                    ?
                    [
                        Entry(null, account.Id, LedgerEntryType.Debit, 100),
                        Entry(null, account.Id, LedgerEntryType.Credit, 35)
                    ]
                    :
                    [
                        Entry(null, account.Id, LedgerEntryType.Credit, 100),
                        Entry(null, account.Id, LedgerEntryType.Debit, 35)
                    ];
            return accountEntries;
        }).ToArray();
        await database.SeedAsync(
            [customerAccount],
            [.. ledgerAccountsWithEntries, emptyLedgerAccount],
            entries);

        var report = await new LedgerReconciliationService(database.Context).ReconcileAsync();

        Assert.Equal(1, report.CustomerAccountsChecked);
        Assert.Equal(6, report.InternalLedgerAccountsChecked);
        Assert.Equal(7, report.TotalAccountsChecked);
        Assert.Equal(0, report.DiscrepancyCount);
        Assert.Empty(report.Discrepancies);
    }

    [Fact]
    public async Task Internal_discrepancies_preserve_currency_and_signed_difference()
    {
        await using var database = await TestDatabase.CreateAsync();
        var customerAccount = CreateCustomerAccount(0, "INR");
        var assetAccount = CreateLedgerAccount(LedgerAccountType.Asset, 100, "USD");
        var liabilityAccount = CreateLedgerAccount(LedgerAccountType.Liability, 40, "EUR");
        await database.SeedAsync(
            [customerAccount],
            [assetAccount, liabilityAccount],
            [
                Entry(null, assetAccount.Id, LedgerEntryType.Debit, 80),
                Entry(null, assetAccount.Id, LedgerEntryType.Credit, 20),
                Entry(null, liabilityAccount.Id, LedgerEntryType.Credit, 70),
                Entry(null, liabilityAccount.Id, LedgerEntryType.Debit, 20)
            ]);

        var report = await new LedgerReconciliationService(database.Context).ReconcileAsync();

        Assert.Equal(1, report.CustomerAccountsChecked);
        Assert.Equal(2, report.InternalLedgerAccountsChecked);
        Assert.Equal(2, report.DiscrepancyCount);
        Assert.Contains(report.Discrepancies, item =>
            item.AccountCategory == "Internal Ledger"
            && item.AccountId == assetAccount.Id
            && item.Currency == "USD"
            && item.StoredBalance == 100
            && item.CalculatedBalance == 60
            && item.Difference == 40);
        Assert.Contains(report.Discrepancies, item =>
            item.AccountCategory == "Internal Ledger"
            && item.AccountId == liabilityAccount.Id
            && item.Currency == "EUR"
            && item.StoredBalance == 40
            && item.CalculatedBalance == 50
            && item.Difference == -10);
    }

    [Fact]
    public async Task Empty_database_returns_a_valid_zero_discrepancy_report()
    {
        await using var database = await TestDatabase.CreateAsync();

        var report = await new LedgerReconciliationService(database.Context).ReconcileAsync();

        Assert.Equal(TimeSpan.Zero, report.ReconciliationTimestampUtc.Offset);
        Assert.Equal(0, report.CustomerAccountsChecked);
        Assert.Equal(0, report.InternalLedgerAccountsChecked);
        Assert.Equal(0, report.TotalAccountsChecked);
        Assert.Equal(0, report.DiscrepancyCount);
        Assert.Empty(report.Discrepancies);
    }

    [Fact]
    public async Task Reconciliation_does_not_modify_balances_ledger_entries_transactions_or_idempotency_records()
    {
        await using var database = await TestDatabase.CreateAsync();
        var customerAccount = CreateCustomerAccount(100, "INR");
        var assetAccount = CreateLedgerAccount(LedgerAccountType.Asset, 150, "USD");
        await database.SeedAsync(
            [customerAccount],
            [assetAccount],
            [
                Entry(customerAccount.Id, null, LedgerEntryType.Credit, 80),
                Entry(null, assetAccount.Id, LedgerEntryType.Debit, 100)
            ]);
        var before = await database.CaptureStateAsync();

        var report = await new LedgerReconciliationService(database.Context).ReconcileAsync();

        var after = await database.CaptureStateAsync();
        Assert.Equal(2, report.DiscrepancyCount);
        Assert.Equal(before.Accounts, after.Accounts);
        Assert.Equal(before.LedgerAccounts, after.LedgerAccounts);
        Assert.Equal(before.LedgerEntries, after.LedgerEntries);
        Assert.Equal(before.Transactions, after.Transactions);
        Assert.Equal(before.IdempotencyRecords, after.IdempotencyRecords);
    }

    private static Account CreateCustomerAccount(long balance, string currency) => new()
    {
        Id = Guid.NewGuid(),
        UserId = TestDatabase.UserId,
        AccountNumber = TestDatabase.NextAccountNumber(),
        AccountType = AccountType.Checking,
        Currency = currency,
        Balance = balance,
        Status = AccountStatus.Active,
        CreatedAt = DateTimeOffset.UtcNow
    };

    private static LedgerAccount CreateLedgerAccount(
        LedgerAccountType type,
        long balance,
        string currency) => new()
    {
        Id = Guid.NewGuid(),
        Code = $"RECON-{Guid.NewGuid():N}",
        Name = $"Reconciliation {type}",
        AccountType = type,
        Currency = currency,
        Balance = balance,
        CreatedAt = DateTimeOffset.UtcNow
    };

    private static LedgerEntrySeed Entry(
        Guid? accountId,
        Guid? ledgerAccountId,
        LedgerEntryType entryType,
        long amount) => new(accountId, ledgerAccountId, entryType, amount);

    private sealed record LedgerEntrySeed(
        Guid? AccountId,
        Guid? LedgerAccountId,
        LedgerEntryType EntryType,
        long Amount);

    private sealed record DatabaseState(
        AccountState[] Accounts,
        LedgerAccountState[] LedgerAccounts,
        LedgerEntryState[] LedgerEntries,
        TransactionState[] Transactions,
        IdempotencyRecordState[] IdempotencyRecords);

    private sealed record AccountState(
        Guid Id,
        Guid UserId,
        string AccountNumber,
        AccountType AccountType,
        string Currency,
        long Balance,
        AccountStatus Status,
        long Version,
        DateTimeOffset CreatedAt);

    private sealed record LedgerAccountState(
        Guid Id,
        string Code,
        string Name,
        LedgerAccountType AccountType,
        string Currency,
        long Balance,
        long Version,
        bool IsActive,
        DateTimeOffset CreatedAt);

    private sealed record LedgerEntryState(
        Guid Id,
        Guid TransactionId,
        Guid? AccountId,
        Guid? LedgerAccountId,
        LedgerEntryType EntryType,
        long Amount,
        long BalanceAfter,
        DateTimeOffset CreatedAt,
        bool IsPostingAnchor);

    private sealed record TransactionState(
        Guid Id,
        Guid? OriginalTransactionId,
        Guid? SourceAccountId,
        Guid? DestinationAccountId,
        long Amount,
        TransactionType Type,
        TransactionStatus Status,
        string? Description,
        DateTimeOffset CreatedAt);

    private sealed record IdempotencyRecordState(
        Guid Id,
        Guid UserId,
        string IdempotencyKey,
        string RequestHash,
        IdempotencyRecordStatus Status,
        int? ResponseStatusCode,
        string? ResponseBody,
        DateTimeOffset CreatedAt,
        DateTimeOffset ExpiresAt);

    private sealed class TestDatabase : IAsyncDisposable
    {
        private static long _accountNumber = 920000000000;
        public static readonly Guid UserId =
            Guid.Parse("8010c19e-5fae-48d0-a054-214022875ec1");

        private readonly SqliteConnection _connection;

        private TestDatabase(SqliteConnection connection, ApplicationDbContext context)
        {
            _connection = connection;
            Context = context;
        }

        public ApplicationDbContext Context { get; }

        public static string NextAccountNumber() =>
            Interlocked.Increment(ref _accountNumber).ToString("D12");

        public static async Task<TestDatabase> CreateAsync()
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite(connection)
                .Options;
            var context = new ApplicationDbContext(options);
            await context.Database.EnsureCreatedAsync();
            return new TestDatabase(connection, context);
        }

        public async Task SeedAsync(
            IReadOnlyCollection<Account> accounts,
            IReadOnlyCollection<LedgerAccount> ledgerAccounts,
            IReadOnlyCollection<LedgerEntrySeed> entries)
        {
            if (accounts.Count > 0)
            {
                Context.Users.Add(new User
                {
                    Id = UserId,
                    FullName = "Reconciliation test customer",
                    Email = "reconciliation-test@example.com",
                    NormalizedEmail = "RECONCILIATION-TEST@EXAMPLE.COM",
                    PasswordHash = "test-hash",
                    Role = UserRole.Customer
                });
            }

            Context.Accounts.AddRange(accounts);
            Context.LedgerAccounts.AddRange(ledgerAccounts);

            var anchorAccountId = accounts.FirstOrDefault()?.Id;
            foreach (var entry in entries)
            {
                if (anchorAccountId is not { } customerAccountId)
                {
                    throw new InvalidOperationException(
                        "Ledger-entry fixtures require a customer account transaction.");
                }

                var transactionId = Guid.NewGuid();
                Context.Transactions.Add(new Transaction
                {
                    Id = transactionId,
                    DestinationAccountId = customerAccountId,
                    Amount = entry.Amount,
                    Type = TransactionType.Deposit,
                    Status = TransactionStatus.Completed,
                    Description = "Reconciliation test posting",
                    CreatedAt = DateTimeOffset.UtcNow
                });
                Context.LedgerEntries.Add(new LedgerEntry
                {
                    Id = Guid.NewGuid(),
                    TransactionId = transactionId,
                    AccountId = entry.AccountId,
                    LedgerAccountId = entry.LedgerAccountId,
                    EntryType = entry.EntryType,
                    Amount = entry.Amount,
                    BalanceAfter = entry.Amount,
                    CreatedAt = DateTimeOffset.UtcNow
                });
            }

            if (accounts.Count > 0)
            {
                Context.IdempotencyRecords.Add(new IdempotencyRecord
                {
                    Id = Guid.NewGuid(),
                    UserId = UserId,
                    IdempotencyKey = $"reconciliation-{Guid.NewGuid():N}",
                    RequestHash = new string('b', 64),
                    Status = IdempotencyRecordStatus.InProgress,
                    ExpiresAt = DateTimeOffset.UtcNow.AddDays(1)
                });
            }

            await Context.SaveChangesAsync();
        }

        public async Task<DatabaseState> CaptureStateAsync()
        {
            var accounts = await Context.Accounts
                .AsNoTracking()
                .OrderBy(account => account.Id)
                .Select(account => new AccountState(
                    account.Id,
                    account.UserId,
                    account.AccountNumber,
                    account.AccountType,
                    account.Currency,
                    account.Balance,
                    account.Status,
                    account.Version,
                    account.CreatedAt))
                .ToArrayAsync();
            var ledgerAccounts = await Context.LedgerAccounts
                .AsNoTracking()
                .OrderBy(account => account.Id)
                .Select(account => new LedgerAccountState(
                    account.Id,
                    account.Code,
                    account.Name,
                    account.AccountType,
                    account.Currency,
                    account.Balance,
                    account.Version,
                    account.IsActive,
                    account.CreatedAt))
                .ToArrayAsync();
            var ledgerEntries = await Context.LedgerEntries
                .AsNoTracking()
                .OrderBy(entry => entry.Id)
                .Select(entry => new LedgerEntryState(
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
            var transactions = await Context.Transactions
                .AsNoTracking()
                .OrderBy(transaction => transaction.Id)
                .Select(transaction => new TransactionState(
                    transaction.Id,
                    transaction.OriginalTransactionId,
                    transaction.SourceAccountId,
                    transaction.DestinationAccountId,
                    transaction.Amount,
                    transaction.Type,
                    transaction.Status,
                    transaction.Description,
                    transaction.CreatedAt))
                .ToArrayAsync();
            var idempotencyRecords = await Context.IdempotencyRecords
                .AsNoTracking()
                .OrderBy(record => record.Id)
                .Select(record => new IdempotencyRecordState(
                    record.Id,
                    record.UserId,
                    record.IdempotencyKey,
                    record.RequestHash,
                    record.Status,
                    record.ResponseStatusCode,
                    record.ResponseBody,
                    record.CreatedAt,
                    record.ExpiresAt))
                .ToArrayAsync();

            return new DatabaseState(accounts, ledgerAccounts, ledgerEntries, transactions, idempotencyRecords);
        }

        public async ValueTask DisposeAsync()
        {
            await Context.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }
}
