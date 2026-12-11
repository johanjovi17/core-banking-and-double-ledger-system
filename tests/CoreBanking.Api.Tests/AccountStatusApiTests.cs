using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using CoreBanking.Api.Controllers;
using CoreBanking.Api.Data;
using CoreBanking.Api.DTOs;
using CoreBanking.Api.Models;
using CoreBanking.Api.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

namespace CoreBanking.Api.Tests;

public sealed class AccountStatusApiTests : IClassFixture<AuthenticationApiFactory>
{
    private readonly AuthenticationApiFactory _factory;
    private readonly HttpClient _client;

    public AccountStatusApiTests(AuthenticationApiFactory factory)
    {
        _factory = factory;
        _client = factory.Client;
    }

    [Fact]
    public async Task Admin_can_freeze_active_account_without_changing_balance_and_advances_version()
    {
        var account = await SeedAccountAsync(AccountStatus.Active, 8_765_432_100L);

        using var response = await PostAsAdminAsync($"/api/admin/accounts/{account.Id}/freeze");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<AccountResponseDto>();
        Assert.NotNull(result);
        Assert.Equal(AccountStatus.Frozen, result.Status);
        Assert.Equal(account.Balance, result.Balance);
        var stored = await FindAccountAsync(account.Id);
        Assert.NotNull(stored);
        Assert.Equal(AccountStatus.Frozen, stored.Status);
        Assert.Equal(account.Version + 1, stored.Version);
        Assert.Equal(account.Balance, stored.Balance);
    }

    [Fact]
    public async Task Admin_can_unfreeze_frozen_account_without_changing_balance_and_advances_version()
    {
        var account = await SeedAccountAsync(AccountStatus.Frozen, 4_321_000_987L);

        using var response = await PostAsAdminAsync($"/api/admin/accounts/{account.Id}/unfreeze");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<AccountResponseDto>();
        Assert.NotNull(result);
        Assert.Equal(AccountStatus.Active, result.Status);
        Assert.Equal(account.Balance, result.Balance);
        var stored = await FindAccountAsync(account.Id);
        Assert.NotNull(stored);
        Assert.Equal(AccountStatus.Active, stored.Status);
        Assert.Equal(account.Version + 1, stored.Version);
        Assert.Equal(account.Balance, stored.Balance);
    }

    [Fact]
    public async Task Freezing_already_frozen_account_is_idempotent()
    {
        var account = await SeedAccountAsync(AccountStatus.Frozen);

        using var response = await PostAsAdminAsync($"/api/admin/accounts/{account.Id}/freeze");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<AccountResponseDto>();
        Assert.NotNull(result);
        Assert.Equal(AccountStatus.Frozen, result.Status);
        var stored = await FindAccountAsync(account.Id);
        Assert.NotNull(stored);
        Assert.Equal(account.Version, stored.Version);
    }

    [Fact]
    public async Task Unfreezing_already_active_account_is_idempotent()
    {
        var account = await SeedAccountAsync(AccountStatus.Active);

        using var response = await PostAsAdminAsync($"/api/admin/accounts/{account.Id}/unfreeze");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<AccountResponseDto>();
        Assert.NotNull(result);
        Assert.Equal(AccountStatus.Active, result.Status);
        var stored = await FindAccountAsync(account.Id);
        Assert.NotNull(stored);
        Assert.Equal(account.Version, stored.Version);
    }

    [Theory]
    [InlineData("freeze")]
    [InlineData("unfreeze")]
    public async Task Customer_cannot_change_account_status(string action)
    {
        var account = await SeedAccountAsync(AccountStatus.Active);

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/admin/accounts/{account.Id}/{action}");
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            CreateToken(AuthenticationApiFactory.UserId, "Customer"));
        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var stored = await FindAccountAsync(account.Id);
        Assert.NotNull(stored);
        Assert.Equal(AccountStatus.Active, stored.Status);
    }

    [Theory]
    [InlineData("freeze")]
    [InlineData("unfreeze")]
    public async Task Unauthenticated_status_change_requests_are_rejected(string action)
    {
        var accountId = Guid.NewGuid();

        using var response = await _client.PostAsync(
            $"/api/admin/accounts/{accountId}/{action}",
            content: null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("freeze")]
    [InlineData("unfreeze")]
    public async Task Missing_admin_role_is_forbidden(string action)
    {
        var accountId = Guid.NewGuid();
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/admin/accounts/{accountId}/{action}");
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            CreateToken(AuthenticationApiFactory.UserId, "Customer"));

        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Theory]
    [InlineData("freeze")]
    [InlineData("unfreeze")]
    public async Task Admin_gets_not_found_for_missing_account(string action)
    {
        using var response = await PostAsAdminAsync(
            $"/api/admin/accounts/{Guid.NewGuid()}/{action}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Customer_retrieval_reflects_updated_status()
    {
        var account = await SeedAccountAsync(AccountStatus.Active);

        using var freezeResponse = await PostAsAdminAsync(
            $"/api/admin/accounts/{account.Id}/freeze");
        Assert.Equal(HttpStatusCode.OK, freezeResponse.StatusCode);

        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/api/accounts/{account.Id}");
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            CreateToken(AuthenticationApiFactory.UserId, "Customer"));
        using var retrievalResponse = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, retrievalResponse.StatusCode);
        var result = await retrievalResponse.Content.ReadFromJsonAsync<AccountResponseDto>();
        Assert.NotNull(result);
        Assert.Equal(AccountStatus.Frozen, result.Status);
    }

    [Fact]
    public async Task Stale_concurrent_status_update_returns_conflict_without_overwriting_latest_state()
    {
        var account = await SeedAccountAsync(AccountStatus.Active);
        await using var staleScope = _factory.Services.CreateAsyncScope();
        var staleContext = staleScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await staleContext.Accounts.SingleAsync(
            candidate => candidate.Id == account.Id);

        await using (var concurrentScope = _factory.Services.CreateAsyncScope())
        {
            var concurrentContext = concurrentScope.ServiceProvider
                .GetRequiredService<ApplicationDbContext>();
            var currentEntity = await concurrentContext.Accounts.SingleAsync(
                candidate => candidate.Id == account.Id);
            currentEntity.Status = AccountStatus.Frozen;
            currentEntity.Version++;
            await concurrentContext.SaveChangesAsync();
        }

        var statusService = staleScope.ServiceProvider
            .GetRequiredService<AccountStatusService>();
        var retrievalService = staleScope.ServiceProvider
            .GetRequiredService<AccountRetrievalService>();
        var controller = new AdminAccountsController(statusService, retrievalService);
        var result = await controller.Freeze(account.Id, CancellationToken.None);
        var conflict = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(StatusCodes.Status409Conflict, conflict.StatusCode);

        var stored = await FindAccountAsync(account.Id);
        Assert.NotNull(stored);
        Assert.Equal(AccountStatus.Frozen, stored.Status);
        Assert.Equal(account.Version + 1, stored.Version);
    }

    private async Task<Account> SeedAccountAsync(
        AccountStatus status,
        long balance = 12_345_678L)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await context.Accounts.ExecuteDeleteAsync();

        var account = new Account
        {
            Id = Guid.NewGuid(),
            UserId = AuthenticationApiFactory.UserId,
            AccountNumber = "340000000001",
            AccountType = AccountType.Checking,
            Currency = "INR",
            Balance = balance,
            Status = status,
            Version = 6,
            CreatedAt = DateTimeOffset.UtcNow
        };
        context.Accounts.Add(account);
        await context.SaveChangesAsync();
        return account;
    }

    private async Task<Account?> FindAccountAsync(Guid accountId)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return await context.Accounts
            .AsNoTracking()
            .SingleOrDefaultAsync(account => account.Id == accountId);
    }

    private async Task<HttpResponseMessage> PostAsAdminAsync(string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            CreateToken(AuthenticationApiFactory.UserId, "Admin"));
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
}
