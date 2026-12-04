namespace CoreBanking.Api.DTOs;

public class LoginResponseDto
{
    public string AccessToken { get; init; } = string.Empty;

    public string TokenType { get; init; } = "Bearer";

    public int ExpiresIn { get; init; }
}
