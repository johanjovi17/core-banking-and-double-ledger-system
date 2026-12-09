using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using CoreBanking.Api.Data;
using CoreBanking.Api.DTOs;
using CoreBanking.Api.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

namespace CoreBanking.Api.Tests;

public sealed class WithdrawalApiTests : IClassFixture<AuthenticationApiFactory>
{
    private static long _accountSequence;

    private readonly AuthenticationApiFactory _factory;
    private readonly HttpClient _client;

    public WithdrawalApiTests(AuthenticationApiFactory factory)
    {
        _factory = factory;
        _client = factory.Client;
    }

    [Fact]
    public async Task Customer_can_withdraw_from_own_account()
    {
        var accountId = await AddAccountAsync(balance: 1_000);
        await EnsureCashLedgerAccountAsync(balance: 500);
        using var request = CreateRequest(accountId, 200, "Customer");

        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<WithdrawalResponseDto>();
        Assert.NotNull(result);
        Assert.Equal(accountId, result.SourceAccountId);
        Assert.Equal(200L, result.Amount);
        Assert.Equal("INR", result.Currency);
        Assert.Equal(TransactionType.Withdrawal, result.Type);
        Assert.Equal(TransactionStatus.Completed, result.Status);

        await using var scope = _factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var customer = await context.Accounts.SingleAsync(account => account.Id == accountId);
        var cash = await context.LedgerAccounts.SingleAsync(account => account.Code == "CASH-INR");
        var transaction = await context.Transactions.SingleAsync(item => item.Id == result.Id);
        var entries = await context.LedgerEntries
            .Where(entry => entry.TransactionId == result.Id)
            .ToArrayAsync();

        Assert.Equal(800L, customer.Balance);
        Assert.Equal(300L, cash.Balance);
        Assert.Equal(accountId, transaction.SourceAccountId);
        Assert.Null(transaction.DestinationAccountId);
        Assert.Equal(2, entries.Length);
        Assert.Contains(entries, entry =>
            entry.AccountId == accountId
            && entry.EntryType == LedgerEntryType.Debit
            && entry.Amount == 200);
        Assert.Contains(entries, entry =>
            entry.LedgerAccountId == cash.Id
            && entry.EntryType == LedgerEntryType.Credit
            && entry.Amount == 200);
    }

    [Fact]
    public async Task Withdrawal_requires_customer_authentication_and_positive_amount()
    {
        using var unauthenticated = await _client.PostAsJsonAsync(
            $"/api/accounts/{Guid.NewGuid()}/withdrawals",
            new WithdrawalRequestDto { Amount = 100 });
        using var admin = CreateRequest(Guid.NewGuid(), 100, "Admin");
        using var forbidden = await _client.SendAsync(admin);
        var accountId = await AddAccountAsync(balance: 1_000);
        using var invalidAmount = CreateRequest(accountId, 0, "Customer");
        using var badRequest = await _client.SendAsync(invalidAmount);

        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, badRequest.StatusCode);
    }

    private async Task<Guid> AddAccountAsync(long balance)
    {
        var accountId = Guid.NewGuid();
        await using var scope = _factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        context.Accounts.Add(new Account
        {
            Id = accountId,
            UserId = AuthenticationApiFactory.UserId,
            AccountNumber = $"8{Interlocked.Increment(ref _accountSequence):D11}",
            AccountType = AccountType.Checking,
            Currency = "INR",
            Balance = balance,
            Status = AccountStatus.Active
        });
        await context.SaveChangesAsync();
        return accountId;
    }

    private async Task EnsureCashLedgerAccountAsync(long balance)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var cash = await context.LedgerAccounts
            .SingleOrDefaultAsync(account => account.Code == "CASH-INR");
        if (cash is null)
        {
            context.LedgerAccounts.Add(new LedgerAccount
            {
                Id = Guid.NewGuid(),
                Code = "CASH-INR",
                Name = "Bank Cash - INR",
                AccountType = LedgerAccountType.Asset,
                Currency = "INR",
                Balance = balance,
                Version = 1,
                IsActive = true
            });
        }
        else
        {
            cash.Balance = balance;
        }

        await context.SaveChangesAsync();
    }

    private HttpRequestMessage CreateRequest(Guid accountId, long amount, string role)
    {
        var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/accounts/{accountId}/withdrawals")
        {
            Content = JsonContent.Create(new WithdrawalRequestDto { Amount = amount })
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
