using CoreBanking.Api.Data;
using CoreBanking.Api.Models;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace CoreBanking.Api.Tests;

public sealed class IdempotencyRecordSchemaTests
{
    private static readonly Guid UserId =
        Guid.Parse("8010c19e-5fae-48d0-a054-214022875ec1");

    [Fact]
    public async Task Idempotency_record_model_has_expected_fields_index_and_restrict_relationship()
    {
        await using var connection = await OpenDatabaseAsync();
        await using var context = CreateContext(connection);
        await context.Database.EnsureCreatedAsync();

        var entity = context.GetService<IDesignTimeModel>().Model
            .FindEntityType(typeof(IdempotencyRecord));
        Assert.NotNull(entity);

        Assert.Equal(typeof(Guid), entity.FindProperty(nameof(IdempotencyRecord.Id))!.ClrType);
        Assert.Equal(typeof(Guid), entity.FindProperty(nameof(IdempotencyRecord.UserId))!.ClrType);

        var idempotencyKey = entity.FindProperty(nameof(IdempotencyRecord.IdempotencyKey))!;
        Assert.Equal(typeof(string), idempotencyKey.ClrType);
        Assert.Equal(255, idempotencyKey.GetMaxLength());
        Assert.False(idempotencyKey.IsNullable);

        var requestHash = entity.FindProperty(nameof(IdempotencyRecord.RequestHash))!;
        Assert.Equal(64, requestHash.GetMaxLength());
        Assert.False(requestHash.IsNullable);

        var status = entity.FindProperty(nameof(IdempotencyRecord.Status))!;
        Assert.Equal(typeof(int), status.GetProviderClrType());
        Assert.False(status.IsNullable);

        var responseStatusCode = entity.FindProperty(nameof(IdempotencyRecord.ResponseStatusCode))!;
        Assert.True(responseStatusCode.IsNullable);
        var responseBody = entity.FindProperty(nameof(IdempotencyRecord.ResponseBody))!;
        Assert.Equal(32_768, responseBody.GetMaxLength());
        Assert.True(responseBody.IsNullable);

        Assert.Equal(
            "timestamp with time zone",
            entity.FindProperty(nameof(IdempotencyRecord.CreatedAt))!.GetColumnType());
        Assert.Equal(
            "timestamp with time zone",
            entity.FindProperty(nameof(IdempotencyRecord.ExpiresAt))!.GetColumnType());
        Assert.False(entity.FindProperty(nameof(IdempotencyRecord.CreatedAt))!.IsNullable);
        Assert.False(entity.FindProperty(nameof(IdempotencyRecord.ExpiresAt))!.IsNullable);

        var uniqueIndex = Assert.Single(
            entity.GetIndexes(),
            index => index.Properties.Select(property => property.Name)
                .SequenceEqual([
                    nameof(IdempotencyRecord.UserId),
                    nameof(IdempotencyRecord.IdempotencyKey)
                ]));
        Assert.True(uniqueIndex.IsUnique);
        Assert.Equal(
            "UX_IdempotencyRecords_UserId_IdempotencyKey",
            uniqueIndex.GetDatabaseName());

        var userForeignKey = Assert.Single(entity.GetForeignKeys());
        Assert.Equal(typeof(User), userForeignKey.PrincipalEntityType.ClrType);
        Assert.Equal(DeleteBehavior.Restrict, userForeignKey.DeleteBehavior);
        Assert.Contains(entity.GetCheckConstraints(), constraint =>
            constraint.Name == "CK_IdempotencyRecords_Status");
        Assert.Contains(entity.GetCheckConstraints(), constraint =>
            constraint.Name == "CK_IdempotencyRecords_ResponseState");
        Assert.Contains(entity.GetCheckConstraints(), constraint =>
            constraint.Name == "CK_IdempotencyRecords_ResponseStatusCode");
        Assert.Contains(entity.GetCheckConstraints(), constraint =>
            constraint.Name == "CK_IdempotencyRecords_IdempotencyKey");
    }

    [Fact]
    public async Task Database_rejects_invalid_status_and_response_state()
    {
        await using var connection = await OpenDatabaseWithUserAsync();

        var invalidStatus = CreateRecord();
        invalidStatus.Status = (IdempotencyRecordStatus)2;
        await AssertRecordInsertFailsAsync(connection, invalidStatus);

        var completedWithoutResponse = CreateRecord();
        completedWithoutResponse.Status = IdempotencyRecordStatus.Completed;
        await AssertRecordInsertFailsAsync(connection, completedWithoutResponse);

        var inProgressWithResponse = CreateRecord();
        inProgressWithResponse.ResponseStatusCode = 201;
        inProgressWithResponse.ResponseBody = "{}";
        await AssertRecordInsertFailsAsync(connection, inProgressWithResponse);

        var completedWithoutStatusCode = CreateRecord();
        completedWithoutStatusCode.Status = IdempotencyRecordStatus.Completed;
        completedWithoutStatusCode.ResponseBody = "{}";
        await AssertRecordInsertFailsAsync(connection, completedWithoutStatusCode);

        var completedWithoutBody = CreateRecord();
        completedWithoutBody.Status = IdempotencyRecordStatus.Completed;
        completedWithoutBody.ResponseStatusCode = 201;
        await AssertRecordInsertFailsAsync(connection, completedWithoutBody);
    }

    [Theory]
    [InlineData(99)]
    [InlineData(600)]
    public async Task Database_rejects_response_status_codes_outside_http_range(int statusCode)
    {
        await using var connection = await OpenDatabaseWithUserAsync();

        var record = CreateRecord();
        record.Status = IdempotencyRecordStatus.Completed;
        record.ResponseStatusCode = statusCode;
        record.ResponseBody = "{}";

        await AssertRecordInsertFailsAsync(connection, record);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t\r\n")]
    public async Task Database_rejects_empty_or_whitespace_idempotency_keys(string key)
    {
        await using var connection = await OpenDatabaseWithUserAsync();

        var record = CreateRecord();
        record.IdempotencyKey = key;

        await AssertRecordInsertFailsAsync(connection, record);
    }

    [Fact]
    public async Task Idempotency_record_persists_response_data_and_utc_timestamps()
    {
        await using var connection = await OpenDatabaseAsync();
        await using (var context = CreateContext(connection))
        {
            await context.Database.EnsureCreatedAsync();
            context.Users.Add(CreateUser());
            await context.SaveChangesAsync();

            var createdAt = DateTimeOffset.UtcNow;
            var expiresAt = createdAt.AddHours(24);
            var record = CreateRecord();
            record.Status = IdempotencyRecordStatus.Completed;
            record.ResponseStatusCode = 201;
            record.ResponseBody =
                """{"transactionId":"00000000-0000-0000-0000-000000000001"}""";
            record.CreatedAt = createdAt;
            record.ExpiresAt = expiresAt;
            context.IdempotencyRecords.Add(record);
            await context.SaveChangesAsync();
        }

        await using var verifyContext = CreateContext(connection);
        var persisted = await verifyContext.IdempotencyRecords.SingleAsync();
        Assert.Equal(IdempotencyRecordStatus.Completed, persisted.Status);
        Assert.Equal(201, persisted.ResponseStatusCode);
        Assert.Equal(
            """{"transactionId":"00000000-0000-0000-0000-000000000001"}""",
            persisted.ResponseBody);
        Assert.Equal(TimeSpan.Zero, persisted.CreatedAt.Offset);
        Assert.Equal(TimeSpan.Zero, persisted.ExpiresAt.Offset);
    }

    [Fact]
    public async Task Unique_key_is_scoped_to_user()
    {
        await using var connection = await OpenDatabaseAsync();
        var secondUserId = Guid.NewGuid();
        await using (var context = CreateContext(connection))
        {
            await context.Database.EnsureCreatedAsync();
            context.Users.AddRange(CreateUser(), CreateUser(secondUserId));
            await context.SaveChangesAsync();

            context.IdempotencyRecords.AddRange(
                CreateRecord(),
                CreateRecord(secondUserId));
            await context.SaveChangesAsync();

            context.IdempotencyRecords.Add(CreateRecord());
            await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        }

        await using var verifyContext = CreateContext(connection);
        Assert.Equal(2, await verifyContext.IdempotencyRecords.CountAsync());
    }

    [Fact]
    public async Task Required_fields_and_user_relationship_are_enforced()
    {
        await using var connection = await OpenDatabaseAsync();
        await using (var setupContext = CreateContext(connection))
        {
            await setupContext.Database.EnsureCreatedAsync();
            setupContext.Users.Add(CreateUser());
            await setupContext.SaveChangesAsync();
        }

        var missingKey = CreateRecord();
        missingKey.IdempotencyKey = null!;
        await AssertRecordInsertFailsAsync(connection, missingKey);

        var missingHash = CreateRecord();
        missingHash.RequestHash = null!;
        await AssertRecordInsertFailsAsync(connection, missingHash);

        var orphanRecord = CreateRecord();
        orphanRecord.UserId = Guid.NewGuid();
        await AssertRecordInsertFailsAsync(connection, orphanRecord);

        await using (var context = CreateContext(connection))
        {
            context.IdempotencyRecords.Add(CreateRecord());
            await context.SaveChangesAsync();
        }

        await using var deleteContext = CreateContext(connection);
        deleteContext.Users.Remove(await deleteContext.Users.SingleAsync());
        await Assert.ThrowsAsync<DbUpdateException>(() => deleteContext.SaveChangesAsync());
    }

    private static async Task<SqliteConnection> OpenDatabaseAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        return connection;
    }

    private static async Task<SqliteConnection> OpenDatabaseWithUserAsync()
    {
        var connection = await OpenDatabaseAsync();
        await using var context = CreateContext(connection);
        await context.Database.EnsureCreatedAsync();
        context.Users.Add(CreateUser());
        await context.SaveChangesAsync();
        return connection;
    }

    private static ApplicationDbContext CreateContext(SqliteConnection connection) =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .Options);

    private static User CreateUser(Guid id = default) => new()
    {
        Id = id == default ? UserId : id,
        FullName = "Idempotency Test User",
        Email = $"idempotency-{id.ToString("N")}@example.com",
        NormalizedEmail = $"IDEMPOTENCY-{id.ToString("N")}@EXAMPLE.COM",
        PasswordHash = "test-hash",
        Role = UserRole.Customer
    };

    private static IdempotencyRecord CreateRecord(Guid? userId = null) => new()
    {
        Id = Guid.NewGuid(),
        UserId = userId ?? UserId,
        IdempotencyKey = "request-key",
        RequestHash = new string('a', 64),
        Status = IdempotencyRecordStatus.InProgress,
        ExpiresAt = DateTimeOffset.UtcNow.AddHours(24)
    };

    private static async Task AssertRecordInsertFailsAsync(
        SqliteConnection connection,
        IdempotencyRecord record)
    {
        await using var context = CreateContext(connection);
        context.IdempotencyRecords.Add(record);
        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
    }
}
