using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using CoreBanking.Api.Data;
using CoreBanking.Api.DTOs;
using CoreBanking.Api.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

namespace CoreBanking.Api.Tests;

public sealed class AccountRetrievalApiTests : IClassFixture<AuthenticationApiFactory>
{
    private static readonly Guid OtherUserId =
        Guid.Parse("8010c19e-5fae-48d0-a054-214022875ec1");

    private readonly AuthenticationApiFactory _factory;
    private readonly HttpClient _client;

    public AccountRetrievalApiTests(AuthenticationApiFactory factory)
    {
        _factory = factory;
        _client = factory.Client;
    }

    [Fact]
    public async Task Customer_retrieves_only_their_accounts_ordered_newest_first()
    {
        var (oldAccount, newAccount, otherUserAccount) = await SeedAccountsAsync();

        using var request = AuthorizedRequest(
            HttpMethod.Get,
            $"/api/accounts?userId={OtherUserId}");
        using var response = await _client.SendAsync(request);

        Assert.True(
            response.StatusCode == HttpStatusCode.OK,
            await response.Content.ReadAsStringAsync());
        var accounts = await response.Content.ReadFromJsonAsync<List<AccountResponseDto>>();
        Assert.NotNull(accounts);
        Assert.Equal(
            [newAccount.Id, oldAccount.Id],
            accounts.Select(account => account.Id));
        Assert.DoesNotContain(accounts, account => account.Id == otherUserAccount.Id);
        AssertResponseDoesNotExposeInternalFields(await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Customer_receives_empty_array_when_they_have_no_accounts()
    {
        await ClearAccountsAsync();

        using var request = AuthorizedRequest(HttpMethod.Get, "/api/accounts");
        using var response = await _client.SendAsync(request);

        Assert.True(
            response.StatusCode == HttpStatusCode.OK,
            await response.Content.ReadAsStringAsync());
        Assert.Equal(
            "[]",
            await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Customer_retrieves_own_account_details_without_internal_fields()
    {
        var (_, account, _) = await SeedAccountsAsync();

        using var request = AuthorizedRequest(HttpMethod.Get, $"/api/accounts/{account.Id}");
        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<AccountResponseDto>();
        Assert.NotNull(result);
        Assert.Equal(account.Id, result.Id);
        Assert.Equal(account.AccountNumber, result.AccountNumber);
        AssertResponseDoesNotExposeInternalFields(await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Customer_gets_same_not_found_response_for_another_users_and_nonexistent_accounts()
    {
        var (_, _, otherUserAccount) = await SeedAccountsAsync();
        var nonexistentAccountId = Guid.NewGuid();

        using var otherRequest = AuthorizedRequest(
            HttpMethod.Get,
            $"/api/accounts/{otherUserAccount.Id}");
        using var otherResponse = await _client.SendAsync(otherRequest);

        using var missingRequest = AuthorizedRequest(
            HttpMethod.Get,
            $"/api/accounts/{nonexistentAccountId}");
        using var missingResponse = await _client.SendAsync(missingRequest);

        Assert.Equal(HttpStatusCode.NotFound, otherResponse.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, missingResponse.StatusCode);
    }

    [Theory]
    [InlineData("/api/accounts")]
    [InlineData("/api/accounts/8010c19e-5fae-48d0-a054-214022875ec1")]
    public async Task Unauthenticated_customer_account_reads_are_rejected(string path)
    {
        using var response = await _client.GetAsync(path);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("/api/accounts")]
    [InlineData("/api/accounts/8010c19e-5fae-48d0-a054-214022875ec1")]
    public async Task Admin_cannot_read_customer_accounts(string path)
    {
        using var request = AuthorizedRequest(HttpMethod.Get, path, "Admin");
        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Customer_cannot_use_query_parameters_to_read_another_users_accounts()
    {
        var (_, _, otherUserAccount) = await SeedAccountsAsync();

        using var listRequest = AuthorizedRequest(
            HttpMethod.Get,
            $"/api/accounts?userId={OtherUserId}&ownerId={OtherUserId}");
        using var listResponse = await _client.SendAsync(listRequest);

        using var itemRequest = AuthorizedRequest(
            HttpMethod.Get,
            $"/api/accounts/{otherUserAccount.Id}?userId={OtherUserId}");
        using var itemResponse = await _client.SendAsync(itemRequest);

        Assert.True(
            listResponse.StatusCode == HttpStatusCode.OK,
            await listResponse.Content.ReadAsStringAsync());
        var list = await listResponse.Content.ReadFromJsonAsync<List<AccountResponseDto>>();
        Assert.NotNull(list);
        Assert.All(list, account => Assert.NotEqual(otherUserAccount.Id, account.Id));
        Assert.Equal(HttpStatusCode.NotFound, itemResponse.StatusCode);
    }

    private async Task<(Account Old, Account New, Account Other)> SeedAccountsAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await context.Accounts.ExecuteDeleteAsync();

        if (!await context.Users.AnyAsync(user => user.Id == OtherUserId))
        {
            context.Users.Add(new User
            {
                Id = OtherUserId,
                FullName = "Other Customer",
                Email = "other-customer@example.com",
                NormalizedEmail = "OTHER-CUSTOMER@EXAMPLE.COM",
                PasswordHash = "test-hash",
                Role = UserRole.Customer
            });
            await context.SaveChangesAsync();
        }

        var createdAt = DateTimeOffset.UtcNow;
        var oldAccount = CreateAccount(
            AuthenticationApiFactory.UserId,
            "120000000001",
            createdAt.AddDays(-1));
        var newAccount = CreateAccount(
            AuthenticationApiFactory.UserId,
            "120000000002",
            createdAt);
        var otherAccount = CreateAccount(
            OtherUserId,
            "120000000003",
            createdAt.AddDays(1));
        context.Accounts.AddRange(oldAccount, newAccount, otherAccount);
        await context.SaveChangesAsync();
        return (oldAccount, newAccount, otherAccount);
    }

    private async Task ClearAccountsAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await context.Accounts.ExecuteDeleteAsync();
    }

    private HttpRequestMessage AuthorizedRequest(
        HttpMethod method,
        string path,
        string role = "Customer")
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            CreateToken(AuthenticationApiFactory.UserId, role));
        return request;
    }

    private static Account CreateAccount(Guid userId, string accountNumber, DateTimeOffset createdAt) => new()
    {
        Id = Guid.NewGuid(),
        UserId = userId,
        AccountNumber = accountNumber,
        AccountType = AccountType.Checking,
        Currency = "INR",
        CreatedAt = createdAt
    };

    private static void AssertResponseDoesNotExposeInternalFields(string json)
    {
        using var document = JsonDocument.Parse(json);
        var expectedProperties = new HashSet<string>(
            ["id", "accountNumber", "accountType", "currency", "balance", "status", "createdAt"],
            StringComparer.Ordinal);

        if (document.RootElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var account in document.RootElement.EnumerateArray())
            {
                AssertAccountResponseProperties(account, expectedProperties);
            }
        }
        else
        {
            AssertAccountResponseProperties(document.RootElement, expectedProperties);
        }
    }

    private static void AssertAccountResponseProperties(
        JsonElement account,
        HashSet<string> expectedProperties)
    {
        Assert.Equal(
            expectedProperties.Order(),
            account.EnumerateObject().Select(property => property.Name).Order());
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
