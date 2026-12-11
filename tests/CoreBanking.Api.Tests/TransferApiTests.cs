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
        await EnsureCashLedgerAccountAsync(balance: 500);
        var idempotencyKey = $"transfer-success-{Guid.NewGuid():N}";
        using var request = CreateRequest(
            sourceAccountId,
            destinationAccountId,
            100,
            "Customer",
            idempotencyKey,
            "API transfer");

        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("utf-8", response.Content.Headers.ContentType?.CharSet);
        Assert.Null(response.Headers.Location);
        var result = await response.Content.ReadFromJsonAsync<TransferResponseDto>();
        Assert.NotNull(result);
        Assert.Equal(sourceAccountId, result.SourceAccountId);
        Assert.Equal(destinationAccountId, result.DestinationAccountId);
        Assert.Equal(100L, result.Amount);
        Assert.Equal("INR", result.Currency);
        Assert.Equal(TransactionType.Transfer, result.Type);
        Assert.Equal(TransactionStatus.Completed, result.Status);
        Assert.Equal("API transfer", result.Description);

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
        Assert.Equal(
            500,
            (await context.LedgerAccounts
                .SingleAsync(account => account.Code == "CASH-INR")).Balance);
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
        var (sourceAccountId, destinationAccountId) = await AddAccountsAsync();
        await EnsureCashLedgerAccountAsync(balance: 500);
        const long amount = 100;
        const string description = "same transfer";
        var key = $"transfer-replay-{Guid.NewGuid():N}";

        using var first = await SendTransferAsync(
            sourceAccountId,
            destinationAccountId,
            amount,
            key,
            description);
        var originalBody = await first.Content.ReadAsStringAsync();
        using var replay = await SendTransferAsync(
            sourceAccountId,
            destinationAccountId,
            amount,
            key,
            description);
        var replayBody = await replay.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, replay.StatusCode);
        Assert.Equal(originalBody, replayBody);
        Assert.Equal(first.Content.Headers.ContentType, replay.Content.Headers.ContentType);

        await using var scope = _factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var transactions = await context.Transactions
            .Where(item => item.SourceAccountId == sourceAccountId
                && item.DestinationAccountId == destinationAccountId)
            .ToListAsync();
        Assert.Single(transactions);
        Assert.Equal(
            2,
            await context.LedgerEntries.CountAsync(
                entry => entry.TransactionId == transactions[0].Id));
        Assert.Equal(
            900,
            (await context.Accounts.SingleAsync(
                account => account.Id == sourceAccountId)).Balance);
        Assert.Equal(
            200,
            (await context.Accounts.SingleAsync(
                account => account.Id == destinationAccountId)).Balance);
        Assert.Equal(
            500,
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
        var (sourceAccountId, destinationAccountId) = await AddAccountsAsync();
        var key = $"transfer-different-amount-{Guid.NewGuid():N}";

        using var first = await SendTransferAsync(sourceAccountId, destinationAccountId, 100, key);
        using var second = await SendTransferAsync(sourceAccountId, destinationAccountId, 101, key);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        await AssertBalancesAsync(sourceAccountId, destinationAccountId, 900, 200);
    }

    [Fact]
    public async Task Reusing_key_with_different_destination_returns_conflict()
    {
        var (sourceAccountId, destinationAccountId) = await AddAccountsAsync();
        var otherDestinationAccountId = await AddAccountAsync(
            AuthenticationApiFactory.UserId,
            balance: 50);
        var key = $"transfer-different-destination-{Guid.NewGuid():N}";

        using var first = await SendTransferAsync(sourceAccountId, destinationAccountId, 100, key);
        using var second = await SendTransferAsync(
            sourceAccountId,
            otherDestinationAccountId,
            100,
            key);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        await AssertBalancesAsync(sourceAccountId, destinationAccountId, 900, 200);
        await AssertAccountBalanceAsync(otherDestinationAccountId, 50);
    }

    [Fact]
    public async Task Reusing_key_with_different_description_returns_conflict()
    {
        var (sourceAccountId, destinationAccountId) = await AddAccountsAsync();
        var key = $"transfer-different-description-{Guid.NewGuid():N}";

        using var first = await SendTransferAsync(
            sourceAccountId,
            destinationAccountId,
            100,
            key);
        using var second = await SendTransferAsync(
            sourceAccountId,
            destinationAccountId,
            100,
            key,
            description: "provided");

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        await AssertBalancesAsync(sourceAccountId, destinationAccountId, 900, 200);
    }

    [Fact]
    public async Task Different_users_can_use_same_key_and_transfer_to_other_customers()
    {
        var otherUserId = Guid.NewGuid();
        var (firstSourceId, firstDestinationId) = await AddAccountsAsync(
            sourceOwnerId: AuthenticationApiFactory.UserId,
            destinationOwnerId: otherUserId,
            sourceBalance: 500,
            destinationBalance: 100);
        var (secondSourceId, secondDestinationId) = await AddAccountsAsync(
            sourceOwnerId: otherUserId,
            destinationOwnerId: AuthenticationApiFactory.UserId,
            sourceBalance: 600,
            destinationBalance: 200);
        var key = $"transfer-same-key-different-users-{Guid.NewGuid():N}";

        using var first = await SendTransferAsync(
            firstSourceId,
            firstDestinationId,
            100,
            key,
            userId: AuthenticationApiFactory.UserId);
        using var second = await SendTransferAsync(
            secondSourceId,
            secondDestinationId,
            100,
            key,
            userId: otherUserId);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        await AssertBalancesAsync(firstSourceId, firstDestinationId, 400, 200);
        await AssertBalancesAsync(secondSourceId, secondDestinationId, 500, 300);
        await using var scope = _factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Equal(
            2,
            await context.IdempotencyRecords.CountAsync(record => record.IdempotencyKey == key));
    }

    [Fact]
    public async Task Transfer_without_idempotency_key_returns_bad_request()
    {
        var (sourceAccountId, destinationAccountId) = await AddAccountsAsync();
        using var request = CreateRequest(
            sourceAccountId,
            destinationAccountId,
            100,
            "Customer",
            includeIdempotencyKey: false);

        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertBalancesAsync(sourceAccountId, destinationAccountId, 1_000, 100);
    }

    [Fact]
    public async Task Transfer_with_invalid_idempotency_key_returns_bad_request()
    {
        var (sourceAccountId, destinationAccountId) = await AddAccountsAsync();
        using var response = await SendTransferAsync(
            sourceAccountId,
            destinationAccountId,
            100,
            new string('k', 256));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertBalancesAsync(sourceAccountId, destinationAccountId, 1_000, 100);
    }

    [Fact]
    public async Task Existing_in_progress_key_returns_conflict_without_processing_transfer()
    {
        var (sourceAccountId, destinationAccountId) = await AddAccountsAsync();
        var key = $"transfer-in-progress-{Guid.NewGuid():N}";
        await SeedInProgressRecordAsync(
            sourceAccountId,
            destinationAccountId,
            100,
            null,
            key);

        using var response = await SendTransferAsync(sourceAccountId, destinationAccountId, 100, key);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        await AssertBalancesAsync(sourceAccountId, destinationAccountId, 1_000, 100);
        await AssertNoTransferProcessedAsync(sourceAccountId, destinationAccountId);
    }

    [Fact]
    public async Task Retry_required_claim_returns_service_unavailable_without_processing_transfer()
    {
        var (sourceAccountId, destinationAccountId) = await AddAccountsAsync();
        var key = $"transfer-retry-required-{Guid.NewGuid():N}";
        await SeedInProgressRecordAsync(
            sourceAccountId,
            destinationAccountId,
            100,
            null,
            key);
        _factory.IdempotencyReadInterceptor.ArmNextRead();

        using var response = await SendTransferAsync(sourceAccountId, destinationAccountId, 100, key);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        await AssertBalancesAsync(sourceAccountId, destinationAccountId, 1_000, 100);
        await AssertNoTransferProcessedAsync(sourceAccountId, destinationAccountId);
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

    private async Task<(Guid SourceId, Guid DestinationId)> AddAccountsAsync(
        Guid? sourceOwnerId = null,
        Guid? destinationOwnerId = null,
        long sourceBalance = 1_000,
        long destinationBalance = 100)
    {
        var sourceId = Guid.NewGuid();
        var destinationId = Guid.NewGuid();
        var sourceOwner = sourceOwnerId ?? AuthenticationApiFactory.UserId;
        var destinationOwner = destinationOwnerId ?? AuthenticationApiFactory.UserId;
        await using var scope = _factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await AddUserIfMissingAsync(context, sourceOwner);
        await AddUserIfMissingAsync(context, destinationOwner);
        context.Accounts.AddRange(
            CreateAccount(sourceId, sourceOwner, sourceBalance),
            CreateAccount(destinationId, destinationOwner, destinationBalance));
        await context.SaveChangesAsync();
        return (sourceId, destinationId);
    }

    private async Task<Guid> AddAccountAsync(Guid ownerId, long balance)
    {
        var accountId = Guid.NewGuid();
        await using var scope = _factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await AddUserIfMissingAsync(context, ownerId);
        context.Accounts.Add(CreateAccount(accountId, ownerId, balance));
        await context.SaveChangesAsync();
        return accountId;
    }

    private static async Task AddUserIfMissingAsync(ApplicationDbContext context, Guid userId)
    {
        if (userId == AuthenticationApiFactory.UserId
            || await context.Users.AnyAsync(user => user.Id == userId))
        {
            return;
        }

        context.Users.Add(new User
        {
            Id = userId,
            FullName = "Other Transfer Customer",
            Email = $"{userId:N}@example.com",
            NormalizedEmail = $"{userId:N}@EXAMPLE.COM",
            PasswordHash = "test-hash",
            Role = UserRole.Customer
        });
    }

    private static Account CreateAccount(Guid accountId, Guid ownerId, long balance) => new()
    {
        Id = accountId,
        UserId = ownerId,
        AccountNumber = $"6{Interlocked.Increment(ref _accountSequence):D11}",
        AccountType = AccountType.Checking,
        Currency = "INR",
        Balance = balance,
        Status = AccountStatus.Active
    };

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
        Guid sourceAccountId,
        Guid destinationAccountId,
        long amount,
        string role,
        string? idempotencyKey = null,
        string? description = null,
        Guid? userId = null,
        bool includeIdempotencyKey = true)
    {
        var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/accounts/{sourceAccountId}/transfers")
        {
            Content = JsonContent.Create(new TransferRequestDto
            {
                DestinationAccountId = destinationAccountId,
                Amount = amount,
                Description = description
            })
        };
        if (includeIdempotencyKey)
        {
            request.Headers.TryAddWithoutValidation(
                "Idempotency-Key",
                idempotencyKey ?? $"transfer-{Guid.NewGuid():N}");
        }

        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            CreateToken(userId ?? AuthenticationApiFactory.UserId, role));
        return request;
    }

    private Task<HttpResponseMessage> SendTransferAsync(
        Guid sourceAccountId,
        Guid destinationAccountId,
        long amount,
        string? idempotencyKey = null,
        string? description = null,
        Guid? userId = null) =>
        _client.SendAsync(CreateRequest(
            sourceAccountId,
            destinationAccountId,
            amount,
            "Customer",
            idempotencyKey,
            description,
            userId));

    private async Task SeedInProgressRecordAsync(
        Guid sourceAccountId,
        Guid destinationAccountId,
        long amount,
        string? description,
        string idempotencyKey)
    {
        var canonicalRequest = JsonSerializer.Serialize(new
        {
            Operation = "Transfer",
            SourceAccountId = sourceAccountId,
            DestinationAccountId = (Guid?)destinationAccountId,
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

    private async Task AssertBalancesAsync(
        Guid sourceAccountId,
        Guid destinationAccountId,
        long expectedSourceBalance,
        long expectedDestinationBalance)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Equal(
            expectedSourceBalance,
            (await context.Accounts.SingleAsync(account => account.Id == sourceAccountId)).Balance);
        Assert.Equal(
            expectedDestinationBalance,
            (await context.Accounts.SingleAsync(
                account => account.Id == destinationAccountId)).Balance);
    }

    private async Task AssertAccountBalanceAsync(Guid accountId, long expectedBalance)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Equal(
            expectedBalance,
            (await context.Accounts.SingleAsync(account => account.Id == accountId)).Balance);
    }

    private async Task AssertNoTransferProcessedAsync(
        Guid sourceAccountId,
        Guid destinationAccountId)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Empty(await context.Transactions
            .Where(transaction => transaction.SourceAccountId == sourceAccountId
                && transaction.DestinationAccountId == destinationAccountId)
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
