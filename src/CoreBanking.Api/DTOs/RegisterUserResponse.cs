namespace CoreBanking.Api.DTOs;

public class RegisterUserResponse
{
    public Guid Id { get; init; }

    public string FullName { get; init; } = string.Empty;

    public string Email { get; init; } = string.Empty;

    public DateTimeOffset CreatedAt { get; init; }
}
