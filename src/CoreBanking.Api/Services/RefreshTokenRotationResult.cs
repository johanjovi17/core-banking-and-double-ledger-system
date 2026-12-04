using CoreBanking.Api.Models;

namespace CoreBanking.Api.Services;

public sealed record RefreshTokenRotationResult(
    User User,
    string RefreshToken,
    DateTimeOffset ExpiresAt);
