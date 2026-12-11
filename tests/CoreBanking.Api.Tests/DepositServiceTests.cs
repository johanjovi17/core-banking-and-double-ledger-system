using System.Text.Json;
using CoreBanking.Api.Data;
using CoreBanking.Api.DTOs;
using CoreBanking.Api.Models;
using CoreBanking.Api.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace CoreBanking.Api.Tests;

public sealed class DepositServiceTests
{
    private static readonly Guid CustomerId =
        Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid OtherCustomerId =
        Guid.Parse("10000000-0000-0000-0000-000000000002");
    private static readonly Guid CustomerAccountId =
        Guid.Parse("20000000-0000-0000-0000-000000000001");
    private static readonly Guid ForeignAccountId =
        Guid.Parse("20000000-0000-0000-0000-000000000002");
    private static readonly Guid FrozenAccountId =
        Guid.Parse("20000000-0000-0000-0000-000000000003");
    private static readonly Guid CashAccountId =
        Guid.Parse("30000000-0000-0000-0000-000000000001");
    private static readonly Guid ExistingTransactionId =
        Guid.Parse("40000000-0000-0000-0000-000000000001");
    private static readonly JsonSerializerOptions ResponseJsonOptions =
        new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task Deposit_posts_balanced_entries_and_updates_both_balances()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using (var context = database.CreateContext())
        {
            var result = await CreateService(context).DepositAsync(
                CustomerId,
                CustomerAccountId,
                "successful-deposit",
                new DepositRequestDto
                {
                    Amount = 100_000,
                    Description = "Cash deposit"
                });

            Assert.Equal(StatusCodes.Status201Created, result.StatusCode);
            Assert.False(result.IsReplay);
            var response = JsonSerializer.Deserialize<DepositResponseDto>(
                result.ResponseBody,
                ResponseJsonOptions);
            Assert.NotNull(response);
            Assert.NotEqual(Guid.Empty, response.Id);
            Assert.Equal(CustomerAccountId, response.DestinationAccountId);
            Assert.Equal(100_000L, response.Amount);
            Assert.Equal("INR", response.Currency);
            Assert.Equal(TransactionType.Deposit, response.Type);
            Assert.Equal(TransactionStatus.Completed, response.Status);
            Assert.Equal("Cash deposit", response.Description);
        }

        await using var verification = database.CreateContext();
        var transaction = await verification.Transactions.SingleAsync(
            item => item.Id != ExistingTransactionId);
        var entries = await verification.LedgerEntries
            .Where(entry => entry.TransactionId == transaction.Id)
            .ToArrayAsync();
        var customerAccount = await verification.Accounts
            .SingleAsync(account => account.Id == CustomerAccountId);
        var cashAccount = await verification.LedgerAccounts
            .SingleAsync(account => account.Id == CashAccountId);

        Assert.Equal(2, entries.Length);
        Assert.Contains(entries, entry =>
            entry.LedgerAccountId == CashAccountId
            && entry.AccountId is null
            && entry.EntryType == LedgerEntryType.Debit
            && entry.Amount == 100_000
            && entry.BalanceAfter == 100_250);
        Assert.Contains(entries, entry =>
            entry.AccountId == CustomerAccountId
            && entry.LedgerAccountId is null
            && entry.EntryType == LedgerEntryType.Credit
            && entry.Amount == 100_000
            && entry.BalanceAfter == 100_500);
        Assert.Single(entries, entry => entry.IsPostingAnchor);
        Assert.Null(transaction.SourceAccountId);
        Assert.Equal(CustomerAccountId, transaction.DestinationAccountId);
        Assert.Equal(100_500L, customerAccount.Balance);
        Assert.Equal(100_250L, cashAccount.Balance);
    }

    [Fact]
    public async Task Replaying_completed_deposit_returns_stored_body_without_posting_again()
    {
        await using var database = await TestDatabase.CreateAsync();
        const string idempotencyKey = "service-replay-key";
        string originalResponseBody;

        await using (var context = database.CreateContext())
        {
            var firstResult = await CreateService(context).DepositAsync(
                CustomerId,
                CustomerAccountId,
                idempotencyKey,
                new DepositRequestDto { Amount = 100, Description = "Same request" });
            originalResponseBody = firstResult.ResponseBody;
            Assert.False(firstResult.IsReplay);
        }

        await using (var context = database.CreateContext())
        {
            var replay = await CreateService(context).DepositAsync(
                CustomerId,
                CustomerAccountId,
                idempotencyKey,
                new DepositRequestDto { Amount = 100, Description = "Same request" });

            Assert.True(replay.IsReplay);
            Assert.Equal(StatusCodes.Status201Created, replay.StatusCode);
            Assert.Equal(originalResponseBody, replay.ResponseBody);
        }

        await using var verification = database.CreateContext();
        Assert.Equal(2, await verification.Transactions.CountAsync());
        Assert.Equal(4, await verification.LedgerEntries.CountAsync());
        Assert.Equal(1, await verification.IdempotencyRecords.CountAsync());
        Assert.Equal(
            600,
            (await verification.Accounts.SingleAsync(
                account => account.Id == CustomerAccountId)).Balance);
        Assert.Equal(
            350,
            (await verification.LedgerAccounts.SingleAsync(
                account => account.Id == CashAccountId)).Balance);
    }

    [Fact]
    public async Task Completion_failure_rolls_back_deposit_and_idempotency_record()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using (var context = database.CreateContext(new CompletionFailureInterceptor()))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                CreateService(context).DepositAsync(
                    CustomerId,
                    CustomerAccountId,
                    "completion-failure",
                    new DepositRequestDto { Amount = 100 }));
        }

        await AssertUnchangedAsync(database);
    }

    [Fact]
    public async Task Retry_required_claim_failure_rolls_back_without_processing_deposit()
    {
        await using var database = await TestDatabase.CreateAsync();
        const string idempotencyKey = "retry-required";
        await using (var setupContext = database.CreateContext())
        {
            setupContext.IdempotencyRecords.Add(new IdempotencyRecord
            {
                Id = Guid.NewGuid(),
                UserId = CustomerId,
                IdempotencyKey = idempotencyKey,
                RequestHash = new string('A', 64),
                Status = IdempotencyRecordStatus.InProgress,
                CreatedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddHours(24)
            });
            await setupContext.SaveChangesAsync();
        }

        var interceptor = new HideFirstIdempotencyRecordReadInterceptor();
        interceptor.ArmNextRead();
        await using (var context = database.CreateContext(interceptor))
        {
            await Assert.ThrowsAsync<IdempotencyClaimRetryRequiredException>(() =>
                CreateService(context).DepositAsync(
                    CustomerId,
                    CustomerAccountId,
                    idempotencyKey,
                    new DepositRequestDto { Amount = 100 }));
        }

        await AssertUnchangedAsync(database, expectedIdempotencyRecordCount: 1);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Non_positive_amount_is_rejected_without_changes(long amount)
    {
        await using var database = await TestDatabase.CreateAsync();

        await using (var context = database.CreateContext())
        {
            var exception = await Assert.ThrowsAsync<DepositException>(() =>
                CreateService(context).DepositAsync(
                    CustomerId,
                    CustomerAccountId,
                    $"invalid-amount-{amount}",
                    new DepositRequestDto { Amount = amount }));
            Assert.Equal(DepositError.InvalidAmount, exception.Error);
        }

        await AssertUnchangedAsync(database);
    }

    [Fact]
    public async Task Missing_account_is_rejected_without_changes()
    {
        await using var database = await TestDatabase.CreateAsync();
        await AssertDepositFailureAsync(
            database,
            Guid.NewGuid(),
            DepositError.AccountNotFound);
        await AssertUnchangedAsync(database);
    }

    [Fact]
    public async Task Another_customers_account_is_rejected_without_disclosing_ownership()
    {
        await using var database = await TestDatabase.CreateAsync();
        await AssertDepositFailureAsync(
            database,
            ForeignAccountId,
            DepositError.AccountNotFound);
        await AssertUnchangedAsync(database);
    }

    [Fact]
    public async Task Frozen_account_is_rejected_without_changes()
    {
        await using var database = await TestDatabase.CreateAsync();
        await AssertDepositFailureAsync(
            database,
            FrozenAccountId,
            DepositError.AccountNotActive);
        await AssertUnchangedAsync(database);
    }

    [Theory]
    [InlineData(CashAccountState.Missing)]
    [InlineData(CashAccountState.Inactive)]
    [InlineData(CashAccountState.WrongType)]
    [InlineData(CashAccountState.WrongCurrency)]
    public async Task Invalid_configured_cash_ledger_account_is_rejected(
        CashAccountState cashAccountState)
    {
        await using var database = await TestDatabase.CreateAsync(cashAccountState);

        await AssertDepositFailureAsync(
            database,
            CustomerAccountId,
            DepositError.CashLedgerAccountUnavailable);
        await AssertUnchangedAsync(database);
    }

    [Fact]
    public async Task Posting_failure_rolls_back_transaction_entries_and_balances()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using (var context = database.CreateContext(new PostingFailureInterceptor()))
        {
            await Assert.ThrowsAsync<LedgerPostingConflictException>(() =>
                CreateService(context).DepositAsync(
                    CustomerId,
                    CustomerAccountId,
                    "posting-failure",
                    new DepositRequestDto { Amount = 100 }));
        }

        await AssertUnchangedAsync(database);
    }

    private static DepositService CreateService(ApplicationDbContext context)
    {
        var settings = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Deposits:CashLedgerAccountCodes:INR"] = "CASH-INR"
            })
            .Build();
        var idempotencyCoordinator = new IdempotencyCoordinator(
            context,
            Options.Create(new IdempotencyOptions()));
        return new DepositService(
            context,
            new LedgerPostingService(context),
            settings,
            idempotencyCoordinator,
            new RequestHashService());
    }

    private static async Task AssertDepositFailureAsync(
        TestDatabase database,
        Guid accountId,
        DepositError expectedError)
    {
        await using var context = database.CreateContext();
        var exception = await Assert.ThrowsAsync<DepositException>(() =>
            CreateService(context).DepositAsync(
                CustomerId,
                accountId,
                Guid.NewGuid().ToString("N"),
                new DepositRequestDto { Amount = 100 }));
        Assert.Equal(expectedError, exception.Error);
    }

    private static async Task AssertUnchangedAsync(
        TestDatabase database,
        int expectedIdempotencyRecordCount = 0)
    {
        await using var context = database.CreateContext();
        var customerAccount = await context.Accounts
            .SingleAsync(account => account.Id == CustomerAccountId);
        var cashAccount = await context.LedgerAccounts
            .SingleAsync(account => account.Id == CashAccountId);
        var existingEntries = await context.LedgerEntries
            .Where(entry => entry.TransactionId == ExistingTransactionId)
            .ToArrayAsync();

        Assert.Equal(500L, customerAccount.Balance);
        Assert.Equal(3L, customerAccount.Version);
        Assert.Equal(250L, cashAccount.Balance);
        Assert.Equal(2L, cashAccount.Version);
        Assert.Equal(1, await context.Transactions.CountAsync());
        Assert.Equal(
            expectedIdempotencyRecordCount,
            await context.IdempotencyRecords.CountAsync());
        Assert.Equal(2, existingEntries.Length);
        Assert.Contains(existingEntries, entry =>
            entry.LedgerAccountId == CashAccountId
            && entry.EntryType == LedgerEntryType.Debit
            && entry.Amount == 250
            && entry.BalanceAfter == 250
            && entry.IsPostingAnchor);
        Assert.Contains(existingEntries, entry =>
            entry.AccountId == CustomerAccountId
            && entry.EntryType == LedgerEntryType.Credit
            && entry.Amount == 250
            && entry.BalanceAfter == 500
            && !entry.IsPostingAnchor);
        Assert.Equal(
            TransactionStatus.Completed,
            (await context.Transactions.SingleAsync()).Status);
    }

    public enum CashAccountState
    {
        Valid,
        Missing,
        Inactive,
        WrongType,
        WrongCurrency
    }

    private sealed class TestDatabase : IAsyncDisposable
    {
        private TestDatabase(SqliteConnection connection)
        {
            Connection = connection;
        }

        private SqliteConnection Connection { get; }

        public static async Task<TestDatabase> CreateAsync(
            CashAccountState cashAccountState = CashAccountState.Valid)
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var database = new TestDatabase(connection);
            await using var context = database.CreateContext();
            await context.Database.EnsureCreatedAsync();

            context.Users.AddRange(
                CreateUser(CustomerId, "customer@example.com"),
                CreateUser(OtherCustomerId, "other@example.com"));
            context.Accounts.AddRange(
                CreateCustomerAccount(CustomerAccountId, CustomerId, "123456789011"),
                CreateCustomerAccount(ForeignAccountId, OtherCustomerId, "123456789012"),
                CreateCustomerAccount(
                    FrozenAccountId,
                    CustomerId,
                    "123456789013",
                    AccountStatus.Frozen));
            context.LedgerAccounts.Add(CreateCashAccount(cashAccountState));
            context.Transactions.Add(new Transaction
            {
                Id = ExistingTransactionId,
                DestinationAccountId = CustomerAccountId,
                Amount = 250,
                Type = TransactionType.Deposit,
                Status = TransactionStatus.Completed
            });
            await context.SaveChangesAsync();

            context.LedgerEntries.AddRange(
                new LedgerEntry
                {
                    Id = Guid.NewGuid(),
                    TransactionId = ExistingTransactionId,
                    LedgerAccountId = CashAccountId,
                    EntryType = LedgerEntryType.Debit,
                    Amount = 250,
                    BalanceAfter = 250,
                    IsPostingAnchor = true
                },
                new LedgerEntry
                {
                    Id = Guid.NewGuid(),
                    TransactionId = ExistingTransactionId,
                    AccountId = CustomerAccountId,
                    EntryType = LedgerEntryType.Credit,
                    Amount = 250,
                    BalanceAfter = 500
                });
            await context.SaveChangesAsync();
            return database;
        }

        public ApplicationDbContext CreateContext(params IInterceptor[] interceptors) =>
            new(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite(Connection)
                .AddInterceptors(interceptors)
                .Options);

        public async ValueTask DisposeAsync() => await Connection.DisposeAsync();

        private static User CreateUser(Guid id, string email) => new()
        {
            Id = id,
            FullName = "Deposit Test User",
            Email = email,
            NormalizedEmail = email.ToUpperInvariant(),
            PasswordHash = "test-hash",
            Role = UserRole.Customer
        };

        private static Account CreateCustomerAccount(
            Guid id,
            Guid userId,
            string accountNumber,
            AccountStatus status = AccountStatus.Active) => new()
        {
            Id = id,
            UserId = userId,
            AccountNumber = accountNumber,
            AccountType = AccountType.Checking,
            Currency = "INR",
            Balance = id == CustomerAccountId ? 500 : 0,
            Version = id == CustomerAccountId ? 3 : 1,
            Status = status
        };

        private static LedgerAccount CreateCashAccount(CashAccountState state) => new()
        {
            Id = CashAccountId,
            Code = state == CashAccountState.Missing ? "OTHER-ASSET-INR" : "CASH-INR",
            Name = "Bank Cash - INR",
            AccountType = state == CashAccountState.WrongType
                ? LedgerAccountType.Liability
                : LedgerAccountType.Asset,
            Currency = state == CashAccountState.WrongCurrency ? "USD" : "INR",
            Balance = 250,
            Version = 2,
            IsActive = state != CashAccountState.Inactive
        };
    }

    private sealed class PostingFailureInterceptor : SaveChangesInterceptor
    {
        private int _saveCount;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            _saveCount++;
            return _saveCount == 2
                ? ValueTask.FromException<InterceptionResult<int>>(
                    new DbUpdateConcurrencyException("Simulated posting failure."))
                : ValueTask.FromResult(result);
        }
    }

    private sealed class CompletionFailureInterceptor : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context?.ChangeTracker
                    .Entries<IdempotencyRecord>()
                    .Any(entry => entry.State == EntityState.Modified) == true)
            {
                return ValueTask.FromException<InterceptionResult<int>>(
                    new InvalidOperationException("Simulated completion failure."));
            }

            return ValueTask.FromResult(result);
        }
    }
}
