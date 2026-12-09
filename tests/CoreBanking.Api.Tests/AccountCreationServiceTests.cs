using CoreBanking.Api.Data;
using CoreBanking.Api.DTOs;
using CoreBanking.Api.Models;
using CoreBanking.Api.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace CoreBanking.Api.Tests;

public sealed class AccountCreationServiceTests
{
    private static readonly Guid UserId =
        Guid.Parse("8010c19e-5fae-48d0-a054-214022875ec1");

    [Fact]
    public async Task Account_number_collision_is_retried_with_a_new_number()
    {
        await using var connection = await OpenDatabaseAsync();
        await using var context = CreateContext(connection);
        await SeedUserAsync(context);
        context.Accounts.Add(CreateAccount("123456789012"));
        await context.SaveChangesAsync();

        var generator = new SequenceAccountNumberGenerator(
            "123456789012",
            "987654321098");
        var service = new AccountCreationService(context, generator);

        var result = await service.CreateAsync(
            UserId,
            new AccountCreationRequestDto
            {
                AccountType = AccountType.Savings,
                Currency = "USD"
            });

        Assert.Equal("987654321098", result.AccountNumber);
        Assert.Equal(2, generator.CallCount);
        Assert.Equal(2, await context.Accounts.CountAsync());
    }

    [Fact]
    public async Task Repeated_account_number_collisions_stop_after_the_retry_limit()
    {
        await using var connection = await OpenDatabaseAsync();
        await using var context = CreateContext(connection);
        await SeedUserAsync(context);
        context.Accounts.Add(CreateAccount("123456789012"));
        await context.SaveChangesAsync();

        var generator = new SequenceAccountNumberGenerator(
            "123456789012",
            "123456789012",
            "123456789012",
            "111111111111");
        var service = new AccountCreationService(context, generator);

        await Assert.ThrowsAsync<AccountNumberGenerationException>(() =>
            service.CreateAsync(
                UserId,
                new AccountCreationRequestDto
                {
                    AccountType = AccountType.Checking,
                    Currency = "INR"
                }));

        Assert.Equal(3, generator.CallCount);
        Assert.Equal(1, await context.Accounts.CountAsync());
    }

    [Fact]
    public async Task Unrelated_database_failure_is_not_retried_as_account_number_collision()
    {
        await using var connection = await OpenDatabaseAsync();
        await using var context = CreateContext(connection);
        await context.Database.EnsureCreatedAsync();

        var generator = new SequenceAccountNumberGenerator("123456789012");
        var service = new AccountCreationService(context, generator);

        await Assert.ThrowsAsync<DbUpdateException>(() =>
            service.CreateAsync(
                Guid.NewGuid(),
                new AccountCreationRequestDto
                {
                    AccountType = AccountType.Checking,
                    Currency = "INR"
                }));

        Assert.Equal(1, generator.CallCount);
        Assert.Empty(await context.Accounts.ToListAsync());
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

    private static async Task SeedUserAsync(ApplicationDbContext context)
    {
        await context.Database.EnsureCreatedAsync();
        context.Users.Add(new User
        {
            Id = UserId,
            FullName = "Account Service User",
            Email = "account-service@example.com",
            NormalizedEmail = "ACCOUNT-SERVICE@EXAMPLE.COM",
            PasswordHash = "test-hash",
            Role = UserRole.Customer
        });
        await context.SaveChangesAsync();
    }

    private static Account CreateAccount(string accountNumber) => new()
    {
        Id = Guid.NewGuid(),
        UserId = UserId,
        AccountNumber = accountNumber,
        AccountType = AccountType.Checking,
        Currency = "INR"
    };

    private sealed class SequenceAccountNumberGenerator(params string[] numbers)
        : IAccountNumberGenerator
    {
        private int _nextIndex;

        public int CallCount => _nextIndex;

        public string Generate()
        {
            var index = _nextIndex++;
            return numbers[Math.Min(index, numbers.Length - 1)];
        }
    }
}
