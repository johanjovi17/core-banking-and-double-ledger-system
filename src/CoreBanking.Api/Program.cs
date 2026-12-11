using CoreBanking.Api.Data;
using CoreBanking.Api.Models;
using CoreBanking.Api.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using System.IdentityModel.Tokens.Jwt;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

var builder = WebApplication.CreateBuilder(args);

var jwtSettings = JwtSettings.Load(builder.Configuration);
var refreshTokenCookieSettings = RefreshTokenCookieSettings.Load(
    builder.Configuration,
    builder.Environment);

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
if (string.IsNullOrWhiteSpace(connectionString))
{
    throw new InvalidOperationException(
        "Connection string 'DefaultConnection' is not configured. " +
        "Set it using user secrets or the ConnectionStrings__DefaultConnection environment variable.");
}

builder.Services.AddDbContext<ApplicationDbContext>(options =>
    options.UseNpgsql(connectionString));
builder.Services.AddScoped<IPasswordHasher<User>, PasswordHasher<User>>();
builder.Services.AddScoped<UserRegistrationService>();
builder.Services.AddScoped<RefreshTokenService>();
builder.Services.AddScoped<AuthenticationService>();
builder.Services.AddSingleton<RequestHashService>();
builder.Services.AddOptions<IdempotencyOptions>()
    .Bind(builder.Configuration.GetSection("Idempotency"))
    .Validate(options => options.RetentionPeriod > TimeSpan.Zero,
        "Idempotency retention period must be positive.")
    .ValidateOnStart();
builder.Services.AddScoped<IdempotencyCoordinator>();
builder.Services.AddSingleton<IAccountNumberGenerator, AccountNumberGenerator>();
builder.Services.AddScoped<AccountCreationService>();
builder.Services.AddScoped<AccountRetrievalService>();
builder.Services.AddScoped<AdminCustomerService>();
builder.Services.AddScoped<AdminTransactionService>();
builder.Services.AddScoped<AccountStatusService>();
builder.Services.AddScoped<LedgerPostingService>();
builder.Services.AddScoped<DepositService>();
builder.Services.AddScoped<WithdrawalService>();
builder.Services.AddScoped<TransferService>();
builder.Services.AddScoped<TransactionReversalService>();
builder.Services.AddScoped<TransactionHistoryService>();
builder.Services.AddScoped<LedgerReconciliationService>();
builder.Services.AddScoped<TransactionReconciliationService>();
builder.Services.AddSingleton(jwtSettings);
builder.Services.AddSingleton(refreshTokenCookieSettings);

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.MapInboundClaims = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(jwtSettings.SigningKey),
            ValidateIssuer = true,
            ValidIssuer = jwtSettings.Issuer,
            ValidateAudience = true,
            ValidAudience = jwtSettings.Audience,
            ValidateLifetime = true,
            RequireExpirationTime = true,
            ClockSkew = TimeSpan.Zero,
            ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
            NameClaimType = JwtRegisteredClaimNames.Sub,
            RoleClaimType = "role"
        };
    });
builder.Services.AddAuthorization();

// Add services to the container.

builder.Services.AddControllers();
// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi();

var app = builder.Build();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseHttpsRedirection();

app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();

app.Run();

public partial class Program { }
