using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using CoreBanking.Api.Data;
using CoreBanking.Api.DTOs;
using CoreBanking.Api.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

namespace CoreBanking.Api.Tests;

public sealed class AdminTransactionsApiTests : IClassFixture<AuthenticationApiFactory>
{
    private static readonly Guid OtherUserId =
        Guid.Parse("8010c19e-5fae-48d0-a054-214022875ec1");

    private static long _accountNumber = 490000000000;

    private readonly AuthenticationApiFactory _factory;
    private readonly HttpClient _client;

    public AdminTransactionsApiTests(AuthenticationApiFactory factory)
    {
        _factory = factory;
        _client = factory.Client;
    }

    [Fact]
    public async Task Admin_lists_all_transaction_types_across_customers_with_currency_and_nullable_accounts()
    {
        var depositAccount = CreateAccount(AuthenticationApiFactory.UserId, "USD");
        var withdrawalAccount = CreateAccount(OtherUserId, "INR");
        var transferSource = CreateAccount(AuthenticationApiFactory.UserId, "EUR");
        var transferDestination = CreateAccount(OtherUserId, "EUR");
        var createdAt = new DateTimeOffset(2026, 8, 1, 0, 0, 0, TimeSpan.Zero);
        var deposit = CreateTransaction(
            TransactionType.Deposit,
            null,
            depositAccount.Id,
            createdAt);
        var withdrawal = CreateTransaction(
            TransactionType.Withdrawal,
            withdrawalAccount.Id,
            null,
            createdAt.AddMinutes(1));
        var transfer = CreateTransaction(
            TransactionType.Transfer,
            transferSource.Id,
            transferDestination.Id,
            createdAt.AddMinutes(2));
        await SeedAsync(
            [depositAccount, withdrawalAccount, transferSource, transferDestination],
            [],
            [deposit, withdrawal, transfer],
            []);

        using var response = await GetAsAdminAsync("/api/admin/transactions");

        Assert.True(
            response.StatusCode == HttpStatusCode.OK,
            await response.Content.ReadAsStringAsync());
        var result = await response.Content.ReadFromJsonAsync<AdminTransactionListResponseDto>();
        Assert.NotNull(result);
        Assert.Equal(3, result.TotalCount);
        Assert.Equal(1, result.Page);
        Assert.Equal(20, result.PageSize);
        Assert.Equal(
            [transfer.Id, withdrawal.Id, deposit.Id],
            result.Items.Select(item => item.Id));

        var depositItem = Assert.Single(result.Items, item => item.Id == deposit.Id);
        Assert.Null(depositItem.SourceAccountId);
        Assert.Equal(depositAccount.Id, depositItem.DestinationAccountId);
        Assert.Equal("USD", depositItem.Currency);
        var withdrawalItem = Assert.Single(result.Items, item => item.Id == withdrawal.Id);
        Assert.Equal(withdrawalAccount.Id, withdrawalItem.SourceAccountId);
        Assert.Null(withdrawalItem.DestinationAccountId);
        Assert.Equal("INR", withdrawalItem.Currency);
        var transferItem = Assert.Single(result.Items, item => item.Id == transfer.Id);
        Assert.Equal(transferSource.Id, transferItem.SourceAccountId);
        Assert.Equal(transferDestination.Id, transferItem.DestinationAccountId);
        Assert.Equal("EUR", transferItem.Currency);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(
            ["items", "page", "pageSize", "totalCount"],
            GetPropertyNames(document.RootElement));
        foreach (var item in document.RootElement.GetProperty("items").EnumerateArray())
        {
            Assert.Equal(
                [
                    "amount", "createdAt", "currency", "description", "destinationAccountId",
                    "id", "sourceAccountId", "status", "type"
                ],
                GetPropertyNames(item));
        }

        Assert.DoesNotContain("ledgerEntries", await response.Content.ReadAsStringAsync(),
            StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("passwordHash", await response.Content.ReadAsStringAsync(),
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Transaction_list_supports_default_maximum_pagination_and_deterministic_ordering()
    {
        var account = CreateAccount(AuthenticationApiFactory.UserId, "INR");
        var start = new DateTimeOffset(2026, 8, 2, 0, 0, 0, TimeSpan.Zero);
        var transactions = Enumerable.Range(0, 25)
            .Select(index => CreateTransaction(
                TransactionType.Deposit,
                null,
                account.Id,
                start.AddMinutes(index / 2),
                Guid.Parse($"00000000-0000-0000-0000-{index + 1:D12}")))
            .ToArray();
        await SeedAsync([account], [], transactions, []);
        var expectedOrder = transactions
            .OrderByDescending(transaction => transaction.CreatedAt)
            .ThenByDescending(transaction => transaction.Id)
            .Select(transaction => transaction.Id)
            .ToArray();

        using var defaultResponse = await GetAsAdminAsync("/api/admin/transactions");
        Assert.Equal(HttpStatusCode.OK, defaultResponse.StatusCode);
        var defaultResult = await defaultResponse.Content
            .ReadFromJsonAsync<AdminTransactionListResponseDto>();
        Assert.NotNull(defaultResult);
        Assert.Equal(25, defaultResult.TotalCount);
        Assert.Equal(1, defaultResult.Page);
        Assert.Equal(20, defaultResult.PageSize);
        Assert.Equal(expectedOrder[..20], defaultResult.Items.Select(item => item.Id));

        using var pageResponse = await GetAsAdminAsync("/api/admin/transactions?page=2&pageSize=5");
        Assert.Equal(HttpStatusCode.OK, pageResponse.StatusCode);
        var pageResult = await pageResponse.Content
            .ReadFromJsonAsync<AdminTransactionListResponseDto>();
        Assert.NotNull(pageResult);
        Assert.Equal(2, pageResult.Page);
        Assert.Equal(5, pageResult.PageSize);
        Assert.Equal(expectedOrder.Skip(5).Take(5), pageResult.Items.Select(item => item.Id));

        using var maximumResponse = await GetAsAdminAsync("/api/admin/transactions?pageSize=100");
        Assert.Equal(HttpStatusCode.OK, maximumResponse.StatusCode);
        var maximumResult = await maximumResponse.Content
            .ReadFromJsonAsync<AdminTransactionListResponseDto>();
        Assert.NotNull(maximumResult);
        Assert.Equal(100, maximumResult.PageSize);
        Assert.Equal(expectedOrder, maximumResult.Items.Select(item => item.Id));
    }

    [Theory]
    [InlineData("?page=0")]
    [InlineData("?page=-1")]
    [InlineData("?page=abc")]
    [InlineData("?pageSize=0")]
    [InlineData("?pageSize=-1")]
    [InlineData("?pageSize=101")]
    [InlineData("?pageSize=abc")]
    [InlineData("?page=2147483647&pageSize=100")]
    public async Task Invalid_transaction_list_pagination_returns_bad_request(string query)
    {
        using var response = await GetAsAdminAsync("/api/admin/transactions" + query);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Admin_retrieves_transaction_details_and_ordered_ledger_entries_safely()
    {
        var sourceAccount = CreateAccount(AuthenticationApiFactory.UserId, "EUR");
        var destinationAccount = CreateAccount(OtherUserId, "EUR");
        var firstLedgerAccount = CreateLedgerAccount("50000001", "Customer funds", "EUR");
        var secondLedgerAccount = CreateLedgerAccount("50000002", "Transfer clearing", "EUR");
        var transactionCreatedAt = new DateTimeOffset(2026, 8, 3, 10, 0, 0, TimeSpan.Zero);
        var transaction = CreateTransaction(
            TransactionType.Transfer,
            sourceAccount.Id,
            destinationAccount.Id,
            transactionCreatedAt);
        var entryCreatedAt = transactionCreatedAt.AddSeconds(1);
        var entries = new[]
        {
            CreateLedgerEntry(
                transaction.Id,
                accountId: sourceAccount.Id,
                ledgerAccountId: null,
                entryType: LedgerEntryType.Debit,
                amount: 800,
                balanceAfter: 9_200,
                createdAt: entryCreatedAt.AddSeconds(1),
                id: Guid.Parse("00000000-0000-0000-0000-000000000003")),
            CreateLedgerEntry(
                transaction.Id,
                accountId: null,
                ledgerAccountId: firstLedgerAccount.Id,
                entryType: LedgerEntryType.Credit,
                amount: 800,
                balanceAfter: 12_800,
                createdAt: entryCreatedAt,
                id: Guid.Parse("00000000-0000-0000-0000-000000000002")),
            CreateLedgerEntry(
                transaction.Id,
                accountId: null,
                ledgerAccountId: secondLedgerAccount.Id,
                entryType: LedgerEntryType.Debit,
                amount: 800,
                balanceAfter: 4_800,
                createdAt: entryCreatedAt,
                id: Guid.Parse("00000000-0000-0000-0000-000000000001"))
        };
        await SeedAsync(
            [sourceAccount, destinationAccount],
            [firstLedgerAccount, secondLedgerAccount],
            [transaction],
            entries);

        using var response = await GetAsAdminAsync(
            $"/api/admin/transactions/{transaction.Id}");

        Assert.True(
            response.StatusCode == HttpStatusCode.OK,
            await response.Content.ReadAsStringAsync());
        var result = await response.Content.ReadFromJsonAsync<AdminTransactionDetailsDto>();
        Assert.NotNull(result);
        Assert.Equal(transaction.Id, result.Id);
        Assert.Equal(transaction.SourceAccountId, result.SourceAccountId);
        Assert.Equal(transaction.DestinationAccountId, result.DestinationAccountId);
        Assert.Equal(transaction.Amount, result.Amount);
        Assert.Equal("EUR", result.Currency);
        Assert.Equal(transaction.Type, result.Type);
        Assert.Equal(transaction.Status, result.Status);
        Assert.Equal(transaction.Description, result.Description);
        Assert.Equal(transaction.CreatedAt, result.CreatedAt);
        Assert.Equal(
            entries.OrderBy(entry => entry.CreatedAt).ThenBy(entry => entry.Id).Select(entry => entry.Id),
            result.LedgerEntries.Select(entry => entry.Id));

        var customerEntry = Assert.Single(
            result.LedgerEntries,
            entry => entry.AccountId == sourceAccount.Id);
        Assert.Null(customerEntry.LedgerAccountId);
        Assert.Equal(LedgerEntryType.Debit, customerEntry.EntryType);
        Assert.Equal(800, customerEntry.Amount);
        Assert.Equal(9_200, customerEntry.BalanceAfter);

        var internalEntry = Assert.Single(
            result.LedgerEntries,
            entry => entry.LedgerAccountId == firstLedgerAccount.Id);
        Assert.Null(internalEntry.AccountId);
        Assert.Equal(LedgerEntryType.Credit, internalEntry.EntryType);
        Assert.Equal(800, internalEntry.Amount);
        Assert.Equal(12_800, internalEntry.BalanceAfter);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(
            [
                "amount", "createdAt", "currency", "description", "destinationAccountId",
                "id", "ledgerEntries", "sourceAccountId", "status", "type"
            ],
            GetPropertyNames(document.RootElement));
        foreach (var entry in document.RootElement.GetProperty("ledgerEntries").EnumerateArray())
        {
            Assert.Equal(
                ["accountId", "amount", "balanceAfter", "createdAt", "entryType", "id", "ledgerAccountId"],
                GetPropertyNames(entry));
        }

        var responseJson = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("originalTransaction", responseJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("isPostingAnchor", responseJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("passwordHash", responseJson, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Nonexistent_transaction_details_return_not_found()
    {
        await SeedAsync([], [], [], []);

        using var response = await GetAsAdminAsync(
            $"/api/admin/transactions/{Guid.NewGuid()}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Theory]
    [InlineData("/api/admin/transactions")]
    [InlineData("/api/admin/transactions/00000000-0000-0000-0000-000000000001")]
    public async Task Customer_role_is_forbidden_from_admin_transaction_monitoring(string path)
    {
        using var response = await SendAuthorizedAsync(path, "Customer");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Theory]
    [InlineData("/api/admin/transactions")]
    [InlineData("/api/admin/transactions/00000000-0000-0000-0000-000000000001")]
    public async Task Unauthenticated_admin_transaction_monitoring_requests_are_rejected(string path)
    {
        using var response = await _client.GetAsync(path);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private async Task SeedAsync(
        IReadOnlyCollection<Account> accounts,
        IReadOnlyCollection<LedgerAccount> ledgerAccounts,
        IReadOnlyCollection<Transaction> transactions,
        IReadOnlyCollection<LedgerEntry> ledgerEntries)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await context.LedgerEntries.ExecuteDeleteAsync();
        await context.Transactions.ExecuteDeleteAsync();
        await context.Accounts.ExecuteDeleteAsync();
        await context.LedgerAccounts.ExecuteDeleteAsync();

        if (!await context.Users.AnyAsync(user => user.Id == OtherUserId))
        {
            context.Users.Add(new User
            {
                Id = OtherUserId,
                FullName = "Other Admin Transaction Customer",
                Email = "other-admin-transaction-customer@example.com",
                NormalizedEmail = "OTHER-ADMIN-TRANSACTION-CUSTOMER@EXAMPLE.COM",
                PasswordHash = "test-hash",
                Role = UserRole.Customer
            });
        }

        context.Accounts.AddRange(accounts);
        context.LedgerAccounts.AddRange(ledgerAccounts);
        context.Transactions.AddRange(transactions);
        context.LedgerEntries.AddRange(ledgerEntries);
        await context.SaveChangesAsync();
    }

    private static Account CreateAccount(Guid userId, string currency) => new()
    {
        Id = Guid.NewGuid(),
        UserId = userId,
        AccountNumber = Interlocked.Increment(ref _accountNumber).ToString("D12"),
        AccountType = AccountType.Checking,
        Currency = currency,
        Balance = 10_000,
        Status = AccountStatus.Active,
        CreatedAt = DateTimeOffset.UtcNow
    };

    private static LedgerAccount CreateLedgerAccount(string code, string name, string currency) => new()
    {
        Id = Guid.NewGuid(),
        Code = code,
        Name = name,
        AccountType = LedgerAccountType.Asset,
        Currency = currency,
        Balance = 10_000,
        CreatedAt = DateTimeOffset.UtcNow
    };

    private static Transaction CreateTransaction(
        TransactionType type,
        Guid? sourceAccountId,
        Guid? destinationAccountId,
        DateTimeOffset createdAt,
        Guid? id = null) => new()
    {
        Id = id ?? Guid.NewGuid(),
        SourceAccountId = sourceAccountId,
        DestinationAccountId = destinationAccountId,
        Amount = 800,
        Type = type,
        Status = TransactionStatus.Completed,
        Description = $"Admin monitoring {type}",
        CreatedAt = createdAt
    };

    private static LedgerEntry CreateLedgerEntry(
        Guid transactionId,
        Guid? accountId,
        Guid? ledgerAccountId,
        LedgerEntryType entryType,
        long amount,
        long balanceAfter,
        DateTimeOffset createdAt,
        Guid id) => new()
    {
        Id = id,
        TransactionId = transactionId,
        AccountId = accountId,
        LedgerAccountId = ledgerAccountId,
        EntryType = entryType,
        Amount = amount,
        BalanceAfter = balanceAfter,
        CreatedAt = createdAt
    };

    private Task<HttpResponseMessage> GetAsAdminAsync(string path) =>
        SendAuthorizedAsync(path, "Admin");

    private async Task<HttpResponseMessage> SendAuthorizedAsync(string path, string role)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            CreateToken(AuthenticationApiFactory.UserId, role));
        return await _client.SendAsync(request);
    }

    private static string CreateToken(Guid userId, string role)
    {
        var now = DateTime.UtcNow;
        var token = new JwtSecurityToken(
            issuer: AuthenticationApiFactory.Issuer,
            audience: AuthenticationApiFactory.Audience,
            claims:
            [
                new Claim(JwtRegisteredClaimNames.Sub, userId.ToString()),
                new Claim("role", role),
                new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString())
            ],
            notBefore: now.AddSeconds(-1),
            expires: now.AddMinutes(15),
            signingCredentials: new SigningCredentials(
                new SymmetricSecurityKey(AuthenticationApiFactory.SigningKey),
                SecurityAlgorithms.HmacSha256));

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private static string[] GetPropertyNames(JsonElement element) =>
        element.EnumerateObject()
            .Select(property => property.Name)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
}
