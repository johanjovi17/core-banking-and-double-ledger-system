using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using CoreBanking.Api.Data;
using CoreBanking.Api.DTOs;
using CoreBanking.Api.Models;
using CoreBanking.Api.Services;
using Microsoft.AspNetCore.Http;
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
        var idempotencyKey = $"withdrawal-success-{Guid.NewGuid():N}";
        using var request = CreateRequest(
            accountId,
            200,
            "Customer",
            idempotencyKey,
            "Cash withdrawal");

        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("utf-8", response.Content.Headers.ContentType?.CharSet);
        Assert.Null(response.Headers.Location);
        var result = await response.Content.ReadFromJsonAsync<WithdrawalResponseDto>();
        Assert.NotNull(result);
        Assert.Equal(accountId, result.SourceAccountId);
        Assert.Equal(200L, result.Amount);
        Assert.Equal("INR", result.Currency);
        Assert.Equal(TransactionType.Withdrawal, result.Type);
        Assert.Equal(TransactionStatus.Completed, result.Status);
        Assert.Equal("Cash withdrawal", result.Description);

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
        var idempotencyRecord = await context.IdempotencyRecords
            .SingleAsync(record => record.IdempotencyKey == idempotencyKey);
        Assert.Equal(IdempotencyRecordStatus.Completed, idempotencyRecord.Status);
        Assert.Equal(StatusCodes.Status201Created, idempotencyRecord.ResponseStatusCode);
        Assert.Equal(
            await response.Content.ReadAsStringAsync(),
            idempotencyRecord.ResponseBody);
    }

    [Fact]
    public async Task Repeating_same_key_and_request_replays_exact_response_without_reposting()
    {
        var accountId = await AddAccountAsync(balance: 1_000);
        await EnsureCashLedgerAccountAsync(balance: 500);
        const long amount = 200;
        const string description = "same withdrawal";
        var key = $"withdrawal-replay-{Guid.NewGuid():N}";

        using var first = await SendWithdrawalAsync(accountId, amount, key, description);
        var originalBody = await first.Content.ReadAsStringAsync();
        using var replay = await SendWithdrawalAsync(accountId, amount, key, description);
        var replayBody = await replay.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, replay.StatusCode);
        Assert.Equal(originalBody, replayBody);
        Assert.Equal(
            first.Content.Headers.ContentType,
            replay.Content.Headers.ContentType);

        await using var scope = _factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var transactions = await context.Transactions
            .Where(item => item.SourceAccountId == accountId)
            .ToListAsync();
        Assert.Single(transactions);
        Assert.Equal(
            2,
            await context.LedgerEntries.CountAsync(
                entry => entry.TransactionId == transactions[0].Id));
        Assert.Equal(
            800,
            (await context.Accounts.SingleAsync(account => account.Id == accountId)).Balance);
        Assert.Equal(
            300,
            (await context.LedgerAccounts.SingleAsync(
                account => account.Code == "CASH-INR")).Balance);
        var record = await context.IdempotencyRecords
            .SingleAsync(item => item.IdempotencyKey == key);
        Assert.Equal(IdempotencyRecordStatus.Completed, record.Status);
        Assert.Equal(StatusCodes.Status201Created, record.ResponseStatusCode);
        Assert.Equal(originalBody, record.ResponseBody);
    }

    [Fact]
    public async Task Reusing_key_with_different_amount_returns_conflict()
    {
        var accountId = await AddAccountAsync(balance: 1_000);
        await EnsureCashLedgerAccountAsync(balance: 500);
        var key = $"withdrawal-different-amount-{Guid.NewGuid():N}";

        using var first = await SendWithdrawalAsync(accountId, 100, key);
        using var second = await SendWithdrawalAsync(accountId, 101, key);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        await AssertAccountBalanceAsync(accountId, 900);
    }

    [Fact]
    public async Task Reusing_key_with_different_account_returns_conflict()
    {
        var firstAccountId = await AddAccountAsync(balance: 1_000);
        var secondAccountId = await AddAccountAsync(balance: 1_000);
        await EnsureCashLedgerAccountAsync(balance: 1_000);
        var key = $"withdrawal-different-account-{Guid.NewGuid():N}";

        using var first = await SendWithdrawalAsync(firstAccountId, 100, key);
        using var second = await SendWithdrawalAsync(secondAccountId, 100, key);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        await AssertAccountBalanceAsync(firstAccountId, 900);
        await AssertAccountBalanceAsync(secondAccountId, 1_000);
    }

    [Fact]
    public async Task Reusing_key_with_different_description_returns_conflict()
    {
        var accountId = await AddAccountAsync(balance: 1_000);
        await EnsureCashLedgerAccountAsync(balance: 500);
        var key = $"withdrawal-different-description-{Guid.NewGuid():N}";

        using var first = await SendWithdrawalAsync(accountId, 100, key);
        using var second = await SendWithdrawalAsync(
            accountId,
            100,
            key,
            description: "provided");

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        await AssertAccountBalanceAsync(accountId, 900);
    }

    [Fact]
    public async Task Different_users_can_use_the_same_idempotency_key()
    {
        var otherUserId = Guid.NewGuid();
        var firstAccountId = await AddAccountAsync(balance: 500);
        var secondAccountId = await AddAccountAsync(balance: 500, ownerId: otherUserId);
        await EnsureCashLedgerAccountAsync(balance: 500);
        var key = $"withdrawal-same-key-different-users-{Guid.NewGuid():N}";

        using var first = await SendWithdrawalAsync(firstAccountId, 100, key);
        using var second = await SendWithdrawalAsync(
            secondAccountId,
            100,
            key,
            userId: otherUserId);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        await using var scope = _factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Equal(
            2,
            await context.IdempotencyRecords.CountAsync(record => record.IdempotencyKey == key));
    }

    [Fact]
    public async Task Withdrawal_without_idempotency_key_returns_bad_request()
    {
        var accountId = await AddAccountAsync(balance: 1_000);
        await EnsureCashLedgerAccountAsync(balance: 500);
        using var request = CreateRequest(
            accountId,
            100,
            "Customer",
            includeIdempotencyKey: false);

        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertAccountBalanceAsync(accountId, 1_000);
    }

    [Fact]
    public async Task Withdrawal_with_invalid_idempotency_key_returns_bad_request()
    {
        var accountId = await AddAccountAsync(balance: 1_000);
        await EnsureCashLedgerAccountAsync(balance: 500);
        using var response = await SendWithdrawalAsync(accountId, 100, new string('k', 256));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertAccountBalanceAsync(accountId, 1_000);
    }

    [Fact]
    public async Task Existing_in_progress_key_returns_conflict_without_processing_withdrawal()
    {
        var accountId = await AddAccountAsync(balance: 1_000);
        await EnsureCashLedgerAccountAsync(balance: 500);
        var key = $"withdrawal-in-progress-{Guid.NewGuid():N}";
        await SeedInProgressRecordAsync(accountId, 100, null, key);

        using var response = await SendWithdrawalAsync(accountId, 100, key);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        await AssertAccountBalanceAsync(accountId, 1_000);
        await AssertNoWithdrawalWasProcessedAsync(accountId);
    }

    [Fact]
    public async Task Retry_required_claim_returns_service_unavailable_without_processing_withdrawal()
    {
        var accountId = await AddAccountAsync(balance: 1_000);
        await EnsureCashLedgerAccountAsync(balance: 500);
        var key = $"withdrawal-retry-required-{Guid.NewGuid():N}";
        await SeedInProgressRecordAsync(accountId, 100, null, key);
        _factory.IdempotencyReadInterceptor.ArmNextRead();

        using var response = await SendWithdrawalAsync(accountId, 100, key);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        await AssertAccountBalanceAsync(accountId, 1_000);
        await AssertNoWithdrawalWasProcessedAsync(accountId);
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

    private async Task<Guid> AddAccountAsync(long balance, Guid? ownerId = null)
    {
        var accountId = Guid.NewGuid();
        var accountOwnerId = ownerId ?? AuthenticationApiFactory.UserId;
        await using var scope = _factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        if (accountOwnerId != AuthenticationApiFactory.UserId)
        {
            context.Users.Add(new User
            {
                Id = accountOwnerId,
                FullName = "Other Withdrawal Customer",
                Email = $"{accountOwnerId:N}@example.com",
                NormalizedEmail = $"{accountOwnerId:N}@EXAMPLE.COM",
                PasswordHash = "test-hash",
                Role = UserRole.Customer
            });
        }

        context.Accounts.Add(new Account
        {
            Id = accountId,
            UserId = accountOwnerId,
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

    private HttpRequestMessage CreateRequest(
        Guid accountId,
        long amount,
        string role,
        string? idempotencyKey = null,
        string? description = null,
        Guid? userId = null,
        bool includeIdempotencyKey = true)
    {
        var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/accounts/{accountId}/withdrawals")
        {
            Content = JsonContent.Create(new WithdrawalRequestDto
            {
                Amount = amount,
                Description = description
            })
        };
        if (includeIdempotencyKey)
        {
            request.Headers.TryAddWithoutValidation(
                "Idempotency-Key",
                idempotencyKey ?? $"withdrawal-{Guid.NewGuid():N}");
        }

        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            CreateToken(userId ?? AuthenticationApiFactory.UserId, role));
        return request;
    }

    private Task<HttpResponseMessage> SendWithdrawalAsync(
        Guid accountId,
        long amount,
        string? idempotencyKey = null,
        string? description = null,
        Guid? userId = null) =>
        _client.SendAsync(CreateRequest(
            accountId,
            amount,
            "Customer",
            idempotencyKey,
            description,
            userId));

    private async Task SeedInProgressRecordAsync(
        Guid accountId,
        long amount,
        string? description,
        string idempotencyKey)
    {
        var canonicalRequest = JsonSerializer.Serialize(new
        {
            Operation = "Withdrawal",
            AccountId = accountId,
            Amount = amount,
            Description = description
        });
        var requestHash = new RequestHashService().ComputeHash(canonicalRequest);

        await using var scope = _factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        context.IdempotencyRecords.Add(new IdempotencyRecord
        {
            Id = Guid.NewGuid(),
            UserId = AuthenticationApiFactory.UserId,
            IdempotencyKey = idempotencyKey,
            RequestHash = requestHash,
            Status = IdempotencyRecordStatus.InProgress,
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(24)
        });
        await context.SaveChangesAsync();
    }

    private async Task AssertAccountBalanceAsync(Guid accountId, long expectedBalance)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Equal(
            expectedBalance,
            (await context.Accounts.SingleAsync(account => account.Id == accountId)).Balance);
    }

    private async Task AssertNoWithdrawalWasProcessedAsync(Guid accountId)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Empty(await context.Transactions
            .Where(transaction => transaction.SourceAccountId == accountId)
            .ToListAsync());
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
