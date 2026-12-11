using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using CoreBanking.Api.Data;
using CoreBanking.Api.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

namespace CoreBanking.Api.Tests;

public sealed class AdminAuthorizationSecurityApiTests : IClassFixture<AuthenticationApiFactory>
{
    private static long _accountNumber = 495000000000;

    private readonly AuthenticationApiFactory _factory;
    private readonly HttpClient _client;

    public AdminAuthorizationSecurityApiTests(AuthenticationApiFactory factory)
    {
        _factory = factory;
        _client = factory.Client;
    }

    [Fact]
    public async Task Admin_endpoint_role_matrix_is_consistent_for_all_routes()
    {
        var data = await SeedSecurityDataAsync();

        foreach (var endpoint in GetAdminEndpoints(data))
        {
            using var anonymousResponse = await SendAsync(endpoint.Method, endpoint.Path);
            Assert.Equal(HttpStatusCode.Unauthorized, anonymousResponse.StatusCode);
            AssertNoSensitiveOrInternalDetails(
                await anonymousResponse.Content.ReadAsStringAsync());

            using var customerResponse = await SendAsync(endpoint.Method, endpoint.Path, "Customer");
            Assert.Equal(HttpStatusCode.Forbidden, customerResponse.StatusCode);
            AssertNoSensitiveOrInternalDetails(
                await customerResponse.Content.ReadAsStringAsync());

            using var adminResponse = await SendAsync(endpoint.Method, endpoint.Path, "Admin");
            Assert.True(
                adminResponse.StatusCode == HttpStatusCode.OK,
                $"{endpoint.Method} {endpoint.Path} returned " +
                $"{(int)adminResponse.StatusCode}: {await adminResponse.Content.ReadAsStringAsync()}");
            AssertNoSensitiveOrInternalDetails(
                await adminResponse.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task Unauthorized_admin_route_attempts_do_not_change_persisted_state()
    {
        var data = await SeedSecurityDataAsync();
        var before = await CaptureDatabaseStateAsync();

        foreach (var endpoint in GetAdminEndpoints(data))
        {
            using var anonymousResponse = await SendAsync(endpoint.Method, endpoint.Path);
            Assert.Equal(HttpStatusCode.Unauthorized, anonymousResponse.StatusCode);

            using var customerResponse = await SendAsync(endpoint.Method, endpoint.Path, "Customer");
            Assert.Equal(HttpStatusCode.Forbidden, customerResponse.StatusCode);
        }

        var after = await CaptureDatabaseStateAsync();
        AssertDatabaseStateEqual(before, after);
    }

    [Fact]
    public async Task Admin_read_only_endpoints_do_not_modify_persisted_state()
    {
        var data = await SeedSecurityDataAsync();
        var before = await CaptureDatabaseStateAsync();
        var readEndpoints = GetAdminEndpoints(data)
            .Where(endpoint => endpoint.Method == HttpMethod.Get)
            .ToArray();

        foreach (var endpoint in readEndpoints)
        {
            using var response = await SendAsync(endpoint.Method, endpoint.Path, "Admin");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            AssertNoSensitiveOrInternalDetails(await response.Content.ReadAsStringAsync());
        }

        var after = await CaptureDatabaseStateAsync();
        AssertDatabaseStateEqual(before, after);
    }

    [Fact]
    public async Task Admin_role_cannot_access_customer_only_read_endpoints()
    {
        var data = await SeedSecurityDataAsync();
        var customerOnlyPaths = new[]
        {
            "/api/accounts",
            $"/api/accounts/{data.AccountId}",
            "/api/transactions",
            $"/api/transactions/{data.TransactionId}"
        };

        foreach (var path in customerOnlyPaths)
        {
            using var response = await SendAsync(HttpMethod.Get, path, "Admin");
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }
    }

    [Fact]
    public async Task Error_responses_do_not_disclose_internal_exception_or_configuration_details()
    {
        await SeedSecurityDataAsync();
        using var paginationError = await SendAsync(
            HttpMethod.Get,
            "/api/admin/accounts?page=0",
            "Admin");
        using var missingTransaction = await SendAsync(
            HttpMethod.Get,
            $"/api/admin/transactions/{Guid.NewGuid()}",
            "Admin");
        using var missingCustomer = await SendAsync(
            HttpMethod.Get,
            $"/api/admin/customers/{Guid.NewGuid()}",
            "Admin");

        Assert.Equal(HttpStatusCode.BadRequest, paginationError.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, missingTransaction.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, missingCustomer.StatusCode);

        AssertNoSensitiveOrInternalDetails(
            await paginationError.Content.ReadAsStringAsync());
        AssertNoSensitiveOrInternalDetails(
            await missingTransaction.Content.ReadAsStringAsync());
        AssertNoSensitiveOrInternalDetails(
            await missingCustomer.Content.ReadAsStringAsync());
    }

    private async Task<SecurityData> SeedSecurityDataAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var account = new Account
        {
            Id = Guid.NewGuid(),
            UserId = AuthenticationApiFactory.UserId,
            AccountNumber = Interlocked.Increment(ref _accountNumber).ToString("D12"),
            AccountType = AccountType.Checking,
            Currency = "INR",
            Balance = 8_765,
            Status = AccountStatus.Active,
            Version = 3,
            CreatedAt = DateTimeOffset.UtcNow
        };
        var transaction = new Transaction
        {
            Id = Guid.NewGuid(),
            DestinationAccountId = account.Id,
            Amount = 321,
            Type = TransactionType.Deposit,
            Status = TransactionStatus.Completed,
            Description = "Authorization security fixture",
            CreatedAt = DateTimeOffset.UtcNow
        };
        var ledgerEntry = new LedgerEntry
        {
            Id = Guid.NewGuid(),
            TransactionId = transaction.Id,
            AccountId = account.Id,
            EntryType = LedgerEntryType.Credit,
            Amount = transaction.Amount,
            BalanceAfter = account.Balance,
            CreatedAt = DateTimeOffset.UtcNow
        };
        var idempotencyRecord = new IdempotencyRecord
        {
            Id = Guid.NewGuid(),
            UserId = AuthenticationApiFactory.UserId,
            IdempotencyKey = $"security-{Guid.NewGuid():N}",
            RequestHash = new string('a', 64),
            Status = IdempotencyRecordStatus.InProgress,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(1)
        };

        context.Accounts.Add(account);
        context.Transactions.Add(transaction);
        context.LedgerEntries.Add(ledgerEntry);
        context.IdempotencyRecords.Add(idempotencyRecord);
        await context.SaveChangesAsync();

        return new SecurityData(account.Id, transaction.Id);
    }

    private async Task<DatabaseState> CaptureDatabaseStateAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var accounts = await context.Accounts
            .AsNoTracking()
            .OrderBy(account => account.Id)
            .Select(account => new AccountState(
                account.Id,
                account.UserId,
                account.AccountNumber,
                account.AccountType,
                account.Currency,
                account.Status,
                account.Balance,
                account.Version,
                account.CreatedAt))
            .ToArrayAsync();
        var transactions = await context.Transactions
            .AsNoTracking()
            .OrderBy(transaction => transaction.Id)
            .Select(transaction => new TransactionState(
                transaction.Id,
                transaction.OriginalTransactionId,
                transaction.SourceAccountId,
                transaction.DestinationAccountId,
                transaction.Amount,
                transaction.Type,
                transaction.Status,
                transaction.Description,
                transaction.CreatedAt))
            .ToArrayAsync();
        var ledgerEntries = await context.LedgerEntries
            .AsNoTracking()
            .OrderBy(entry => entry.Id)
            .Select(entry => new LedgerEntryState(
                entry.Id,
                entry.TransactionId,
                entry.AccountId,
                entry.LedgerAccountId,
                entry.EntryType,
                entry.Amount,
                entry.BalanceAfter,
                entry.CreatedAt,
                entry.IsPostingAnchor))
            .ToArrayAsync();
        var idempotencyRecords = await context.IdempotencyRecords
            .AsNoTracking()
            .OrderBy(record => record.Id)
            .Select(record => new IdempotencyRecordState(
                record.Id,
                record.UserId,
                record.IdempotencyKey,
                record.RequestHash,
                record.Status,
                record.ResponseStatusCode,
                record.ResponseBody,
                record.CreatedAt,
                record.ExpiresAt))
            .ToArrayAsync();

        return new DatabaseState(accounts, transactions, ledgerEntries, idempotencyRecords);
    }

    private IEnumerable<AdminEndpoint> GetAdminEndpoints(SecurityData data) =>
    [
        new(HttpMethod.Get, "/api/admin/accounts?userId=8010c19e-5fae-48d0-a054-214022875ec1"),
        new(HttpMethod.Get, "/api/admin/accounts/summary?userId=8010c19e-5fae-48d0-a054-214022875ec1"),
        new(HttpMethod.Post, $"/api/admin/accounts/{data.AccountId}/freeze"),
        new(HttpMethod.Post, $"/api/admin/accounts/{data.AccountId}/unfreeze"),
        new(HttpMethod.Get, "/api/admin/customers?customerId=8010c19e-5fae-48d0-a054-214022875ec1"),
        new(HttpMethod.Get, $"/api/admin/customers/{AuthenticationApiFactory.UserId}"),
        new(HttpMethod.Get, "/api/admin/transactions?customerId=8010c19e-5fae-48d0-a054-214022875ec1"),
        new(HttpMethod.Get, $"/api/admin/transactions/{data.TransactionId}?userId=8010c19e-5fae-48d0-a054-214022875ec1")
    ];

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string path,
        string? role = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (role is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue(
                "Bearer",
                CreateToken(AuthenticationApiFactory.UserId, role));
        }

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

    private static void AssertNoSensitiveOrInternalDetails(string response)
    {
        Assert.DoesNotContain("PasswordHash", response, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("RefreshToken", response, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("StackTrace", response, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Exception", response, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ConnectionStrings", response, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DefaultConnection", response, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Correct-Horse-123!", response, StringComparison.Ordinal);
        Assert.DoesNotContain("test-only JWT signing key", response, StringComparison.Ordinal);
    }

    private static void AssertDatabaseStateEqual(DatabaseState expected, DatabaseState actual)
    {
        Assert.Equal(expected.Accounts, actual.Accounts);
        Assert.Equal(expected.Transactions, actual.Transactions);
        Assert.Equal(expected.LedgerEntries, actual.LedgerEntries);
        Assert.Equal(expected.IdempotencyRecords, actual.IdempotencyRecords);
    }

    private sealed record SecurityData(Guid AccountId, Guid TransactionId);

    private sealed record AdminEndpoint(HttpMethod Method, string Path);

    private sealed record DatabaseState(
        AccountState[] Accounts,
        TransactionState[] Transactions,
        LedgerEntryState[] LedgerEntries,
        IdempotencyRecordState[] IdempotencyRecords);

    private sealed record AccountState(
        Guid Id,
        Guid UserId,
        string AccountNumber,
        AccountType AccountType,
        string Currency,
        AccountStatus Status,
        long Balance,
        long Version,
        DateTimeOffset CreatedAt);

    private sealed record TransactionState(
        Guid Id,
        Guid? OriginalTransactionId,
        Guid? SourceAccountId,
        Guid? DestinationAccountId,
        long Amount,
        TransactionType Type,
        TransactionStatus Status,
        string? Description,
        DateTimeOffset CreatedAt);

    private sealed record LedgerEntryState(
        Guid Id,
        Guid TransactionId,
        Guid? AccountId,
        Guid? LedgerAccountId,
        LedgerEntryType EntryType,
        long Amount,
        long BalanceAfter,
        DateTimeOffset CreatedAt,
        bool IsPostingAnchor);

    private sealed record IdempotencyRecordState(
        Guid Id,
        Guid UserId,
        string IdempotencyKey,
        string RequestHash,
        IdempotencyRecordStatus Status,
        int? ResponseStatusCode,
        string? ResponseBody,
        DateTimeOffset CreatedAt,
        DateTimeOffset ExpiresAt);
}
