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

public sealed class AdminAccountOverviewApiTests : IClassFixture<AuthenticationApiFactory>
{
    private static readonly Guid OtherUserId =
        Guid.Parse("8010c19e-5fae-48d0-a054-214022875ec1");

    private static long _accountNumber = 460000000000;

    private readonly AuthenticationApiFactory _factory;
    private readonly HttpClient _client;

    public AdminAccountOverviewApiTests(AuthenticationApiFactory factory)
    {
        _factory = factory;
        _client = factory.Client;
    }

    [Fact]
    public async Task Admin_retrieves_all_accounts_without_unnecessary_customer_fields()
    {
        var accounts = await SeedAccountsAsync();

        using var response = await GetAsAdminAsync("/api/admin/accounts");

        Assert.True(
            response.StatusCode == HttpStatusCode.OK,
            await response.Content.ReadAsStringAsync());
        var result = await response.Content.ReadFromJsonAsync<AdminAccountListResponseDto>();
        Assert.NotNull(result);
        Assert.Equal(4, result.TotalCount);
        Assert.Equal(1, result.Page);
        Assert.Equal(20, result.PageSize);
        Assert.Equal(
            [
                accounts[3].Id,
                accounts[2].Id,
                accounts[1].Id,
                accounts[0].Id
            ],
            result.Items.Select(account => account.Id));

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(
            new[] { "items", "page", "pageSize", "totalCount" },
            document.RootElement.EnumerateObject()
                .Select(property => property.Name)
                .OrderBy(name => name, StringComparer.Ordinal));
        var expectedAccountFields = new[]
        {
            "accountNumber",
            "accountType",
            "balance",
            "createdAt",
            "currency",
            "id",
            "status"
        };
        foreach (var account in document.RootElement.GetProperty("items").EnumerateArray())
        {
            Assert.Equal(
                expectedAccountFields,
                account.EnumerateObject()
                    .Select(property => property.Name)
                    .OrderBy(name => name, StringComparer.Ordinal));
        }

        var listedAccount = Assert.Single(result.Items, account => account.Id == accounts[1].Id);
        Assert.Equal(accounts[1].AccountNumber, listedAccount.AccountNumber);
        Assert.Equal(accounts[1].AccountType, listedAccount.AccountType);
        Assert.Equal(accounts[1].Currency, listedAccount.Currency);
        Assert.Equal(accounts[1].Balance, listedAccount.Balance);
        Assert.Equal(accounts[1].Status, listedAccount.Status);
        Assert.Equal(accounts[1].CreatedAt, listedAccount.CreatedAt);
    }

    [Fact]
    public async Task Admin_account_pagination_returns_the_requested_slice()
    {
        var accounts = await SeedAccountsAsync();

        using var response = await GetAsAdminAsync("/api/admin/accounts?page=2&pageSize=2");

        Assert.True(
            response.StatusCode == HttpStatusCode.OK,
            await response.Content.ReadAsStringAsync());
        var result = await response.Content.ReadFromJsonAsync<AdminAccountListResponseDto>();
        Assert.NotNull(result);
        Assert.Equal(4, result.TotalCount);
        Assert.Equal(2, result.Page);
        Assert.Equal(2, result.PageSize);
        Assert.Equal(
            [accounts[1].Id, accounts[0].Id],
            result.Items.Select(account => account.Id));
    }

    [Fact]
    public async Task Default_and_maximum_page_sizes_are_supported()
    {
        await SeedAccountsAsync(105);

        using var defaultResponse = await GetAsAdminAsync("/api/admin/accounts");
        Assert.Equal(HttpStatusCode.OK, defaultResponse.StatusCode);
        var defaultResult = await defaultResponse.Content
            .ReadFromJsonAsync<AdminAccountListResponseDto>();
        Assert.NotNull(defaultResult);
        Assert.Equal(105, defaultResult.TotalCount);
        Assert.Equal(1, defaultResult.Page);
        Assert.Equal(20, defaultResult.PageSize);
        Assert.Equal(20, defaultResult.Items.Count);

        using var maximumResponse = await GetAsAdminAsync("/api/admin/accounts?pageSize=100");
        Assert.Equal(HttpStatusCode.OK, maximumResponse.StatusCode);
        var maximumResult = await maximumResponse.Content
            .ReadFromJsonAsync<AdminAccountListResponseDto>();
        Assert.NotNull(maximumResult);
        Assert.Equal(105, maximumResult.TotalCount);
        Assert.Equal(100, maximumResult.PageSize);
        Assert.Equal(100, maximumResult.Items.Count);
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
    public async Task Invalid_pagination_values_return_bad_request(string query)
    {
        using var response = await GetAsAdminAsync("/api/admin/accounts" + query);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Admin_summary_groups_account_counts_and_balances_by_type_and_currency()
    {
        await SeedAccountsAsync();

        using var response = await GetAsAdminAsync("/api/admin/accounts/summary");

        Assert.True(
            response.StatusCode == HttpStatusCode.OK,
            await response.Content.ReadAsStringAsync());
        var result = await response.Content.ReadFromJsonAsync<AdminAccountSummaryDto>();
        Assert.NotNull(result);
        Assert.Equal(4, result.TotalAccountCount);
        Assert.Equal(2, result.ActiveAccountCount);
        Assert.Equal(2, result.FrozenAccountCount);
        Assert.Equal(
            [
                (AccountType.Checking, 2),
                (AccountType.Savings, 2)
            ],
            result.AccountTypeCounts
                .Select(item => (item.AccountType, item.Count)));
        Assert.Equal(
            [
                ("INR", 1_500L),
                ("USD", 2_300L)
            ],
            result.CurrencyBalanceTotals
                .Select(item => (item.Currency, item.TotalBalance)));
        Assert.NotEqual(
            result.CurrencyBalanceTotals[0].TotalBalance,
            result.CurrencyBalanceTotals[1].TotalBalance);
    }

    [Fact]
    public async Task Empty_account_database_returns_zero_counts_and_empty_groups()
    {
        await ClearAccountsAsync();

        using var response = await GetAsAdminAsync("/api/admin/accounts/summary");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<AdminAccountSummaryDto>();
        Assert.NotNull(result);
        Assert.Equal(0, result.TotalAccountCount);
        Assert.Equal(0, result.ActiveAccountCount);
        Assert.Equal(0, result.FrozenAccountCount);
        Assert.Empty(result.AccountTypeCounts);
        Assert.Empty(result.CurrencyBalanceTotals);
    }

    [Theory]
    [InlineData("/api/admin/accounts")]
    [InlineData("/api/admin/accounts/summary")]
    public async Task Customer_is_forbidden_from_admin_account_overview(string path)
    {
        using var response = await SendAuthorizedAsync(path, "Customer");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Theory]
    [InlineData("/api/admin/accounts")]
    [InlineData("/api/admin/accounts/summary")]
    public async Task Unauthenticated_admin_account_overview_requests_are_rejected(string path)
    {
        using var response = await _client.GetAsync(path);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private async Task<Account[]> SeedAccountsAsync(int count = 4)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await context.Accounts.ExecuteDeleteAsync();

        if (!await context.Users.AnyAsync(user => user.Id == OtherUserId))
        {
            context.Users.Add(new User
            {
                Id = OtherUserId,
                FullName = "Other Admin Overview Customer",
                Email = "other-admin-overview-customer@example.com",
                NormalizedEmail = "OTHER-ADMIN-OVERVIEW-CUSTOMER@EXAMPLE.COM",
                PasswordHash = "test-hash",
                Role = UserRole.Customer
            });
            await context.SaveChangesAsync();
        }

        Account[] accounts;
        if (count == 4)
        {
            var firstDate = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var sharedDate = firstDate.AddDays(1);
            accounts =
            [
                CreateAccount(
                    AuthenticationApiFactory.UserId,
                    Guid.Parse("00000000-0000-0000-0000-000000000001"),
                    AccountType.Checking,
                    "INR",
                    1_000,
                    AccountStatus.Active,
                    firstDate),
                CreateAccount(
                    OtherUserId,
                    Guid.Parse("00000000-0000-0000-0000-000000000002"),
                    AccountType.Checking,
                    "USD",
                    2_000,
                    AccountStatus.Frozen,
                    sharedDate),
                CreateAccount(
                    AuthenticationApiFactory.UserId,
                    Guid.Parse("00000000-0000-0000-0000-000000000003"),
                    AccountType.Savings,
                    "INR",
                    500,
                    AccountStatus.Active,
                    sharedDate),
                CreateAccount(
                    OtherUserId,
                    Guid.Parse("00000000-0000-0000-0000-000000000004"),
                    AccountType.Savings,
                    "USD",
                    300,
                    AccountStatus.Frozen,
                    firstDate.AddDays(2))
            ];
        }
        else
        {
            accounts = Enumerable.Range(0, count)
                .Select(index => CreateAccount(
                    index % 2 == 0
                        ? AuthenticationApiFactory.UserId
                        : OtherUserId,
                    Guid.NewGuid(),
                    index % 2 == 0 ? AccountType.Checking : AccountType.Savings,
                    index % 2 == 0 ? "INR" : "USD",
                    index + 1,
                    index % 2 == 0 ? AccountStatus.Active : AccountStatus.Frozen,
                    new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero).AddMinutes(index)))
                .ToArray();
        }

        context.Accounts.AddRange(accounts);
        await context.SaveChangesAsync();
        return accounts;
    }

    private async Task ClearAccountsAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await context.Accounts.ExecuteDeleteAsync();
    }

    private static Account CreateAccount(
        Guid userId,
        Guid id,
        AccountType accountType,
        string currency,
        long balance,
        AccountStatus status,
        DateTimeOffset createdAt) => new()
    {
        Id = id,
        UserId = userId,
        AccountNumber = Interlocked.Increment(ref _accountNumber).ToString("D12"),
        AccountType = accountType,
        Currency = currency,
        Balance = balance,
        Status = status,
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
}
