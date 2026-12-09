using CoreBanking.Api.Data;
using CoreBanking.Api.Models;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace CoreBanking.Api.Tests;

public sealed class TransactionSchemaTests
{
    private static readonly Guid UserId =
        Guid.Parse("8010c19e-5fae-48d0-a054-214022875ec1");

    private static readonly Guid SourceAccountId =
        Guid.Parse("30000000-0000-0000-0000-000000000001");

    private static readonly Guid DestinationAccountId =
        Guid.Parse("30000000-0000-0000-0000-000000000002");

    [Fact]
    public async Task Transaction_model_has_expected_types_indexes_and_restrict_relationships()
    {
        await using var connection = await OpenDatabaseAsync();
        await using var context = CreateContext(connection);
        await context.Database.EnsureCreatedAsync();

        var model = context.GetService<IDesignTimeModel>().Model;
        var transactionType = model.FindEntityType(typeof(Transaction));
        Assert.NotNull(transactionType);
        Assert.Equal(typeof(Guid), transactionType.FindProperty(nameof(Transaction.Id))!.ClrType);
        Assert.Equal(typeof(Guid?), transactionType.FindProperty(nameof(Transaction.SourceAccountId))!.ClrType);
        Assert.Equal(typeof(Guid?), transactionType.FindProperty(nameof(Transaction.DestinationAccountId))!.ClrType);
        Assert.Equal(typeof(long), transactionType.FindProperty(nameof(Transaction.Amount))!.ClrType);
        Assert.Equal("bigint", transactionType.FindProperty(nameof(Transaction.Amount))!.GetColumnType());
        Assert.Equal(typeof(int), transactionType.FindProperty(nameof(Transaction.Type))!.GetProviderClrType());
        Assert.Equal(typeof(int), transactionType.FindProperty(nameof(Transaction.Status))!.GetProviderClrType());
        Assert.Equal(500, transactionType.FindProperty(nameof(Transaction.Description))!.GetMaxLength());
        Assert.Equal(
            "timestamp with time zone",
            transactionType.FindProperty(nameof(Transaction.CreatedAt))!.GetColumnType());

        Assert.Contains(transactionType.GetIndexes(), index =>
            index.Properties.Select(property => property.Name)
                .SequenceEqual([nameof(Transaction.SourceAccountId)]));
        Assert.Contains(transactionType.GetIndexes(), index =>
            index.Properties.Select(property => property.Name)
                .SequenceEqual([nameof(Transaction.DestinationAccountId)]));
        Assert.Contains(transactionType.GetIndexes(), index =>
            index.Properties.Select(property => property.Name)
                .SequenceEqual([nameof(Transaction.CreatedAt)]));

        var transactionAccountForeignKeys = transactionType.GetForeignKeys()
            .Where(foreignKey => foreignKey.PrincipalEntityType.ClrType == typeof(Account))
            .ToArray();
        Assert.Equal(2, transactionAccountForeignKeys.Length);
        Assert.Contains(transactionAccountForeignKeys, foreignKey =>
            foreignKey.Properties.Single().Name == nameof(Transaction.SourceAccountId)
            && foreignKey.DeleteBehavior == DeleteBehavior.Restrict);
        Assert.Contains(transactionAccountForeignKeys, foreignKey =>
            foreignKey.Properties.Single().Name == nameof(Transaction.DestinationAccountId)
            && foreignKey.DeleteBehavior == DeleteBehavior.Restrict);
        Assert.Contains(transactionType.GetCheckConstraints(), constraint =>
            constraint.Name == "CK_Transactions_Amount_Positive");
        Assert.Contains(transactionType.GetCheckConstraints(), constraint =>
            constraint.Name == "CK_Transactions_AccountShape");

        var ledgerEntryType = model.FindEntityType(typeof(LedgerEntry));
        Assert.NotNull(ledgerEntryType);
        var ledgerTransactionForeignKey = Assert.Single(
            ledgerEntryType.GetForeignKeys(),
            foreignKey => foreignKey.PrincipalEntityType.ClrType == typeof(Transaction));
        Assert.Equal(DeleteBehavior.Restrict, ledgerTransactionForeignKey.DeleteBehavior);
        Assert.Equal(
            typeof(Transaction),
            ledgerEntryType.FindNavigation(nameof(LedgerEntry.Transaction))!.TargetEntityType.ClrType);
        Assert.Equal(
            typeof(LedgerEntry),
            transactionType.FindNavigation(nameof(Transaction.LedgerEntries))!
                .TargetEntityType.ClrType);
    }

    [Fact]
    public async Task Deposit_withdrawal_and_transfer_shapes_can_be_persisted()
    {
        await using var connection = await OpenDatabaseAsync();
        await using var context = CreateContext(connection);
        await context.Database.EnsureCreatedAsync();
        await SeedAccountsAsync(context);

        context.Transactions.AddRange(
            CreateTransaction(
                TransactionType.Deposit,
                destinationAccountId: DestinationAccountId),
            CreateTransaction(
                TransactionType.Withdrawal,
                sourceAccountId: SourceAccountId),
            CreateTransaction(
                TransactionType.Transfer,
                sourceAccountId: SourceAccountId,
                destinationAccountId: DestinationAccountId));
        await context.SaveChangesAsync();

        Assert.Equal(3, await context.Transactions.CountAsync());
    }

    [Fact]
    public async Task Invalid_amounts_and_account_shapes_are_rejected()
    {
        await using var connection = await OpenDatabaseAsync();
        await using var context = CreateContext(connection);
        await context.Database.EnsureCreatedAsync();
        await SeedAccountsAsync(context);

        var invalidTransactions = new[]
        {
            CreateTransaction(TransactionType.Deposit, destinationAccountId: DestinationAccountId, amount: 0),
            CreateTransaction(TransactionType.Deposit, destinationAccountId: DestinationAccountId, amount: -1),
            CreateTransaction(TransactionType.Deposit, sourceAccountId: SourceAccountId, destinationAccountId: DestinationAccountId),
            CreateTransaction(TransactionType.Deposit),
            CreateTransaction(TransactionType.Withdrawal),
            CreateTransaction(TransactionType.Withdrawal, sourceAccountId: SourceAccountId, destinationAccountId: DestinationAccountId),
            CreateTransaction(TransactionType.Transfer, destinationAccountId: DestinationAccountId),
            CreateTransaction(TransactionType.Transfer, sourceAccountId: SourceAccountId),
            CreateTransaction(TransactionType.Transfer, sourceAccountId: SourceAccountId, destinationAccountId: SourceAccountId)
        };

        foreach (var transaction in invalidTransactions)
        {
            context.Transactions.Add(transaction);
            await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
            context.ChangeTracker.Clear();
        }

        Assert.Empty(await context.Transactions.ToListAsync());
    }

    [Fact]
    public async Task Source_and_destination_account_foreign_keys_are_enforced()
    {
        await using var connection = await OpenDatabaseAsync();
        await using var context = CreateContext(connection);
        await context.Database.EnsureCreatedAsync();
        await SeedAccountsAsync(context);

        context.Transactions.Add(CreateTransaction(
            TransactionType.Withdrawal,
            sourceAccountId: Guid.NewGuid()));
        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        context.ChangeTracker.Clear();

        context.Transactions.Add(CreateTransaction(
            TransactionType.Deposit,
            destinationAccountId: Guid.NewGuid()));
        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        context.ChangeTracker.Clear();

        Assert.Empty(await context.Transactions.ToListAsync());
    }

    [Fact]
    public async Task Transaction_has_many_ledger_entries_and_cannot_be_deleted_while_referenced()
    {
        await using var connection = await OpenDatabaseAsync();
        Guid transactionId;
        await using (var context = CreateContext(connection))
        {
            await context.Database.EnsureCreatedAsync();
            await SeedAccountsAsync(context);

            var transaction = CreateTransaction(
                TransactionType.Transfer,
                sourceAccountId: SourceAccountId,
                destinationAccountId: DestinationAccountId);
            transaction.LedgerEntries.Add(new LedgerEntry
            {
                Id = Guid.NewGuid(),
                AccountId = SourceAccountId,
                EntryType = LedgerEntryType.Debit,
                Amount = 500,
                BalanceAfter = 4_500
            });
            transaction.LedgerEntries.Add(new LedgerEntry
            {
                Id = Guid.NewGuid(),
                AccountId = DestinationAccountId,
                EntryType = LedgerEntryType.Credit,
                Amount = 500,
                BalanceAfter = 5_500
            });
            transactionId = transaction.Id;
            context.Transactions.Add(transaction);
            await context.SaveChangesAsync();
        }

        await using (var verifyContext = CreateContext(connection))
        {
            var transaction = await verifyContext.Transactions
                .Include(candidate => candidate.LedgerEntries)
                .SingleAsync(candidate => candidate.Id == transactionId);
            Assert.Equal(2, transaction.LedgerEntries.Count);
        }

        await using var deleteContext = CreateContext(connection);
        await Assert.ThrowsAsync<SqliteException>(() =>
            deleteContext.Transactions
                .Where(transaction => transaction.Id == transactionId)
                .ExecuteDeleteAsync());
    }

    [Fact]
    public async Task Account_deletion_is_restricted_when_transactions_reference_it()
    {
        await using var connection = await OpenDatabaseAsync();
        await using (var setupContext = CreateContext(connection))
        {
            await setupContext.Database.EnsureCreatedAsync();
            await SeedAccountsAsync(setupContext);
            setupContext.Transactions.Add(CreateTransaction(
                TransactionType.Deposit,
                destinationAccountId: DestinationAccountId));
            await setupContext.SaveChangesAsync();
        }

        await using var deleteContext = CreateContext(connection);
        await Assert.ThrowsAsync<SqliteException>(() =>
            deleteContext.Accounts
                .Where(account => account.Id == DestinationAccountId)
                .ExecuteDeleteAsync());
    }

    private static async Task<SqliteConnection> OpenDatabaseAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        return connection;
    }

    private static ApplicationDbContext CreateContext(SqliteConnection connection) =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .Options);

    private static async Task SeedAccountsAsync(ApplicationDbContext context)
    {
        context.Users.Add(new User
        {
            Id = UserId,
            FullName = "Transaction Test User",
            Email = "transaction-test@example.com",
            NormalizedEmail = "TRANSACTION-TEST@EXAMPLE.COM",
            PasswordHash = "test-hash",
            Role = UserRole.Customer
        });
        context.Accounts.AddRange(
            CreateAccount(SourceAccountId, "123456789012"),
            CreateAccount(DestinationAccountId, "123456789013"));
        await context.SaveChangesAsync();
    }

    private static Account CreateAccount(Guid accountId, string accountNumber) => new()
    {
        Id = accountId,
        UserId = UserId,
        AccountNumber = accountNumber,
        AccountType = AccountType.Checking,
        Currency = "INR"
    };

    private static Transaction CreateTransaction(
        TransactionType type,
        Guid? sourceAccountId = null,
        Guid? destinationAccountId = null,
        long amount = 100) => new()
    {
        Id = Guid.NewGuid(),
        SourceAccountId = sourceAccountId,
        DestinationAccountId = destinationAccountId,
        Amount = amount,
        Type = type,
        Status = TransactionStatus.Pending,
        CreatedAt = DateTimeOffset.UtcNow
    };
}
