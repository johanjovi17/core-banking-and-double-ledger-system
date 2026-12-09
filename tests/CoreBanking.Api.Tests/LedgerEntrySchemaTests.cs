using CoreBanking.Api.Data;
using CoreBanking.Api.Models;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace CoreBanking.Api.Tests;

public sealed class LedgerEntrySchemaTests
{
    private static readonly Guid UserId =
        Guid.Parse("8010c19e-5fae-48d0-a054-214022875ec1");

    private static readonly Guid AccountId =
        Guid.Parse("10000000-0000-0000-0000-000000000001");

    private static readonly Guid TransactionId =
        Guid.Parse("20000000-0000-0000-0000-000000000001");

    [Fact]
    public async Task Ledger_entry_model_uses_expected_types_indexes_and_restrict_relationship()
    {
        await using var connection = await OpenDatabaseAsync();
        await using var context = CreateContext(connection);
        await context.Database.EnsureCreatedAsync();

        var entity = context.GetService<IDesignTimeModel>().Model
            .FindEntityType(typeof(LedgerEntry));
        Assert.NotNull(entity);
        Assert.Equal(typeof(Guid), entity.FindProperty(nameof(LedgerEntry.Id))!.ClrType);
        Assert.Equal(typeof(Guid), entity.FindProperty(nameof(LedgerEntry.TransactionId))!.ClrType);
        Assert.Equal(typeof(Guid?), entity.FindProperty(nameof(LedgerEntry.AccountId))!.ClrType);
        Assert.Equal(typeof(Guid?), entity.FindProperty(nameof(LedgerEntry.LedgerAccountId))!.ClrType);
        Assert.Equal(typeof(long), entity.FindProperty(nameof(LedgerEntry.Amount))!.ClrType);
        Assert.Equal("bigint", entity.FindProperty(nameof(LedgerEntry.Amount))!.GetColumnType());
        Assert.Equal(typeof(long), entity.FindProperty(nameof(LedgerEntry.BalanceAfter))!.ClrType);
        Assert.Equal("bigint", entity.FindProperty(nameof(LedgerEntry.BalanceAfter))!.GetColumnType());
        Assert.Equal(typeof(int), entity.FindProperty(nameof(LedgerEntry.EntryType))!.GetProviderClrType());
        Assert.Equal(
            "timestamp with time zone",
            entity.FindProperty(nameof(LedgerEntry.CreatedAt))!.GetColumnType());

        Assert.Contains(entity.GetIndexes(), index =>
            index.Properties.Select(property => property.Name)
                .SequenceEqual([nameof(LedgerEntry.AccountId)]));
        Assert.Contains(entity.GetIndexes(), index =>
            index.Properties.Select(property => property.Name)
                .SequenceEqual([nameof(LedgerEntry.LedgerAccountId)]));
        var postingAnchorIndex = Assert.Single(
            entity.GetIndexes(),
            index => index.Properties.Select(property => property.Name)
                .SequenceEqual([nameof(LedgerEntry.TransactionId)]));
        Assert.True(postingAnchorIndex.IsUnique);
        Assert.Equal(
            "UX_LedgerEntries_PostingAnchor_TransactionId",
            postingAnchorIndex.GetDatabaseName());
        Assert.Equal("\"IsPostingAnchor\" = TRUE", postingAnchorIndex.GetFilter());
        Assert.Contains(entity.GetIndexes(), index =>
            index.Properties.Select(property => property.Name)
                .SequenceEqual([nameof(LedgerEntry.CreatedAt)]));

        var accountForeignKey = Assert.Single(
            entity.GetForeignKeys(),
            foreignKey => foreignKey.PrincipalEntityType.ClrType == typeof(Account));
        Assert.Equal(
            [nameof(LedgerEntry.AccountId)],
            accountForeignKey.Properties.Select(property => property.Name));
        Assert.Equal(DeleteBehavior.Restrict, accountForeignKey.DeleteBehavior);
        var ledgerAccountForeignKey = Assert.Single(
            entity.GetForeignKeys(),
            foreignKey => foreignKey.PrincipalEntityType.ClrType == typeof(LedgerAccount));
        Assert.Equal(
            [nameof(LedgerEntry.LedgerAccountId)],
            ledgerAccountForeignKey.Properties.Select(property => property.Name));
        Assert.Equal(DeleteBehavior.Restrict, ledgerAccountForeignKey.DeleteBehavior);
        var transactionForeignKey = Assert.Single(
            entity.GetForeignKeys(),
            foreignKey => foreignKey.PrincipalEntityType.ClrType == typeof(Transaction));
        Assert.Equal(
            [nameof(LedgerEntry.TransactionId)],
            transactionForeignKey.Properties.Select(property => property.Name));
        Assert.Equal(DeleteBehavior.Restrict, transactionForeignKey.DeleteBehavior);
        Assert.Contains(entity.GetCheckConstraints(), constraint =>
            constraint.Name == "CK_LedgerEntries_Amount_Positive");
        Assert.Contains(entity.GetCheckConstraints(), constraint =>
            constraint.Name == "CK_LedgerEntries_ExactlyOneAccount");
    }

    [Fact]
    public async Task Database_allows_multiple_non_anchor_entries_but_rejects_duplicate_anchors()
    {
        await using var connection = await OpenDatabaseAsync();
        await using var context = CreateContext(connection);
        await context.Database.EnsureCreatedAsync();
        await SeedAccountAsync(context);

        context.LedgerEntries.AddRange(CreateEntry(100), CreateEntry(200));
        await context.SaveChangesAsync();
        Assert.Equal(
            2,
            await context.LedgerEntries.CountAsync(entry =>
                entry.TransactionId == TransactionId && !entry.IsPostingAnchor));

        context.ChangeTracker.Clear();
        var firstAnchor = CreateEntry(100);
        firstAnchor.IsPostingAnchor = true;
        var secondAnchor = CreateEntry(200);
        secondAnchor.IsPostingAnchor = true;
        context.LedgerEntries.AddRange(firstAnchor, secondAnchor);
        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());

        context.ChangeTracker.Clear();
        Assert.Equal(
            2,
            await context.LedgerEntries.CountAsync(entry =>
                entry.TransactionId == TransactionId && !entry.IsPostingAnchor));
    }

    [Fact]
    public async Task Ledger_entry_rejects_non_positive_amounts_and_orphan_accounts()
    {
        await using var connection = await OpenDatabaseAsync();
        await using (var context = CreateContext(connection))
        {
            await context.Database.EnsureCreatedAsync();
            await SeedAccountAsync(context);

            context.LedgerEntries.Add(CreateEntry(0));
            await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
            context.ChangeTracker.Clear();

            context.LedgerEntries.Add(CreateEntry(-1));
            await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
            context.ChangeTracker.Clear();

            var orphanEntry = CreateEntry(100);
            orphanEntry.AccountId = Guid.NewGuid();
            context.LedgerEntries.Add(orphanEntry);
            await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
            context.ChangeTracker.Clear();

            context.LedgerEntries.Add(CreateEntry(100));
            await context.SaveChangesAsync();
            Assert.Equal(1, await context.LedgerEntries.CountAsync());
        }
    }

    [Fact]
    public async Task Account_deletion_is_restricted_when_ledger_entries_exist()
    {
        await using var connection = await OpenDatabaseAsync();
        await using (var setupContext = CreateContext(connection))
        {
            await setupContext.Database.EnsureCreatedAsync();
            await SeedAccountAsync(setupContext);
            setupContext.LedgerEntries.Add(CreateEntry(100));
            await setupContext.SaveChangesAsync();
        }

        await using var deleteContext = CreateContext(connection);
        await Assert.ThrowsAsync<SqliteException>(() =>
            deleteContext.Accounts
                .Where(account => account.Id == AccountId)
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

    private static async Task SeedAccountAsync(ApplicationDbContext context)
    {
        context.Users.Add(new User
        {
            Id = UserId,
            FullName = "Ledger Test User",
            Email = "ledger-test@example.com",
            NormalizedEmail = "LEDGER-TEST@EXAMPLE.COM",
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

    private static LedgerEntry CreateEntry(long amount) => new()
    {
        Id = Guid.NewGuid(),
        TransactionId = TransactionId,
        AccountId = AccountId,
        EntryType = LedgerEntryType.Debit,
        Amount = amount,
        BalanceAfter = 0,
        CreatedAt = DateTimeOffset.UtcNow
    };
}
