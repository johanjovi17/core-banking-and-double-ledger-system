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

public sealed class TransferApiTests : IClassFixture<AuthenticationApiFactory>
{
    private static long _accountSequence;

    private readonly AuthenticationApiFactory _factory;
    private readonly HttpClient _client;

    public TransferApiTests(AuthenticationApiFactory factory)
    {
        _factory = factory;
        _client = factory.Client;
    }

    [Fact]
    public async Task Customer_can_transfer_between_own_accounts()
    {
        var (sourceAccountId, destinationAccountId) = await AddAccountsAsync();
        using var request = CreateRequest(
            sourceAccountId,
            destinationAccountId,
            100,
            "Customer");

        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<TransferResponseDto>();
        Assert.NotNull(result);
        Assert.Equal(sourceAccountId, result.SourceAccountId);
        Assert.Equal(destinationAccountId, result.DestinationAccountId);
        Assert.Equal(100L, result.Amount);
        Assert.Equal("INR", result.Currency);
        Assert.Equal(TransactionType.Transfer, result.Type);
        Assert.Equal(TransactionStatus.Completed, result.Status);

        await using var scope = _factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var source = await context.Accounts
            .SingleAsync(account => account.Id == sourceAccountId);
        var destination = await context.Accounts
            .SingleAsync(account => account.Id == destinationAccountId);
        var transaction = await context.Transactions.SingleAsync(item => item.Id == result.Id);
        var entries = await context.LedgerEntries
            .Where(entry => entry.TransactionId == result.Id)
            .ToArrayAsync();

        Assert.Equal(900L, source.Balance);
        Assert.Equal(200L, destination.Balance);
        Assert.Equal(TransactionType.Transfer, transaction.Type);
        Assert.Equal(TransactionStatus.Completed, transaction.Status);
        Assert.Equal(sourceAccountId, transaction.SourceAccountId);
        Assert.Equal(destinationAccountId, transaction.DestinationAccountId);
        Assert.Equal(2, entries.Length);
        Assert.Contains(entries, entry =>
            entry.AccountId == sourceAccountId
            && entry.EntryType == LedgerEntryType.Debit
            && entry.Amount == 100);
        Assert.Contains(entries, entry =>
            entry.AccountId == destinationAccountId
            && entry.EntryType == LedgerEntryType.Credit
            && entry.Amount == 100);
    }

    [Fact]
    public async Task Transfer_requires_customer_authentication_and_role()
    {
        using var unauthenticated = await _client.PostAsJsonAsync(
            $"/api/accounts/{Guid.NewGuid()}/transfers",
            new TransferRequestDto
            {
                DestinationAccountId = Guid.NewGuid(),
                Amount = 100
            });
        using var admin = CreateRequest(Guid.NewGuid(), Guid.NewGuid(), 100, "Admin");
        using var forbidden = await _client.SendAsync(admin);

        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }

    private async Task<(Guid SourceId, Guid DestinationId)> AddAccountsAsync()
    {
        var sourceId = Guid.NewGuid();
        var destinationId = Guid.NewGuid();
        await using var scope = _factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        context.Accounts.AddRange(
            CreateAccount(sourceId, 1_000),
            CreateAccount(destinationId, 100));
        await context.SaveChangesAsync();
        return (sourceId, destinationId);
    }

    private static Account CreateAccount(Guid accountId, long balance) => new()
    {
        Id = accountId,
        UserId = AuthenticationApiFactory.UserId,
        AccountNumber = $"6{Interlocked.Increment(ref _accountSequence):D11}",
        AccountType = AccountType.Checking,
        Currency = "INR",
        Balance = balance,
        Status = AccountStatus.Active
    };

    private HttpRequestMessage CreateRequest(
        Guid sourceAccountId,
        Guid destinationAccountId,
        long amount,
        string role)
    {
        var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/accounts/{sourceAccountId}/transfers")
        {
            Content = JsonContent.Create(new TransferRequestDto
            {
                DestinationAccountId = destinationAccountId,
                Amount = amount
            })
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
