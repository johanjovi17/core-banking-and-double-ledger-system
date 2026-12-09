using CoreBanking.Api.Data;
using CoreBanking.Api.Models;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace CoreBanking.Api.Tests;

public sealed class LedgerEntryImmutabilityTests
{
    private static readonly Guid UserId =
        Guid.Parse("8010c19e-5fae-48d0-a054-214022875ec1");

    private static readonly Guid AccountId =
        Guid.Parse("10000000-0000-0000-0000-000000000001");

    private static readonly Guid TransactionId =
        Guid.Parse("20000000-0000-0000-0000-000000000001");

    private const string ImmutabilityError =
        "Ledger entries are immutable; updates and deletions are not allowed.";

    [Fact]
    public async Task New_ledger_entry_can_be_inserted_and_unchanged_entry_can_be_saved()
    {
        await using var database = await TestDatabase.CreateAsync();
        var context = database.Context;

        context.LedgerEntries.Add(CreateEntry());
        Assert.Equal(1, context.SaveChanges());
        Assert.Equal(0, await context.SaveChangesAsync());
        Assert.Equal(1, await context.LedgerEntries.CountAsync());
    }

    [Fact]
    public async Task Updating_existing_ledger_entry_with_SaveChanges_is_rejected()
    {
        await using var database = await TestDatabase.CreateWithLedgerEntryAsync();
        var entry = await database.Context.LedgerEntries.SingleAsync();
        entry.Amount++;

        var exception = Assert.Throws<InvalidOperationException>(
            () => database.Context.SaveChanges());

        Assert.Equal(ImmutabilityError, exception.Message);
    }

    [Fact]
    public async Task Updating_existing_ledger_entry_with_SaveChangesAsync_is_rejected()
    {
        await using var database = await TestDatabase.CreateWithLedgerEntryAsync();
        var entry = await database.Context.LedgerEntries.SingleAsync();
        entry.Amount++;

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => database.Context.SaveChangesAsync());

        Assert.Equal(ImmutabilityError, exception.Message);
    }

    [Fact]
    public async Task Deleting_existing_ledger_entry_with_SaveChanges_is_rejected()
    {
        await using var database = await TestDatabase.CreateWithLedgerEntryAsync();
        var entry = await database.Context.LedgerEntries.SingleAsync();
        database.Context.LedgerEntries.Remove(entry);

        var exception = Assert.Throws<InvalidOperationException>(
            () => database.Context.SaveChanges());

        Assert.Equal(ImmutabilityError, exception.Message);
    }

    [Fact]
    public async Task Deleting_existing_ledger_entry_with_SaveChangesAsync_is_rejected()
    {
        await using var database = await TestDatabase.CreateWithLedgerEntryAsync();
        var entry = await database.Context.LedgerEntries.SingleAsync();
        database.Context.LedgerEntries.Remove(entry);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => database.Context.SaveChangesAsync());

        Assert.Equal(ImmutabilityError, exception.Message);
    }

    private static LedgerEntry CreateEntry() => new()
    {
        Id = Guid.NewGuid(),
        TransactionId = TransactionId,
        AccountId = AccountId,
        EntryType = LedgerEntryType.Credit,
        Amount = 100,
        BalanceAfter = 100
    };

    private sealed class TestDatabase : IAsyncDisposable
    {
        private TestDatabase(SqliteConnection connection, ApplicationDbContext context)
        {
            Connection = connection;
            Context = context;
        }

        private SqliteConnection Connection { get; }

        public ApplicationDbContext Context { get; }

        public static async Task<TestDatabase> CreateAsync()
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var context = CreateContext(connection);
            var database = new TestDatabase(connection, context);
            await context.Database.EnsureCreatedAsync();
            await SeedTransactionAsync(context);
            return database;
        }

        public static async Task<TestDatabase> CreateWithLedgerEntryAsync()
        {
            var database = await CreateAsync();
            database.Context.LedgerEntries.Add(CreateEntry());
            await database.Context.SaveChangesAsync();
            return database;
        }

        public async ValueTask DisposeAsync()
        {
            await Context.DisposeAsync();
            await Connection.DisposeAsync();
        }

        private static ApplicationDbContext CreateContext(SqliteConnection connection) =>
            new(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite(connection)
                .Options);

        private static async Task SeedTransactionAsync(ApplicationDbContext context)
        {
            context.Users.Add(new User
            {
                Id = UserId,
                FullName = "Ledger Immutability Test User",
                Email = "ledger-immutability-test@example.com",
                NormalizedEmail = "LEDGER-IMMUTABILITY-TEST@EXAMPLE.COM",
                PasswordHash = "test-hash",
                Role = UserRole.Customer
            });
            context.Accounts.Add(new Account
            {
                Id = AccountId,
                UserId = UserId,
                AccountNumber = "123456789012",
                AccountType = AccountType.Checking,
                Currency = "INR"
            });
            context.Transactions.Add(new Transaction
            {
                Id = TransactionId,
                DestinationAccountId = AccountId,
                Amount = 100,
                Type = TransactionType.Deposit,
                Status = TransactionStatus.Completed
            });
            await context.SaveChangesAsync();
        }
    }
}
