using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using CoreBanking.Api.Data;
using CoreBanking.Api.DTOs;
using CoreBanking.Api.Models;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

namespace CoreBanking.Api.Services;

public class AuthenticationService
{
    private const int AccessTokenLifetimeSeconds = 900;

    private readonly ApplicationDbContext _context;
    private readonly IPasswordHasher<User> _passwordHasher;
    private readonly JwtSettings _jwtSettings;
    private readonly RefreshTokenService _refreshTokenService;

    public AuthenticationService(
        ApplicationDbContext context,
        IPasswordHasher<User> passwordHasher,
        JwtSettings jwtSettings,
        RefreshTokenService refreshTokenService)
    {
        _context = context;
        _passwordHasher = passwordHasher;
        _jwtSettings = jwtSettings;
        _refreshTokenService = refreshTokenService;
    }

    public async Task<AuthenticationResult?> LoginAsync(
        LoginRequestDto request,
        CancellationToken cancellationToken = default)
    {
        var normalizedEmail = request.Email.Trim().ToUpperInvariant();
        var user = await _context.Users
            .SingleOrDefaultAsync(
                candidate => candidate.NormalizedEmail == normalizedEmail,
                cancellationToken);

        if (user is null
            || _passwordHasher.VerifyHashedPassword(user, user.PasswordHash, request.Password)
                == PasswordVerificationResult.Failed)
        {
            return null;
        }

        var refreshToken = await _refreshTokenService.CreateForLoginAsync(
            user.Id,
            cancellationToken);
        return new AuthenticationResult(
            CreateLoginResponse(user),
            refreshToken.RefreshToken,
            refreshToken.ExpiresAt);
    }

    public async Task<AuthenticationResult?> RefreshAsync(
        string rawRefreshToken,
        CancellationToken cancellationToken = default)
    {
        var rotation = await _refreshTokenService.RotateAsync(
            rawRefreshToken,
            cancellationToken);
        if (rotation is null)
        {
            return null;
        }

        return new AuthenticationResult(
            CreateLoginResponse(rotation.User),
            rotation.RefreshToken,
            rotation.ExpiresAt);
    }

    private LoginResponseDto CreateLoginResponse(User user)
    {
        var now = DateTimeOffset.UtcNow;
        var expiresAt = now.AddSeconds(AccessTokenLifetimeSeconds);
        var claims = new[]
        {
            new Claim(JwtRegisteredClaimNames.Sub, user.Id.ToString()),
            new Claim(JwtRegisteredClaimNames.Email, user.Email),
            new Claim("role", user.Role.ToString()),
            new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString())
        };
        var token = new JwtSecurityToken(
            issuer: _jwtSettings.Issuer,
            audience: _jwtSettings.Audience,
            claims: claims,
            notBefore: now.UtcDateTime,
            expires: expiresAt.UtcDateTime,
            signingCredentials: new SigningCredentials(
                new SymmetricSecurityKey(_jwtSettings.SigningKey),
                SecurityAlgorithms.HmacSha256));

        return new LoginResponseDto
        {
            AccessToken = new JwtSecurityTokenHandler().WriteToken(token),
            ExpiresIn = AccessTokenLifetimeSeconds
        };
    }
}
