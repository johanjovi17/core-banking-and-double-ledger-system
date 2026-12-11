using System.Security.Cryptography;
using System.Text;
using CoreBanking.Api.Data;
using CoreBanking.Api.Models;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.AspNetCore.Identity;

namespace CoreBanking.Api.Tests;

public sealed class AuthenticationApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    public const string Issuer = "CoreBanking.Tests";
    public const string Audience = "CoreBanking.Tests.Client";
    public static readonly byte[] SigningKey =
        SHA256.HashData(Encoding.UTF8.GetBytes("test-only JWT signing key"));
    public static readonly Guid UserId = Guid.Parse("7d9c67f4-91d2-48f6-8cac-f5bb5aaf08cc");

    private readonly string _databasePath;
    private readonly string _connectionString;
    private readonly SqliteConnection _connection;

    public AuthenticationApiFactory()
    {
        _databasePath = Path.Combine(
            Path.GetTempPath(),
            $"core-banking-auth-tests-{Guid.NewGuid():N}.db");
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
            DefaultTimeout = 5
        }.ToString();
        _connection = new SqliteConnection(_connectionString);
    }

    public HttpClient Client { get; private set; } = null!;

    public RefreshClaimBarrierInterceptor RefreshClaimBarrier { get; } = new();

    public HideFirstIdempotencyRecordReadInterceptor IdempotencyReadInterceptor { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder
            .UseSetting("Jwt:Issuer", Issuer)
            .UseSetting("Jwt:Audience", Audience)
            .UseSetting("Jwt:SigningKey", Convert.ToBase64String(SigningKey))
            .UseSetting("RefreshTokens:Cookie:Secure", "false")
            .UseSetting("ConnectionStrings:DefaultConnection", _connectionString);

        builder.ConfigureAppConfiguration((_, configuration) =>
        {
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:Issuer"] = Issuer,
                ["Jwt:Audience"] = Audience,
                ["Jwt:SigningKey"] = Convert.ToBase64String(SigningKey),
                ["RefreshTokens:Cookie:Secure"] = "false",
                ["ConnectionStrings:DefaultConnection"] = _connectionString
            });
        });

        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<ApplicationDbContext>();
            services.RemoveAll<DbContextOptions<ApplicationDbContext>>();
            foreach (var descriptor in services.Where(descriptor =>
                         descriptor.ServiceType.IsGenericType
                         && descriptor.ServiceType.Name == "IDbContextOptionsConfiguration`1"
                         && descriptor.ServiceType.GenericTypeArguments[0] == typeof(ApplicationDbContext))
                     .ToArray())
            {
                services.Remove(descriptor);
            }

            services.AddDbContext<ApplicationDbContext>(options =>
                options.UseSqlite(_connectionString)
                    .AddInterceptors(RefreshClaimBarrier, IdempotencyReadInterceptor));
            services.AddControllers().AddApplicationPart(typeof(ProtectedTestController).Assembly);
        });
    }

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        Client = CreateClient(new WebApplicationFactoryClientOptions
        {
            HandleCookies = false
        });

        await using var scope = Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await context.Database.EnsureCreatedAsync();

        var user = new User
        {
            Id = UserId,
            FullName = "Test Customer",
            Email = "customer@example.com",
            NormalizedEmail = "CUSTOMER@EXAMPLE.COM",
            Role = UserRole.Customer,
            CreatedAt = DateTimeOffset.UtcNow
        };
        var passwordHasher = scope.ServiceProvider.GetRequiredService<IPasswordHasher<User>>();
        user.PasswordHash = passwordHasher.HashPassword(user, "Correct-Horse-123!");

        context.Users.Add(user);
        await context.SaveChangesAsync();
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        Client.Dispose();
        await base.DisposeAsync();
        await _connection.DisposeAsync();
        File.Delete(_databasePath);
    }
}
