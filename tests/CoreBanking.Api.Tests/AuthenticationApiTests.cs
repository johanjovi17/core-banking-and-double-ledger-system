using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using CoreBanking.Api.Data;
using CoreBanking.Api.DTOs;
using CoreBanking.Api.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Microsoft.AspNetCore.WebUtilities;

namespace CoreBanking.Api.Tests;

public sealed class AuthenticationApiTests : IClassFixture<AuthenticationApiFactory>
{
    private const string ValidEmail = "customer@example.com";
    private const string ValidPassword = "Correct-Horse-123!";
    private const string RefreshCookieName = "refreshToken";
    private readonly AuthenticationApiFactory _factory;
    private readonly HttpClient _client;

    public AuthenticationApiTests(AuthenticationApiFactory factory)
    {
        _factory = factory;
        _client = factory.Client;
    }

    [Fact]
    public async Task Login_token_authenticates_protected_endpoint_with_expected_claims()
    {
        using var response = await _client.PostAsJsonAsync(
            "/api/auth/login",
            new LoginRequestDto { Email = " Customer@Example.com ", Password = ValidPassword });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var login = await response.Content.ReadFromJsonAsync<LoginResponseDto>();
        Assert.NotNull(login);
        Assert.Equal("Bearer", login.TokenType);
        Assert.Equal(900, login.ExpiresIn);

        var refreshToken = GetRefreshToken(response);
        var responseJson = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(RefreshCookieName, responseJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(refreshToken, responseJson, StringComparison.Ordinal);
        var refreshRecord = await FindRefreshTokenAsync(refreshToken);
        Assert.NotNull(refreshRecord);
        Assert.NotEqual(refreshToken, refreshRecord.TokenHash);
        Assert.InRange(
            (refreshRecord.ExpiresAt - DateTimeOffset.UtcNow).TotalDays,
            6.99,
            7);
        Assert.InRange(
            (refreshRecord.FamilyExpiresAt - DateTimeOffset.UtcNow).TotalDays,
            29.99,
            30);

        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(login.AccessToken);
        Assert.Equal(AuthenticationApiFactory.UserId.ToString(), jwt.Subject);
        Assert.Equal(ValidEmail, jwt.Claims.Single(claim => claim.Type == JwtRegisteredClaimNames.Email).Value);
        Assert.Equal("Customer", jwt.Claims.Single(claim => claim.Type == "role").Value);
        Assert.False(string.IsNullOrWhiteSpace(jwt.Id));
        Assert.Equal(AuthenticationApiFactory.Issuer, jwt.Issuer);
        Assert.Contains(AuthenticationApiFactory.Audience, jwt.Audiences);
        Assert.InRange(
            (jwt.ValidTo - DateTime.UtcNow).TotalSeconds,
            890,
            900);

        using var protectedResponse = await SendProtectedRequestAsync(login.AccessToken);
        Assert.Equal(HttpStatusCode.OK, protectedResponse.StatusCode);
        var claims = await protectedResponse.Content.ReadFromJsonAsync<ProtectedClaims>();
        Assert.NotNull(claims);
        Assert.Equal(AuthenticationApiFactory.UserId.ToString(), claims.Subject);
        Assert.Equal(ValidEmail, claims.Email);
        Assert.Equal("Customer", claims.Role);
        Assert.Equal(jwt.Id, claims.Jti);
        Assert.True(claims.IsCustomer);
    }

    [Fact]
    public async Task Login_sets_securely_scoped_http_only_refresh_cookie_without_changing_json_contract()
    {
        using var response = await _client.PostAsJsonAsync(
            "/api/auth/login",
            new LoginRequestDto { Email = ValidEmail, Password = ValidPassword });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var setCookie = Assert.Single(response.Headers.GetValues("Set-Cookie"));
        Assert.Contains("HttpOnly", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("SameSite=Strict", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Path=/api/auth", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Secure", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("accessToken", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.DoesNotContain(RefreshCookieName, await response.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Refresh_rotates_token_and_reuse_revokes_the_family()
    {
        var originalToken = await LoginAndGetRefreshTokenAsync();

        using var refreshResponse = await SendRefreshRequestAsync(originalToken);

        Assert.Equal(HttpStatusCode.OK, refreshResponse.StatusCode);
        var refreshed = await refreshResponse.Content.ReadFromJsonAsync<LoginResponseDto>();
        Assert.NotNull(refreshed);
        Assert.Equal(900, refreshed.ExpiresIn);
        var replacementToken = GetRefreshToken(refreshResponse);
        Assert.NotEqual(originalToken, replacementToken);
        Assert.NotNull(await FindRefreshTokenAsync(replacementToken));

        using var replayResponse = await SendRefreshRequestAsync(originalToken);
        Assert.Equal(HttpStatusCode.Unauthorized, replayResponse.StatusCode);

        using var familyTokenResponse = await SendRefreshRequestAsync(replacementToken);
        Assert.Equal(HttpStatusCode.Unauthorized, familyTokenResponse.StatusCode);
    }

    [Fact]
    public async Task Refresh_rejects_unknown_refresh_token()
    {
        using var response = await SendRefreshRequestAsync(NewRawToken());

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Refresh_rejects_expired_refresh_token()
    {
        var rawToken = await CreateRefreshTokenAsync(
            DateTimeOffset.UtcNow.AddMinutes(-1),
            DateTimeOffset.UtcNow.AddDays(10));

        using var response = await SendRefreshRequestAsync(rawToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Refresh_rejects_expired_token_family()
    {
        var rawToken = await CreateRefreshTokenAsync(
            DateTimeOffset.UtcNow.AddDays(1),
            DateTimeOffset.UtcNow.AddMinutes(-1));

        using var response = await SendRefreshRequestAsync(rawToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Refresh_caps_replacement_expiry_at_family_expiry()
    {
        var familyExpiresAt = DateTimeOffset.UtcNow.AddDays(1);
        var rawToken = await CreateRefreshTokenAsync(
            DateTimeOffset.UtcNow.AddDays(2),
            familyExpiresAt);

        using var response = await SendRefreshRequestAsync(rawToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var replacement = await FindRefreshTokenAsync(GetRefreshToken(response));
        Assert.NotNull(replacement);
        Assert.Equal(familyExpiresAt, replacement.FamilyExpiresAt);
        Assert.Equal(familyExpiresAt, replacement.ExpiresAt);
    }

    [Fact]
    public async Task Logout_revokes_token_clears_cookie_and_is_safe_to_repeat()
    {
        var rawToken = await LoginAndGetRefreshTokenAsync();

        using var logout = await SendLogoutRequestAsync(rawToken);

        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        var setCookie = Assert.Single(logout.Headers.GetValues("Set-Cookie"));
        Assert.Contains($"{RefreshCookieName}=", setCookie, StringComparison.Ordinal);
        Assert.Contains("Path=/api/auth", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("expires=", setCookie, StringComparison.OrdinalIgnoreCase);
        var record = await FindRefreshTokenAsync(rawToken);
        Assert.NotNull(record?.RevokedAt);

        using var repeatedLogout = await SendLogoutRequestAsync(rawToken);
        Assert.Equal(HttpStatusCode.NoContent, repeatedLogout.StatusCode);
    }

    [Fact]
    public async Task Concurrent_refresh_requests_cannot_both_rotate_the_same_token()
    {
        var rawToken = await LoginAndGetRefreshTokenAsync();

        _factory.RefreshClaimBarrier.Arm(2);
        HttpResponseMessage[]? responses = null;
        try
        {
            responses = await Task.WhenAll(
                SendRefreshRequestAsync(rawToken),
                SendRefreshRequestAsync(rawToken));

            Assert.Equal(1, responses.Count(response => response.StatusCode == HttpStatusCode.OK));
            Assert.Equal(
                HttpStatusCode.Unauthorized,
                responses.Single(response => response.StatusCode != HttpStatusCode.OK).StatusCode);

            var originalRecord = await FindRefreshTokenAsync(rawToken);
            Assert.NotNull(originalRecord?.RevokedAt);
            await using var scope = _factory.Services.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.Equal(
                1,
                await context.RefreshTokens.CountAsync(token =>
                    token.FamilyId == originalRecord.FamilyId && token.RevokedAt == null));
        }
        finally
        {
            _factory.RefreshClaimBarrier.Disarm();
            if (responses is not null)
            {
                foreach (var response in responses)
                {
                    response.Dispose();
                }
            }
        }
    }

    [Fact]
    public async Task Invalid_password_and_unknown_email_return_identical_unauthorized_responses()
    {
        using var wrongPassword = await _client.PostAsJsonAsync(
            "/api/auth/login",
            new LoginRequestDto { Email = ValidEmail, Password = "Wrong-password-123!" });
        using var unknownEmail = await _client.PostAsJsonAsync(
            "/api/auth/login",
            new LoginRequestDto { Email = "unknown@example.com", Password = ValidPassword });

        Assert.Equal(HttpStatusCode.Unauthorized, wrongPassword.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, unknownEmail.StatusCode);
        Assert.Equal(
            await wrongPassword.Content.ReadAsStringAsync(),
            await unknownEmail.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Login_requires_email_and_password()
    {
        using var missingEmail = await _client.PostAsJsonAsync(
            "/api/auth/login",
            new { password = ValidPassword });
        using var missingPassword = await _client.PostAsJsonAsync(
            "/api/auth/login",
            new { email = ValidEmail });

        Assert.Equal(HttpStatusCode.BadRequest, missingEmail.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, missingPassword.StatusCode);
    }

    [Fact]
    public async Task Protected_endpoint_rejects_missing_token()
    {
        using var response = await _client.GetAsync("/test/protected");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("signature")]
    [InlineData("issuer")]
    [InlineData("audience")]
    public async Task Protected_endpoint_rejects_invalid_tokens(string failure)
    {
        var key = failure == "signature"
            ? System.Security.Cryptography.SHA256.HashData(
                Encoding.UTF8.GetBytes("a different invalid signing key"))
            : AuthenticationApiFactory.SigningKey;
        var issuer = failure == "issuer" ? "WrongIssuer" : AuthenticationApiFactory.Issuer;
        var audience = failure == "audience" ? "WrongAudience" : AuthenticationApiFactory.Audience;
        var expiresAt = failure == "expired"
            ? DateTime.UtcNow.AddMinutes(-2)
            : DateTime.UtcNow.AddMinutes(15);
        var token = CreateToken(key, issuer, audience, expiresAt);

        using var response = await SendProtectedRequestAsync(token);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private async Task<HttpResponseMessage> SendProtectedRequestAsync(string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/test/protected");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await _client.SendAsync(request);
    }

    private async Task<string> LoginAndGetRefreshTokenAsync()
    {
        using var response = await _client.PostAsJsonAsync(
            "/api/auth/login",
            new LoginRequestDto { Email = ValidEmail, Password = ValidPassword });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return GetRefreshToken(response);
    }

    private async Task<HttpResponseMessage> SendRefreshRequestAsync(string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/refresh");
        request.Headers.TryAddWithoutValidation("Cookie", $"{RefreshCookieName}={token}");
        return await _client.SendAsync(request);
    }

    private async Task<HttpResponseMessage> SendLogoutRequestAsync(string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/logout");
        request.Headers.TryAddWithoutValidation("Cookie", $"{RefreshCookieName}={token}");
        return await _client.SendAsync(request);
    }

    private async Task<string> CreateRefreshTokenAsync(
        DateTimeOffset expiresAt,
        DateTimeOffset familyExpiresAt)
    {
        var rawToken = NewRawToken();
        await using var scope = _factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        context.RefreshTokens.Add(new RefreshToken
        {
            Id = Guid.NewGuid(),
            UserId = AuthenticationApiFactory.UserId,
            TokenHash = HashToken(rawToken),
            FamilyId = Guid.NewGuid(),
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = expiresAt,
            FamilyExpiresAt = familyExpiresAt
        });
        await context.SaveChangesAsync();
        return rawToken;
    }

    private async Task<RefreshToken?> FindRefreshTokenAsync(string rawToken)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return await context.RefreshTokens
            .AsNoTracking()
            .SingleOrDefaultAsync(token => token.TokenHash == HashToken(rawToken));
    }

    private static string GetRefreshToken(HttpResponseMessage response)
    {
        var cookie = Assert.Single(response.Headers.GetValues("Set-Cookie"));
        return cookie
            .Split(';', 2)[0]
            .Split('=', 2)[1];
    }

    private static string NewRawToken() =>
        WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    private static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static string CreateToken(
        byte[] key,
        string issuer,
        string audience,
        DateTime expiresAt)
    {
        var token = new JwtSecurityToken(
            issuer: issuer,
            audience: audience,
            claims:
            [
                new Claim(JwtRegisteredClaimNames.Sub, AuthenticationApiFactory.UserId.ToString()),
                new Claim(JwtRegisteredClaimNames.Email, ValidEmail),
                new Claim("role", "Customer"),
                new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString())
            ],
            notBefore: expiresAt.AddMinutes(-1),
            expires: expiresAt,
            signingCredentials: new SigningCredentials(
                new SymmetricSecurityKey(key),
                SecurityAlgorithms.HmacSha256));

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private sealed record ProtectedClaims(
        string? Subject,
        string? Email,
        string? Role,
        string? Jti,
        bool IsCustomer);
}
