using CoreBanking.Api.Data;
using CoreBanking.Api.Models;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace CoreBanking.Api.Tests;

public sealed class AccountSchemaTests
{
    [Fact]
    public async Task Account_model_has_expected_columns_indexes_defaults_and_concurrency_token()
    {
        await using var connection = await OpenDatabaseAsync();
        await using var context = CreateContext(connection);
        await context.Database.EnsureCreatedAsync();

        var entity = context.GetService<IDesignTimeModel>().Model
            .FindEntityType(typeof(Account));
        Assert.NotNull(entity);
        Assert.Equal(typeof(Guid), entity.FindProperty(nameof(Account.Id))!.ClrType);
        Assert.Equal(12, entity.FindProperty(nameof(Account.AccountNumber))!.GetMaxLength());
        Assert.Equal(3, entity.FindProperty(nameof(Account.Currency))!.GetMaxLength());
        Assert.Equal(typeof(long), entity.FindProperty(nameof(Account.Balance))!.ClrType);
        Assert.Equal("bigint", entity.FindProperty(nameof(Account.Balance))!.GetColumnType());

        var version = entity.FindProperty(nameof(Account.Version))!;
        Assert.Equal(typeof(long), version.ClrType);
        Assert.Equal("bigint", version.GetColumnType());
        Assert.True(version.IsConcurrencyToken);

        Assert.Contains(
            entity.GetIndexes(),
            index => index.IsUnique
                && index.Properties.Select(property => property.Name)
                    .SequenceEqual([nameof(Account.AccountNumber)]));
        Assert.Contains(
            entity.GetIndexes(),
            index => index.Properties.Select(property => property.Name)
                .SequenceEqual([nameof(Account.UserId)]));
        Assert.Contains(
            entity.GetForeignKeys(),
            foreignKey => foreignKey.Properties.Select(property => property.Name)
                    .SequenceEqual([nameof(Account.UserId)])
                && foreignKey.DeleteBehavior == DeleteBehavior.Restrict);
        Assert.Contains(entity.GetCheckConstraints(), constraint =>
            constraint.Name == "CK_Accounts_AccountNumber");
        Assert.Contains(entity.GetCheckConstraints(), constraint =>
            constraint.Name == "CK_Accounts_Currency");

        var account = new Account();
        Assert.Equal(0L, account.Balance);
        Assert.Equal(AccountStatus.Active, account.Status);
        Assert.Equal(1L, account.Version);
        Assert.Equal(TimeSpan.Zero, account.CreatedAt.Offset);
    }

    [Fact]
    public async Task Account_number_and_currency_constraints_are_enforced()
    {
        await using var connection = await OpenDatabaseAsync();
        await using (var context = CreateContext(connection))
        {
            await context.Database.EnsureCreatedAsync();
            context.Users.Add(CreateUser(AccountTestUserId));
            await context.SaveChangesAsync();
        }

        await AssertAccountInsertFailsAsync(connection, CreateAccount(
            "12345678901X",
            "USD"));
        await AssertAccountInsertFailsAsync(connection, CreateAccount(
            "12345678901",
            "USD"));
        await AssertAccountInsertFailsAsync(connection, CreateAccount(
            "123456789012",
            "US"));

        await using var validContext = CreateContext(connection);
        validContext.Accounts.Add(CreateAccount("123456789012", "USD"));
        await validContext.SaveChangesAsync();

        await AssertAccountInsertFailsAsync(connection, CreateAccount(
            "123456789012",
            "EUR"));
    }

    [Fact]
    public async Task Account_requires_an_existing_user_and_prevents_user_deletion()
    {
        await using var connection = await OpenDatabaseAsync();
        await using (var setupContext = CreateContext(connection))
        {
            await setupContext.Database.EnsureCreatedAsync();
            setupContext.Users.Add(CreateUser(AccountTestUserId));
            await setupContext.SaveChangesAsync();
        }

        var orphanAccount = CreateAccount("123456789012", "USD");
        orphanAccount.UserId = Guid.NewGuid();
        await AssertAccountInsertFailsAsync(connection, orphanAccount);

        await using (var context = CreateContext(connection))
        {
            context.Accounts.Add(CreateAccount("123456789012", "USD"));
            await context.SaveChangesAsync();
        }

        await using var deleteContext = CreateContext(connection);
        var user = await deleteContext.Users.SingleAsync(
            candidate => candidate.Id == AccountTestUserId);
        deleteContext.Users.Remove(user);
        await Assert.ThrowsAsync<DbUpdateException>(() => deleteContext.SaveChangesAsync());
    }

    private static readonly Guid AccountTestUserId =
        Guid.Parse("8010c19e-5fae-48d0-a054-214022875ec1");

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

    private static User CreateUser(Guid id) => new()
    {
        Id = id,
        FullName = "Account Test User",
        Email = $"account-{id}@example.com",
        NormalizedEmail = $"ACCOUNT-{id}@EXAMPLE.COM",
        PasswordHash = "test-hash",
        Role = UserRole.Customer,
        CreatedAt = DateTimeOffset.UtcNow
    };

    private static Account CreateAccount(string accountNumber, string currency) => new()
    {
        Id = Guid.NewGuid(),
        UserId = AccountTestUserId,
        AccountNumber = accountNumber,
        AccountType = AccountType.Checking,
        Currency = currency
    };

    private static async Task AssertAccountInsertFailsAsync(
        SqliteConnection connection,
        Account account)
    {
        await using var context = CreateContext(connection);
        context.Accounts.Add(account);
        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
    }
}
