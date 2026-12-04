using System.ComponentModel.DataAnnotations;

namespace CoreBanking.Api.DTOs;

public class RegisterUserRequest
{
    [Required]
    [StringLength(150)]
    public string FullName { get; set; } = string.Empty;

    [Required]
    [StringLength(254)]
    [EmailAddress]
    public string Email { get; set; } = string.Empty;

    [Required]
    [StringLength(128, MinimumLength = 8)]
    [RegularExpression(
        @"\A(?=[\s\S]*\p{Lu})(?=[\s\S]*\p{Ll})(?=[\s\S]*\p{Nd})(?=[\s\S]*[^\p{L}\p{N}])[\s\S]+\z",
        ErrorMessage = "Password must include an uppercase letter, a lowercase letter, a digit, and a special character.")]
    public string Password { get; set; } = string.Empty;
}
