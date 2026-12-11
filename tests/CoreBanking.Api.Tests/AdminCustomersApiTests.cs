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

public sealed class AdminCustomersApiTests : IClassFixture<AuthenticationApiFactory>
{
    private static long _accountNumber = 480000000000;

    private readonly AuthenticationApiFactory _factory;
    private readonly HttpClient _client;

    public AdminCustomersApiTests(AuthenticationApiFactory factory)
    {
        _factory = factory;
        _client = factory.Client;
    }

    [Fact]
    public async Task Admin_lists_only_customers_with_account_counts_and_safe_fields()
    {
        var (existingCustomerCount, seeds) = await SeedUsersAsync(
            (UserRole.Customer, 0),
            (UserRole.Customer, 2),
            (UserRole.Admin, 0));

        using var response = await GetAsAdminAsync("/api/admin/customers?pageSize=100");

        Assert.True(
            response.StatusCode == HttpStatusCode.OK,
            await response.Content.ReadAsStringAsync());
        var result = await response.Content.ReadFromJsonAsync<AdminCustomerListResponseDto>();
        Assert.NotNull(result);
        Assert.Equal(existingCustomerCount + 2, result.TotalCount);
        Assert.Equal(1, result.Page);
        Assert.Equal(100, result.PageSize);

        var zeroAccountCustomer = Assert.Single(
            result.Items,
            item => item.Id == seeds[0].User.Id);
        Assert.Equal(seeds[0].User.FullName, zeroAccountCustomer.FullName);
        Assert.Equal(seeds[0].User.Email, zeroAccountCustomer.Email);
        Assert.Equal(seeds[0].User.CreatedAt, zeroAccountCustomer.CreatedAt);
        Assert.Equal(0, zeroAccountCustomer.AccountCount);

        var multipleAccountCustomer = Assert.Single(
            result.Items,
            item => item.Id == seeds[1].User.Id);
        Assert.Equal(2, multipleAccountCustomer.AccountCount);
        Assert.DoesNotContain(result.Items, item => item.Id == seeds[2].User.Id);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(
            ["items", "page", "pageSize", "totalCount"],
            GetPropertyNames(document.RootElement));
        foreach (var item in document.RootElement.GetProperty("items").EnumerateArray())
        {
            Assert.Equal(
                ["accountCount", "createdAt", "email", "fullName", "id"],
                GetPropertyNames(item));
        }

        Assert.DoesNotContain("passwordHash", await response.Content.ReadAsStringAsync(),
            StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("refreshToken", await response.Content.ReadAsStringAsync(),
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Customer_list_supports_default_maximum_and_requested_pagination()
    {
        var customers = Enumerable.Repeat((UserRole.Customer, 0), 25).ToArray();
        var (existingCustomerCount, seeds) = await SeedUsersAsync(customers);

        using var defaultResponse = await GetAsAdminAsync("/api/admin/customers");
        Assert.Equal(HttpStatusCode.OK, defaultResponse.StatusCode);
        var defaultResult = await defaultResponse.Content
            .ReadFromJsonAsync<AdminCustomerListResponseDto>();
        Assert.NotNull(defaultResult);
        Assert.Equal(existingCustomerCount + seeds.Length, defaultResult.TotalCount);
        Assert.Equal(1, defaultResult.Page);
        Assert.Equal(20, defaultResult.PageSize);
        Assert.Equal(20, defaultResult.Items.Count);
        Assert.Equal(
            seeds.Reverse().Take(20).Select(seed => seed.User.Id),
            defaultResult.Items.Select(item => item.Id));

        using var pageResponse = await GetAsAdminAsync("/api/admin/customers?page=2&pageSize=2");
        Assert.Equal(HttpStatusCode.OK, pageResponse.StatusCode);
        var pageResult = await pageResponse.Content
            .ReadFromJsonAsync<AdminCustomerListResponseDto>();
        Assert.NotNull(pageResult);
        Assert.Equal(2, pageResult.Page);
        Assert.Equal(2, pageResult.PageSize);
        Assert.Equal(
            seeds.Reverse().Skip(2).Take(2).Select(seed => seed.User.Id),
            pageResult.Items.Select(item => item.Id));

        using var maximumResponse = await GetAsAdminAsync("/api/admin/customers?pageSize=100");
        Assert.Equal(HttpStatusCode.OK, maximumResponse.StatusCode);
        var maximumResult = await maximumResponse.Content
            .ReadFromJsonAsync<AdminCustomerListResponseDto>();
        Assert.NotNull(maximumResult);
        Assert.Equal(100, maximumResult.PageSize);
        Assert.Equal(
            Math.Min(100, maximumResult.TotalCount),
            maximumResult.Items.Count);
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
    public async Task Invalid_customer_list_pagination_returns_bad_request(string query)
    {
        using var response = await GetAsAdminAsync("/api/admin/customers" + query);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Admin_retrieves_customer_details_with_ordered_accounts_and_safe_fields()
    {
        var (_, seeds) = await SeedUsersAsync((UserRole.Customer, 2));
        var seed = seeds[0];

        using var response = await GetAsAdminAsync($"/api/admin/customers/{seed.User.Id}");

        Assert.True(
            response.StatusCode == HttpStatusCode.OK,
            await response.Content.ReadAsStringAsync());
        var result = await response.Content.ReadFromJsonAsync<AdminCustomerDetailsDto>();
        Assert.NotNull(result);
        Assert.Equal(seed.User.Id, result.Id);
        Assert.Equal(seed.User.FullName, result.FullName);
        Assert.Equal(seed.User.Email, result.Email);
        Assert.Equal(seed.User.CreatedAt, result.CreatedAt);
        Assert.Equal(
            seed.Accounts.Reverse().Select(account => account.Id),
            result.Accounts.Select(account => account.Id));

        var expectedAccount = seed.Accounts[1];
        var actualAccount = Assert.Single(result.Accounts, account => account.Id == expectedAccount.Id);
        Assert.Equal(expectedAccount.AccountNumber, actualAccount.AccountNumber);
        Assert.Equal(expectedAccount.AccountType, actualAccount.AccountType);
        Assert.Equal(expectedAccount.Currency, actualAccount.Currency);
        Assert.Equal(expectedAccount.Balance, actualAccount.Balance);
        Assert.Equal(expectedAccount.Status, actualAccount.Status);
        Assert.Equal(expectedAccount.CreatedAt, actualAccount.CreatedAt);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(
            ["accounts", "createdAt", "email", "fullName", "id"],
            GetPropertyNames(document.RootElement));
        foreach (var account in document.RootElement.GetProperty("accounts").EnumerateArray())
        {
            Assert.Equal(
                ["accountNumber", "accountType", "balance", "createdAt", "currency", "id", "status"],
                GetPropertyNames(account));
        }

        Assert.DoesNotContain("passwordHash", await response.Content.ReadAsStringAsync(),
            StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("refreshToken", await response.Content.ReadAsStringAsync(),
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Customer_details_with_no_accounts_returns_an_empty_array()
    {
        var (_, seeds) = await SeedUsersAsync((UserRole.Customer, 0));

        using var response = await GetAsAdminAsync($"/api/admin/customers/{seeds[0].User.Id}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<AdminCustomerDetailsDto>();
        Assert.NotNull(result);
        Assert.Empty(result.Accounts);
    }

    [Fact]
    public async Task Nonexistent_and_admin_customer_ids_both_return_not_found()
    {
        var (_, seeds) = await SeedUsersAsync((UserRole.Admin, 0));
        var nonexistentId = Guid.NewGuid();

        using var adminResponse = await GetAsAdminAsync(
            $"/api/admin/customers/{seeds[0].User.Id}");
        using var missingResponse = await GetAsAdminAsync(
            $"/api/admin/customers/{nonexistentId}");

        Assert.Equal(HttpStatusCode.NotFound, adminResponse.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, missingResponse.StatusCode);
    }

    [Theory]
    [InlineData("/api/admin/customers")]
    [InlineData("/api/admin/customers/00000000-0000-0000-0000-000000000001")]
    public async Task Customer_role_is_forbidden_from_customer_management(string path)
    {
        using var response = await SendAuthorizedAsync(path, "Customer");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Theory]
    [InlineData("/api/admin/customers")]
    [InlineData("/api/admin/customers/00000000-0000-0000-0000-000000000001")]
    public async Task Unauthenticated_customer_management_requests_are_rejected(string path)
    {
        using var response = await _client.GetAsync(path);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private async Task<(int ExistingCustomerCount, CustomerSeed[] Seeds)> SeedUsersAsync(
        params (UserRole Role, int AccountCount)[] definitions)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var existingCustomerCount = await context.Users
            .CountAsync(user => user.Role == UserRole.Customer);
        var createdAt = DateTimeOffset.UtcNow.AddDays(1);
        var users = definitions
            .Select((definition, index) =>
            {
                var email = $"admin-customer-{Guid.NewGuid():N}@example.com";
                return new User
                {
                    Id = Guid.NewGuid(),
                    FullName = $"Admin customer test {Guid.NewGuid():N}",
                    Email = email,
                    NormalizedEmail = email.ToUpperInvariant(),
                    PasswordHash = "must-not-be-returned",
                    Role = definition.Role,
                    CreatedAt = createdAt.AddSeconds(index)
                };
            })
            .ToArray();

        context.Users.AddRange(users);
        await context.SaveChangesAsync();

        var seeds = definitions
            .Select((definition, index) => new CustomerSeed(
                users[index],
                Enumerable.Range(0, definition.AccountCount)
                    .Select(accountIndex => CreateAccount(
                        users[index].Id,
                        createdAt.AddSeconds(index).AddMilliseconds(accountIndex)))
                    .ToArray()))
            .ToArray();
        context.Accounts.AddRange(seeds.SelectMany(seed => seed.Accounts));
        await context.SaveChangesAsync();

        return (existingCustomerCount, seeds);
    }

    private static Account CreateAccount(Guid userId, DateTimeOffset createdAt) => new()
    {
        Id = Guid.NewGuid(),
        UserId = userId,
        AccountNumber = Interlocked.Increment(ref _accountNumber).ToString("D12"),
        AccountType = AccountType.Checking,
        Currency = "INR",
        Balance = 1_234,
        Status = AccountStatus.Active,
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

    private sealed record CustomerSeed(User User, Account[] Accounts);
}
