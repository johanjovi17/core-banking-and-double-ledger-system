using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using CoreBanking.Api.Data;
using CoreBanking.Api.DTOs;
using CoreBanking.Api.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

namespace CoreBanking.Api.Tests;

public sealed class AccountCreationApiTests : IClassFixture<AuthenticationApiFactory>
{
    private readonly AuthenticationApiFactory _factory;
    private readonly HttpClient _client;

    public AccountCreationApiTests(AuthenticationApiFactory factory)
    {
        _factory = factory;
        _client = factory.Client;
    }

    [Theory]
    [InlineData(AccountType.Checking, "INR")]
    [InlineData(AccountType.Savings, "USD")]
    public async Task Customer_can_create_supported_account_types(
        AccountType accountType,
        string currency)
    {
        using var response = await SendCreateRequestAsync(
            CustomerToken(),
            new AccountCreationRequestDto
            {
                AccountType = accountType,
                Currency = currency
            });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<AccountResponseDto>();
        Assert.NotNull(result);
        Assert.NotEqual(Guid.Empty, result.Id);
        Assert.Equal(accountType, result.AccountType);
        Assert.Equal(currency, result.Currency);
        Assert.Equal(0L, result.Balance);
        Assert.Equal(AccountStatus.Active, result.Status);
        Assert.Equal(TimeSpan.Zero, result.CreatedAt.Offset);
        Assert.Equal(12, result.AccountNumber.Length);
        Assert.All(result.AccountNumber, character => Assert.InRange(character, '0', '9'));

        var storedAccount = await FindAccountAsync(result.Id);
        Assert.NotNull(storedAccount);
        Assert.Equal(AuthenticationApiFactory.UserId, storedAccount.UserId);
        Assert.Equal(1L, storedAccount.Version);
    }

    [Fact]
    public async Task Unauthenticated_request_is_rejected()
    {
        using var response = await _client.PostAsJsonAsync(
            "/api/accounts",
            new AccountCreationRequestDto
            {
                AccountType = AccountType.Checking,
                Currency = "INR"
            });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Admin_cannot_use_customer_only_endpoint()
    {
        using var response = await SendCreateRequestAsync(
            CreateToken(AuthenticationApiFactory.UserId, "Admin"),
            new AccountCreationRequestDto
            {
                AccountType = AccountType.Checking,
                Currency = "INR"
            });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Account_numbers_are_unique_across_created_accounts()
    {
        using var firstResponse = await SendCreateRequestAsync(
            CustomerToken(),
            new AccountCreationRequestDto
            {
                AccountType = AccountType.Checking,
                Currency = "INR"
            });
        using var secondResponse = await SendCreateRequestAsync(
            CustomerToken(),
            new AccountCreationRequestDto
            {
                AccountType = AccountType.Savings,
                Currency = "USD"
            });

        Assert.Equal(HttpStatusCode.Created, firstResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Created, secondResponse.StatusCode);
        var first = await firstResponse.Content.ReadFromJsonAsync<AccountResponseDto>();
        var second = await secondResponse.Content.ReadFromJsonAsync<AccountResponseDto>();
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.NotEqual(first.AccountNumber, second.AccountNumber);
    }

    [Fact]
    public async Task Request_cannot_override_server_owned_account_fields()
    {
        var maliciousUserId = Guid.NewGuid();
        var body = new
        {
            accountType = (int)AccountType.Checking,
            currency = "INR",
            id = Guid.NewGuid(),
            userId = maliciousUserId,
            accountNumber = "000000000001",
            balance = 999999L,
            status = (int)AccountStatus.Frozen,
            version = 50L,
            createdAt = DateTimeOffset.UtcNow.AddYears(-1)
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/accounts")
        {
            Content = JsonContent.Create(body)
        };
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            CustomerToken());

        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<AccountResponseDto>();
        Assert.NotNull(result);
        Assert.Equal(0L, result.Balance);
        Assert.Equal(AccountStatus.Active, result.Status);
        Assert.NotEqual("000000000001", result.AccountNumber);

        var stored = await FindAccountAsync(result.Id);
        Assert.NotNull(stored);
        Assert.Equal(AuthenticationApiFactory.UserId, stored.UserId);
        Assert.NotEqual(maliciousUserId, stored.UserId);
        Assert.Equal(1L, stored.Version);
    }

    [Theory]
    [InlineData("""{"accountType":99,"currency":"INR"}""")]
    [InlineData("""{"accountType":0,"currency":"EUR"}""")]
    [InlineData("""{"accountType":null,"currency":"INR"}""")]
    [InlineData("""{"accountType":1}""")]
    public async Task Invalid_account_type_or_currency_returns_bad_request(string json)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/accounts")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            CustomerToken());

        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    private async Task<HttpResponseMessage> SendCreateRequestAsync(
        string token,
        AccountCreationRequestDto requestBody)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/accounts")
        {
            Content = JsonContent.Create(requestBody)
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await _client.SendAsync(request);
    }

    private async Task<Account?> FindAccountAsync(Guid accountId)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return await context.Accounts
            .AsNoTracking()
            .SingleOrDefaultAsync(account => account.Id == accountId);
    }

    private static string CustomerToken() =>
        CreateToken(AuthenticationApiFactory.UserId, "Customer");

    private static string CreateToken(Guid userId, string role)
    {
        var now = DateTime.UtcNow;
        var jwt = new JwtSecurityToken(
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

        return new JwtSecurityTokenHandler().WriteToken(jwt);
    }
}
