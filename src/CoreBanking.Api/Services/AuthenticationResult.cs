using CoreBanking.Api.DTOs;

namespace CoreBanking.Api.Services;

public sealed record AuthenticationResult(
    LoginResponseDto Response,
    string RefreshToken,
    DateTimeOffset RefreshTokenExpiresAt);
