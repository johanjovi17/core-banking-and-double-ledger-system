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
using CoreBanking.Api.Services;
using Microsoft.AspNetCore.Http;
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
        request.Headers.TryAddWithoutValidation(
            "Idempotency-Key",
            $"customer-identity-{Guid.NewGuid():N}");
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
    public async Task Repeating_same_key_and_request_replays_exact_response_without_reposting()
    {
        var accountId = await AddAccountAsync(AuthenticationApiFactory.UserId);
        await EnsureCashLedgerAccountAsync();
        const long amount = 400;
        const string description = "same deposit";
        var idempotencyKey = $"deposit-replay-{Guid.NewGuid():N}";
        long cashBalanceBefore;
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            cashBalanceBefore = (await context.LedgerAccounts
                .SingleAsync(account => account.Code == "CASH-INR")).Balance;
        }

        using var firstRequest = CreateRequest(
            accountId,
            amount,
            "Customer",
            idempotencyKey,
            description);
        using var firstResponse = await _client.SendAsync(firstRequest);
        var originalBody = await firstResponse.Content.ReadAsStringAsync();

        using var replayRequest = CreateRequest(
            accountId,
            amount,
            "Customer",
            idempotencyKey,
            description);
        using var replayResponse = await _client.SendAsync(replayRequest);
        var replayBody = await replayResponse.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.Created, firstResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Created, replayResponse.StatusCode);
        Assert.Equal(originalBody, replayBody);

        await using var verifyScope = _factory.Services.CreateAsyncScope();
        var verifyContext = verifyScope.ServiceProvider
            .GetRequiredService<ApplicationDbContext>();
        var transaction = await verifyContext.Transactions
            .SingleAsync(candidate => candidate.DestinationAccountId == accountId);
        Assert.Equal(
            2,
            await verifyContext.LedgerEntries.CountAsync(
                entry => entry.TransactionId == transaction.Id));
        Assert.Equal(
            amount,
            (await verifyContext.Accounts.SingleAsync(account => account.Id == accountId)).Balance);
        Assert.Equal(
            cashBalanceBefore + amount,
            (await verifyContext.LedgerAccounts
                .SingleAsync(account => account.Code == "CASH-INR")).Balance);
        var idempotencyRecord = await verifyContext.IdempotencyRecords
            .SingleAsync(record => record.IdempotencyKey == idempotencyKey);
        Assert.Equal(IdempotencyRecordStatus.Completed, idempotencyRecord.Status);
        Assert.Equal(StatusCodes.Status201Created, idempotencyRecord.ResponseStatusCode);
        Assert.Equal(originalBody, idempotencyRecord.ResponseBody);
    }

    [Fact]
    public async Task Reusing_key_with_different_amount_returns_conflict()
    {
        var accountId = await AddAccountAsync(AuthenticationApiFactory.UserId);
        await EnsureCashLedgerAccountAsync();
        var key = $"different-amount-{Guid.NewGuid():N}";

        using var first = await SendDepositAsync(accountId, 100, key);
        using var second = await SendDepositAsync(accountId, 101, key);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
    }

    [Fact]
    public async Task Reusing_key_with_different_account_returns_conflict()
    {
        var sourceAccountId = await AddAccountAsync(AuthenticationApiFactory.UserId);
        var otherAccountId = await AddAccountAsync(AuthenticationApiFactory.UserId);
        await EnsureCashLedgerAccountAsync();
        var key = $"different-account-{Guid.NewGuid():N}";

        using var first = await SendDepositAsync(sourceAccountId, 100, key);
        using var second = await SendDepositAsync(otherAccountId, 100, key);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
    }

    [Fact]
    public async Task Reusing_key_with_different_description_returns_conflict()
    {
        var accountId = await AddAccountAsync(AuthenticationApiFactory.UserId);
        await EnsureCashLedgerAccountAsync();
        var key = $"different-description-{Guid.NewGuid():N}";

        using var first = await SendDepositAsync(accountId, 100, key, description: null);
        using var second = await SendDepositAsync(accountId, 100, key, description: "provided");

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
    }

    [Fact]
    public async Task Different_users_can_use_the_same_idempotency_key()
    {
        var otherUserId = Guid.NewGuid();
        var firstAccountId = await AddAccountAsync(AuthenticationApiFactory.UserId);
        var otherAccountId = await AddAccountAsync(otherUserId);
        await EnsureCashLedgerAccountAsync();
        var key = $"same-key-different-users-{Guid.NewGuid():N}";

        using var first = await SendDepositAsync(
            firstAccountId,
            100,
            key,
            userId: AuthenticationApiFactory.UserId);
        using var second = await SendDepositAsync(
            otherAccountId,
            100,
            key,
            userId: otherUserId);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
    }

    [Fact]
    public async Task Deposit_without_idempotency_key_returns_bad_request()
    {
        var accountId = await AddAccountAsync(AuthenticationApiFactory.UserId);
        await EnsureCashLedgerAccountAsync();
        using var request = CreateRequest(
            accountId,
            100,
            "Customer",
            includeIdempotencyKey: false);

        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Deposit_with_invalid_idempotency_key_returns_bad_request()
    {
        var accountId = await AddAccountAsync(AuthenticationApiFactory.UserId);
        await EnsureCashLedgerAccountAsync();
        using var response = await SendDepositAsync(
            accountId,
            100,
            new string('k', 256));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Existing_in_progress_key_returns_conflict_without_processing_deposit()
    {
        var accountId = await AddAccountAsync(AuthenticationApiFactory.UserId);
        await EnsureCashLedgerAccountAsync();
        var key = $"in-progress-{Guid.NewGuid():N}";
        await SeedInProgressRecordAsync(accountId, 100, null, key);

        using var response = await SendDepositAsync(accountId, 100, key);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        await AssertNoDepositWasProcessedAsync(accountId);
    }

    [Fact]
    public async Task Retry_required_claim_returns_service_unavailable_without_processing_deposit()
    {
        var accountId = await AddAccountAsync(AuthenticationApiFactory.UserId);
        await EnsureCashLedgerAccountAsync();
        var key = $"retry-required-{Guid.NewGuid():N}";
        await SeedInProgressRecordAsync(accountId, 100, null, key);
        _factory.IdempotencyReadInterceptor.ArmNextRead();

        using var response = await SendDepositAsync(accountId, 100, key);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        await AssertNoDepositWasProcessedAsync(accountId);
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
            $"/api/accounts/{accountId}/deposits")
        {
            Content = JsonContent.Create(new DepositRequestDto
            {
                Amount = amount,
                Description = description
            })
        };
        if (includeIdempotencyKey)
        {
            request.Headers.TryAddWithoutValidation(
                "Idempotency-Key",
                idempotencyKey ?? $"deposit-{Guid.NewGuid():N}");
        }

        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            CreateToken(userId ?? AuthenticationApiFactory.UserId, role));
        return request;
    }

    private Task<HttpResponseMessage> SendDepositAsync(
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
            Operation = "Deposit",
            AccountId = accountId,
            Amount = amount,
            Description = description
        });
        var requestHash = new RequestHashService().ComputeHash(canonicalRequest);

        await using var scope = _factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var coordinator = scope.ServiceProvider.GetRequiredService<IdempotencyCoordinator>();
        await using var transaction = await context.Database.BeginTransactionAsync();
        var claim = await coordinator.ClaimAsync(
            AuthenticationApiFactory.UserId,
            idempotencyKey,
            requestHash);
        Assert.Equal(IdempotencyClaimOutcome.Acquired, claim.Outcome);
        await transaction.CommitAsync();
    }

    private async Task AssertNoDepositWasProcessedAsync(Guid accountId)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Empty(await context.Transactions
            .Where(transaction => transaction.DestinationAccountId == accountId)
            .ToListAsync());
        Assert.Equal(0, (await context.Accounts
            .SingleAsync(account => account.Id == accountId)).Balance);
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
