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

public sealed class WithdrawalServiceTests
{
    private static readonly Guid CustomerId =
        Guid.Parse("61000000-0000-0000-0000-000000000001");
    private static readonly Guid OtherCustomerId =
        Guid.Parse("61000000-0000-0000-0000-000000000002");
    private static readonly Guid CustomerAccountId =
        Guid.Parse("62000000-0000-0000-0000-000000000001");
    private static readonly Guid ForeignAccountId =
        Guid.Parse("62000000-0000-0000-0000-000000000002");
    private static readonly Guid FrozenAccountId =
        Guid.Parse("62000000-0000-0000-0000-000000000003");
    private static readonly Guid CashAccountId =
        Guid.Parse("63000000-0000-0000-0000-000000000001");
    private static readonly JsonSerializerOptions ResponseJsonOptions =
        new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task Withdrawal_posts_balanced_entries_and_decreases_both_balances()
    {
        await using var database = await TestDatabase.CreateAsync();
        WithdrawalResponseDto response;
        await using (var context = database.CreateContext())
        {
            var result = await CreateService(context).WithdrawAsync(
                CustomerId,
                CustomerAccountId,
                "successful-withdrawal",
                new WithdrawalRequestDto { Amount = 100, Description = "Cash withdrawal" });
            Assert.Equal(StatusCodes.Status201Created, result.StatusCode);
            Assert.False(result.IsReplay);
            response = JsonSerializer.Deserialize<WithdrawalResponseDto>(
                result.ResponseBody,
                ResponseJsonOptions)!;
        }

        await using var verification = database.CreateContext();
        var transaction = await verification.Transactions.SingleAsync(item => item.Id == response.Id);
        var entries = await verification.LedgerEntries
            .Where(entry => entry.TransactionId == response.Id)
            .ToArrayAsync();
        var customer = await verification.Accounts
            .SingleAsync(account => account.Id == CustomerAccountId);
        var cash = await verification.LedgerAccounts
            .SingleAsync(account => account.Id == CashAccountId);

        Assert.Equal(CustomerAccountId, response.SourceAccountId);
        Assert.Equal(100L, response.Amount);
        Assert.Equal("INR", response.Currency);
        Assert.Equal(TransactionType.Withdrawal, response.Type);
        Assert.Equal(TransactionStatus.Completed, response.Status);
        Assert.Equal("Cash withdrawal", response.Description);
        Assert.Equal(TransactionType.Withdrawal, transaction.Type);
        Assert.Equal(TransactionStatus.Completed, transaction.Status);
        Assert.Equal(CustomerAccountId, transaction.SourceAccountId);
        Assert.Null(transaction.DestinationAccountId);
        Assert.Equal(2, entries.Length);
        Assert.Contains(entries, entry =>
            entry.AccountId == CustomerAccountId
            && entry.LedgerAccountId is null
            && entry.EntryType == LedgerEntryType.Debit
            && entry.Amount == 100
            && entry.BalanceAfter == 400);
        Assert.Contains(entries, entry =>
            entry.LedgerAccountId == CashAccountId
            && entry.AccountId is null
            && entry.EntryType == LedgerEntryType.Credit
            && entry.Amount == 100
            && entry.BalanceAfter == 150);
        Assert.Equal(400L, customer.Balance);
        Assert.Equal(4L, customer.Version);
        Assert.Equal(150L, cash.Balance);
        Assert.Equal(3L, cash.Version);
    }

    [Fact]
    public async Task Replaying_completed_withdrawal_returns_stored_body_without_posting_again()
    {
        await using var database = await TestDatabase.CreateAsync();
        const string idempotencyKey = "service-withdrawal-replay";
        string originalResponseBody;

        await using (var context = database.CreateContext())
        {
            var first = await CreateService(context).WithdrawAsync(
                CustomerId,
                CustomerAccountId,
                idempotencyKey,
                new WithdrawalRequestDto { Amount = 100, Description = "Same request" });
            originalResponseBody = first.ResponseBody;
            Assert.False(first.IsReplay);
        }

        await using (var context = database.CreateContext())
        {
            var replay = await CreateService(context).WithdrawAsync(
                CustomerId,
                CustomerAccountId,
                idempotencyKey,
                new WithdrawalRequestDto { Amount = 100, Description = "Same request" });

            Assert.True(replay.IsReplay);
            Assert.Equal(StatusCodes.Status201Created, replay.StatusCode);
            Assert.Equal(originalResponseBody, replay.ResponseBody);
        }

        await using var verification = database.CreateContext();
        Assert.Single(await verification.Transactions.ToListAsync());
        Assert.Equal(2, await verification.LedgerEntries.CountAsync());
        Assert.Single(await verification.IdempotencyRecords.ToListAsync());
        Assert.Equal(
            400,
            (await verification.Accounts.SingleAsync(
                account => account.Id == CustomerAccountId)).Balance);
        Assert.Equal(
            150,
            (await verification.LedgerAccounts.SingleAsync(
                account => account.Id == CashAccountId)).Balance);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Non_positive_amount_is_rejected_without_changes(long amount)
    {
        await using var database = await TestDatabase.CreateAsync();
        await AssertWithdrawalFailureAsync(
            database,
            CustomerAccountId,
            amount,
            WithdrawalError.InvalidAmount);
        await AssertUnchangedAsync(database);
    }

    [Fact]
    public async Task Nonexistent_and_foreign_accounts_return_same_error()
    {
        await using var database = await TestDatabase.CreateAsync();
        await AssertWithdrawalFailureAsync(
            database,
            Guid.NewGuid(),
            100,
            WithdrawalError.AccountNotFound);
        await AssertWithdrawalFailureAsync(
            database,
            ForeignAccountId,
            100,
            WithdrawalError.AccountNotFound);
        await AssertUnchangedAsync(database);
    }

    [Fact]
    public async Task Frozen_account_is_rejected_without_changes()
    {
        await using var database = await TestDatabase.CreateAsync();
        await AssertWithdrawalFailureAsync(
            database,
            FrozenAccountId,
            100,
            WithdrawalError.AccountNotActive);
        await AssertUnchangedAsync(database);
    }

    [Fact]
    public async Task Insufficient_customer_balance_is_rejected_without_changes()
    {
        await using var database = await TestDatabase.CreateAsync();
        await AssertWithdrawalFailureAsync(
            database,
            CustomerAccountId,
            501,
            WithdrawalError.InsufficientCustomerBalance);
        await AssertUnchangedAsync(database);
    }

    [Theory]
    [InlineData(CashAccountState.Missing, WithdrawalError.CashLedgerAccountUnavailable)]
    [InlineData(CashAccountState.Inactive, WithdrawalError.CashLedgerAccountUnavailable)]
    [InlineData(CashAccountState.WrongType, WithdrawalError.CashLedgerAccountUnavailable)]
    [InlineData(CashAccountState.WrongCurrency, WithdrawalError.CashLedgerAccountUnavailable)]
    [InlineData(CashAccountState.InsufficientBalance, WithdrawalError.InsufficientCashBalance)]
    public async Task Invalid_or_insufficient_cash_account_is_rejected(
        CashAccountState cashState,
        WithdrawalError expectedError)
    {
        await using var database = await TestDatabase.CreateAsync(cashState);
        await AssertWithdrawalFailureAsync(
            database,
            CustomerAccountId,
            251,
            expectedError);
        await AssertUnchangedAsync(
            database,
            cashState == CashAccountState.InsufficientBalance ? 200 : 250);
    }

    [Fact]
    public async Task Posting_failure_rolls_back_transaction_and_balances()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using (var context = database.CreateContext(new PostingFailureInterceptor()))
        {
            await Assert.ThrowsAsync<LedgerPostingConflictException>(() =>
                CreateService(context).WithdrawAsync(
                    CustomerId,
                    CustomerAccountId,
                    "posting-failure",
                    new WithdrawalRequestDto { Amount = 100 }));
        }

        await AssertUnchangedAsync(database);
    }

    [Fact]
    public async Task Completion_failure_rolls_back_withdrawal_and_idempotency_record()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using (var context = database.CreateContext(new CompletionFailureInterceptor()))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                CreateService(context).WithdrawAsync(
                    CustomerId,
                    CustomerAccountId,
                    "completion-failure",
                    new WithdrawalRequestDto { Amount = 100 }));
        }

        await AssertUnchangedAsync(database);
    }

    [Fact]
    public async Task Retry_required_claim_failure_rolls_back_without_processing_withdrawal()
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
                CreateService(context).WithdrawAsync(
                    CustomerId,
                    CustomerAccountId,
                    idempotencyKey,
                    new WithdrawalRequestDto { Amount = 100 }));
        }

        await AssertUnchangedAsync(database, expectedIdempotencyRecordCount: 1);
    }

    [Fact]
    public async Task Concurrent_posting_conflict_rolls_back_withdrawal()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using (var context = database.CreateContext(new ConcurrencyConflictInterceptor()))
        {
            await Assert.ThrowsAsync<LedgerPostingConflictException>(() =>
                CreateService(context).WithdrawAsync(
                    CustomerId,
                    CustomerAccountId,
                    "concurrent-posting-conflict",
                    new WithdrawalRequestDto { Amount = 100 }));
        }

        await AssertUnchangedAsync(database);
    }

    private static WithdrawalService CreateService(ApplicationDbContext context)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Deposits:CashLedgerAccountCodes:INR"] = "CASH-INR"
            })
            .Build();
        return new WithdrawalService(
            context,
            new LedgerPostingService(context),
            configuration,
            new IdempotencyCoordinator(context, Options.Create(new IdempotencyOptions())),
            new RequestHashService());
    }

    private static async Task AssertWithdrawalFailureAsync(
        TestDatabase database,
        Guid accountId,
        long amount,
        WithdrawalError expectedError)
    {
        await using var context = database.CreateContext();
        var exception = await Assert.ThrowsAsync<WithdrawalException>(() =>
            CreateService(context).WithdrawAsync(
                CustomerId,
                accountId,
                Guid.NewGuid().ToString("N"),
                new WithdrawalRequestDto { Amount = amount }));
        Assert.Equal(expectedError, exception.Error);
    }

    private static async Task AssertUnchangedAsync(
        TestDatabase database,
        long expectedCashBalance = 250,
        int expectedIdempotencyRecordCount = 0)
    {
        await using var context = database.CreateContext();
        var customer = await context.Accounts.SingleAsync(account => account.Id == CustomerAccountId);
        var cash = await context.LedgerAccounts.SingleAsync(account => account.Id == CashAccountId);
        Assert.Equal(500L, customer.Balance);
        Assert.Equal(3L, customer.Version);
        Assert.Equal(expectedCashBalance, cash.Balance);
        Assert.Equal(2L, cash.Version);
        Assert.Empty(await context.Transactions.ToListAsync());
        Assert.Empty(await context.LedgerEntries.ToListAsync());
        Assert.Equal(
            expectedIdempotencyRecordCount,
            await context.IdempotencyRecords.CountAsync());
    }

    public enum CashAccountState
    {
        Valid,
        Missing,
        Inactive,
        WrongType,
        WrongCurrency,
        InsufficientBalance
    }

    private sealed class TestDatabase : IAsyncDisposable
    {
        private TestDatabase(SqliteConnection connection) => Connection = connection;

        private SqliteConnection Connection { get; }

        public static async Task<TestDatabase> CreateAsync(
            CashAccountState cashState = CashAccountState.Valid)
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var database = new TestDatabase(connection);
            await using var context = database.CreateContext();
            await context.Database.EnsureCreatedAsync();
            context.Users.AddRange(
                CreateUser(CustomerId, "withdraw-customer@example.com"),
                CreateUser(OtherCustomerId, "withdraw-other@example.com"));
            context.Accounts.AddRange(
                CreateCustomerAccount(CustomerAccountId, CustomerId, "123456789021"),
                CreateCustomerAccount(ForeignAccountId, OtherCustomerId, "123456789022"),
                CreateCustomerAccount(
                    FrozenAccountId,
                    CustomerId,
                    "123456789023",
                    AccountStatus.Frozen));
            context.LedgerAccounts.Add(CreateCashAccount(cashState));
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
            FullName = "Withdrawal Test User",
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
            Balance = state == CashAccountState.InsufficientBalance ? 200 : 250,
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

    private sealed class ConcurrencyConflictInterceptor : SaveChangesInterceptor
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
                    new DbUpdateConcurrencyException(
                        "Simulated competing account update during withdrawal posting."))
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
