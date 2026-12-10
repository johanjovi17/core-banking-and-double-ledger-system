using CoreBanking.Api.Data;
using CoreBanking.Api.DTOs;
using CoreBanking.Api.Models;
using CoreBanking.Api.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace CoreBanking.Api.Tests;

public sealed class TransferServiceTests
{
    private static readonly Guid CustomerId =
        Guid.Parse("71000000-0000-0000-0000-000000000001");
    private static readonly Guid OtherCustomerId =
        Guid.Parse("71000000-0000-0000-0000-000000000002");
    private static readonly Guid SourceAccountId =
        Guid.Parse("72000000-0000-0000-0000-000000000001");
    private static readonly Guid DestinationAccountId =
        Guid.Parse("72000000-0000-0000-0000-000000000002");
    private static readonly Guid ForeignSourceAccountId =
        Guid.Parse("72000000-0000-0000-0000-000000000003");
    private static readonly Guid FrozenSourceAccountId =
        Guid.Parse("72000000-0000-0000-0000-000000000004");
    private static readonly Guid FrozenDestinationAccountId =
        Guid.Parse("72000000-0000-0000-0000-000000000005");
    private static readonly Guid UsdDestinationAccountId =
        Guid.Parse("72000000-0000-0000-0000-000000000006");

    [Fact]
    public async Task Transfer_posts_two_entries_and_updates_both_customer_balances()
    {
        await using var database = await TestDatabase.CreateAsync();
        TransferResponseDto result;
        await using (var context = database.CreateContext())
        {
            result = await CreateService(context).TransferAsync(
                CustomerId,
                SourceAccountId,
                new TransferRequestDto
                {
                    DestinationAccountId = DestinationAccountId,
                    Amount = 200,
                    Description = "Own account transfer"
                });
        }

        await using var verification = database.CreateContext();
        var transaction = await verification.Transactions
            .SingleAsync(item => item.Id == result.Id);
        var entries = await verification.LedgerEntries
            .Where(entry => entry.TransactionId == result.Id)
            .ToArrayAsync();
        var source = await verification.Accounts
            .SingleAsync(account => account.Id == SourceAccountId);
        var destination = await verification.Accounts
            .SingleAsync(account => account.Id == DestinationAccountId);

        Assert.Equal(SourceAccountId, result.SourceAccountId);
        Assert.Equal(DestinationAccountId, result.DestinationAccountId);
        Assert.Equal(200L, result.Amount);
        Assert.Equal("INR", result.Currency);
        Assert.Equal(TransactionType.Transfer, result.Type);
        Assert.Equal(TransactionStatus.Completed, result.Status);
        Assert.Equal("Own account transfer", result.Description);
        Assert.Equal(SourceAccountId, transaction.SourceAccountId);
        Assert.Equal(DestinationAccountId, transaction.DestinationAccountId);
        Assert.Equal(200L, transaction.Amount);
        Assert.Equal(TransactionType.Transfer, transaction.Type);
        Assert.Equal(TransactionStatus.Completed, transaction.Status);
        Assert.Equal(2, entries.Length);
        Assert.Equal(200L, entries[0].Amount);
        Assert.Equal(entries[0].Amount, entries[1].Amount);
        Assert.Equal(
            entries.Sum(entry => entry.EntryType == LedgerEntryType.Debit ? entry.Amount : 0),
            entries.Sum(entry => entry.EntryType == LedgerEntryType.Credit ? entry.Amount : 0));
        Assert.Contains(entries, entry =>
            entry.AccountId == SourceAccountId
            && entry.LedgerAccountId is null
            && entry.EntryType == LedgerEntryType.Debit
            && entry.Amount == 200
            && entry.BalanceAfter == 800);
        Assert.Contains(entries, entry =>
            entry.AccountId == DestinationAccountId
            && entry.LedgerAccountId is null
            && entry.EntryType == LedgerEntryType.Credit
            && entry.Amount == 200
            && entry.BalanceAfter == 450);
        Assert.Single(entries, entry => entry.IsPostingAnchor);
        Assert.Equal(800L, source.Balance);
        Assert.Equal(2L, source.Version);
        Assert.Equal(450L, destination.Balance);
        Assert.Equal(2L, destination.Version);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Non_positive_amount_is_rejected_without_changes(long amount)
    {
        await using var database = await TestDatabase.CreateAsync();
        await AssertTransferFailureAsync(
            database,
            SourceAccountId,
            new TransferRequestDto
            {
                DestinationAccountId = DestinationAccountId,
                Amount = amount
            },
            TransferError.InvalidAmount);
        await AssertUnchangedAsync(database);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public async Task Missing_or_empty_destination_id_is_rejected(string? destinationId)
    {
        await using var database = await TestDatabase.CreateAsync();
        await AssertTransferFailureAsync(
            database,
            SourceAccountId,
            new TransferRequestDto
            {
                DestinationAccountId = destinationId is null
                    ? null
                    : Guid.Parse(destinationId),
                Amount = 100
            },
            TransferError.InvalidDestinationAccountId);
        await AssertUnchangedAsync(database);
    }

    [Fact]
    public async Task Missing_destination_is_rejected()
    {
        await using var database = await TestDatabase.CreateAsync();
        await AssertTransferFailureAsync(
            database,
            SourceAccountId,
            new TransferRequestDto
            {
                DestinationAccountId = Guid.NewGuid(),
                Amount = 100
            },
            TransferError.DestinationAccountNotFound);
        await AssertUnchangedAsync(database);
    }

    [Fact]
    public async Task Foreign_source_account_is_hidden_as_not_found()
    {
        await using var database = await TestDatabase.CreateAsync();
        await AssertTransferFailureAsync(
            database,
            ForeignSourceAccountId,
            new TransferRequestDto
            {
                DestinationAccountId = DestinationAccountId,
                Amount = 100
            },
            TransferError.SourceAccountNotFound);
        await AssertUnchangedAsync(database);
    }

    [Fact]
    public async Task Same_source_and_destination_is_rejected()
    {
        await using var database = await TestDatabase.CreateAsync();
        await AssertTransferFailureAsync(
            database,
            SourceAccountId,
            new TransferRequestDto
            {
                DestinationAccountId = SourceAccountId,
                Amount = 100
            },
            TransferError.SameAccount);
        await AssertUnchangedAsync(database);
    }

    [Theory]
    [InlineData("72000000-0000-0000-0000-000000000004", "72000000-0000-0000-0000-000000000002")]
    [InlineData("72000000-0000-0000-0000-000000000001", "72000000-0000-0000-0000-000000000005")]
    public async Task Frozen_source_or_destination_is_rejected(
        string sourceAccountValue,
        string destinationAccountValue)
    {
        await using var database = await TestDatabase.CreateAsync();
        await AssertTransferFailureAsync(
            database,
            Guid.Parse(sourceAccountValue),
            new TransferRequestDto
            {
                DestinationAccountId = Guid.Parse(destinationAccountValue),
                Amount = 100
            },
            TransferError.AccountNotActive);
        await AssertUnchangedAsync(database);
    }

    [Fact]
    public async Task Currency_mismatch_is_rejected()
    {
        await using var database = await TestDatabase.CreateAsync();
        await AssertTransferFailureAsync(
            database,
            SourceAccountId,
            new TransferRequestDto
            {
                DestinationAccountId = UsdDestinationAccountId,
                Amount = 100
            },
            TransferError.CurrencyMismatch);
        await AssertUnchangedAsync(database);
    }

    [Fact]
    public async Task Insufficient_source_balance_is_rejected()
    {
        await using var database = await TestDatabase.CreateAsync();
        await AssertTransferFailureAsync(
            database,
            SourceAccountId,
            new TransferRequestDto
            {
                DestinationAccountId = DestinationAccountId,
                Amount = 1_001
            },
            TransferError.InsufficientBalance);
        await AssertUnchangedAsync(database);
    }

    [Fact]
    public async Task Posting_failure_rolls_back_transaction_and_account_changes()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using (var context = database.CreateContext(new PostingFailureInterceptor()))
        {
            await Assert.ThrowsAsync<LedgerPostingConflictException>(() =>
                CreateService(context).TransferAsync(
                    CustomerId,
                    SourceAccountId,
                    new TransferRequestDto
                    {
                        DestinationAccountId = DestinationAccountId,
                        Amount = 100
                    }));
        }

        await AssertUnchangedAsync(database);
    }

    [Fact]
    public async Task Simulated_concurrency_conflict_rolls_back_transfer()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using (var context = database.CreateContext(new ConcurrencyConflictInterceptor()))
        {
            await Assert.ThrowsAsync<LedgerPostingConflictException>(() =>
                CreateService(context).TransferAsync(
                    CustomerId,
                    SourceAccountId,
                    new TransferRequestDto
                    {
                        DestinationAccountId = DestinationAccountId,
                        Amount = 100
                    }));
        }

        await AssertUnchangedAsync(database);
    }

    private static TransferService CreateService(ApplicationDbContext context) =>
        new(context, new LedgerPostingService(context));

    private static async Task AssertTransferFailureAsync(
        TestDatabase database,
        Guid sourceAccountId,
        TransferRequestDto request,
        TransferError expectedError)
    {
        await using var context = database.CreateContext();
        var exception = await Assert.ThrowsAsync<TransferException>(() =>
            CreateService(context).TransferAsync(CustomerId, sourceAccountId, request));
        Assert.Equal(expectedError, exception.Error);
    }

    private static async Task AssertUnchangedAsync(TestDatabase database)
    {
        await using var context = database.CreateContext();
        Assert.Equal(1_000L, (await context.Accounts
            .SingleAsync(account => account.Id == SourceAccountId)).Balance);
        Assert.Equal(1L, (await context.Accounts
            .SingleAsync(account => account.Id == SourceAccountId)).Version);
        Assert.Equal(250L, (await context.Accounts
            .SingleAsync(account => account.Id == DestinationAccountId)).Balance);
        Assert.Equal(1L, (await context.Accounts
            .SingleAsync(account => account.Id == DestinationAccountId)).Version);
        Assert.Empty(await context.Transactions.ToListAsync());
        Assert.Empty(await context.LedgerEntries.ToListAsync());
    }

    private sealed class TestDatabase : IAsyncDisposable
    {
        private TestDatabase(SqliteConnection connection) => Connection = connection;

        private SqliteConnection Connection { get; }

        public static async Task<TestDatabase> CreateAsync()
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var database = new TestDatabase(connection);
            await using var context = database.CreateContext();
            await context.Database.EnsureCreatedAsync();
            context.Users.AddRange(
                CreateUser(CustomerId, "transfer-customer@example.com"),
                CreateUser(OtherCustomerId, "transfer-other@example.com"));
            context.Accounts.AddRange(
                CreateAccount(SourceAccountId, CustomerId, "123456789031", 1_000),
                CreateAccount(DestinationAccountId, OtherCustomerId, "123456789032", 250),
                CreateAccount(ForeignSourceAccountId, OtherCustomerId, "123456789033", 600),
                CreateAccount(
                    FrozenSourceAccountId,
                    CustomerId,
                    "123456789034",
                    500,
                    AccountStatus.Frozen),
                CreateAccount(
                    FrozenDestinationAccountId,
                    OtherCustomerId,
                    "123456789035",
                    100,
                    AccountStatus.Frozen),
                CreateAccount(
                    UsdDestinationAccountId,
                    OtherCustomerId,
                    "123456789036",
                    250,
                    currency: "USD"));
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
            FullName = "Transfer Test User",
            Email = email,
            NormalizedEmail = email.ToUpperInvariant(),
            PasswordHash = "test-hash",
            Role = UserRole.Customer
        };

        private static Account CreateAccount(
            Guid id,
            Guid ownerId,
            string accountNumber,
            long balance,
            AccountStatus status = AccountStatus.Active,
            string currency = "INR") => new()
        {
            Id = id,
            UserId = ownerId,
            AccountNumber = accountNumber,
            AccountType = AccountType.Checking,
            Currency = currency,
            Balance = balance,
            Status = status,
            Version = 1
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
                    new DbUpdateConcurrencyException("Simulated transfer posting failure."))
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
                        "Simulated concurrent transfer posting conflict."))
                : ValueTask.FromResult(result);
        }
    }
}
