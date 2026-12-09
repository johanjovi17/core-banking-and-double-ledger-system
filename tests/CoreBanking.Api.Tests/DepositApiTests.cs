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

public sealed class DepositApiTests : IClassFixture<AuthenticationApiFactory>
{
    private static long _accountSequence;

    private readonly AuthenticationApiFactory _factory;
    private readonly HttpClient _client;

    public DepositApiTests(AuthenticationApiFactory factory)
    {
        _factory = factory;
        _client = factory.Client;
    }

    [Fact]
    public async Task Customer_can_deposit_to_own_account_and_claim_owns_customer_identity()
    {
        var accountId = await AddAccountAsync(AuthenticationApiFactory.UserId);
        await EnsureCashLedgerAccountAsync();
        var forgedUserId = Guid.NewGuid();

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/accounts/{accountId}/deposits")
        {
            Content = JsonContent.Create(new
            {
                amount = 5_000L,
                description = "API deposit",
                userId = forgedUserId,
                currency = "USD"
            })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            CreateToken(AuthenticationApiFactory.UserId, "Customer"));

        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<DepositResponseDto>();
        Assert.NotNull(result);
        Assert.Equal(accountId, result.DestinationAccountId);
        Assert.Equal(5_000L, result.Amount);
        Assert.Equal("INR", result.Currency);
        Assert.Equal(TransactionType.Deposit, result.Type);
        Assert.Equal(TransactionStatus.Completed, result.Status);
        Assert.Equal("API deposit", result.Description);

        using var document = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync());
        Assert.DoesNotContain("userId", document.RootElement.EnumerateObject()
            .Select(property => property.Name));
        Assert.DoesNotContain("ledgerAccountId", document.RootElement.EnumerateObject()
            .Select(property => property.Name));

        await using var scope = _factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Equal(
            AuthenticationApiFactory.UserId,
            (await context.Accounts.SingleAsync(account => account.Id == accountId)).UserId);
    }

    [Fact]
    public async Task Customer_cannot_deposit_to_another_customers_account()
    {
        var otherCustomerId = Guid.NewGuid();
        var accountId = await AddAccountAsync(otherCustomerId);
        using var request = CreateRequest(accountId, 100, "Customer");

        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Deposit_requires_customer_authentication_and_role()
    {
        using var unauthenticated = await _client.PostAsJsonAsync(
            $"/api/accounts/{Guid.NewGuid()}/deposits",
            new DepositRequestDto { Amount = 100 });
        using var admin = CreateRequest(Guid.NewGuid(), 100, "Admin");
        using var forbidden = await _client.SendAsync(admin);

        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }

    private async Task<Guid> AddAccountAsync(Guid ownerId)
    {
        var accountId = Guid.NewGuid();
        await using var scope = _factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        if (ownerId != AuthenticationApiFactory.UserId)
        {
            context.Users.Add(new User
            {
                Id = ownerId,
                FullName = "Other Customer",
                Email = $"{ownerId:N}@example.com",
                NormalizedEmail = $"{ownerId:N}@EXAMPLE.COM",
                PasswordHash = "test-hash",
                Role = UserRole.Customer
            });
        }

        context.Accounts.Add(new Account
        {
            Id = accountId,
            UserId = ownerId,
            AccountNumber = $"9{Interlocked.Increment(ref _accountSequence):D11}",
            AccountType = AccountType.Checking,
            Currency = "INR",
            Balance = 0,
            Status = AccountStatus.Active
        });
        await context.SaveChangesAsync();
        return accountId;
    }

    private async Task EnsureCashLedgerAccountAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        if (await context.LedgerAccounts.AnyAsync(account => account.Code == "CASH-INR"))
        {
            return;
        }

        context.LedgerAccounts.Add(new LedgerAccount
        {
            Id = Guid.NewGuid(),
            Code = "CASH-INR",
            Name = "Bank Cash - INR",
            AccountType = LedgerAccountType.Asset,
            Currency = "INR",
            Balance = 0,
            Version = 1,
            IsActive = true
        });
        await context.SaveChangesAsync();
    }

    private HttpRequestMessage CreateRequest(Guid accountId, long amount, string role)
    {
        var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/accounts/{accountId}/deposits")
        {
            Content = JsonContent.Create(new DepositRequestDto { Amount = amount })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            CreateToken(AuthenticationApiFactory.UserId, role));
        return request;
    }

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
