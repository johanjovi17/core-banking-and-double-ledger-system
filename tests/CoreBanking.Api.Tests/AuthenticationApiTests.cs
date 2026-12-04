using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using CoreBanking.Api.DTOs;
using Microsoft.IdentityModel.Tokens;

namespace CoreBanking.Api.Tests;

public sealed class AuthenticationApiTests : IClassFixture<AuthenticationApiFactory>
{
    private const string ValidEmail = "customer@example.com";
    private const string ValidPassword = "Correct-Horse-123!";
    private readonly HttpClient _client;

    public AuthenticationApiTests(AuthenticationApiFactory factory)
    {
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
