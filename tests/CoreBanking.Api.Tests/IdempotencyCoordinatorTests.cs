using System.Data.Common;
using CoreBanking.Api.Data;
using CoreBanking.Api.Models;
using CoreBanking.Api.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;

namespace CoreBanking.Api.Tests;

public sealed class IdempotencyCoordinatorTests
{
    private static readonly Guid UserId =
        Guid.Parse("8010c19e-5fae-48d0-a054-214022875ec1");

    private const string RequestHash = "A8" + "B1" + "C2" + "D3" + "E4" + "F5"
        + "A6" + "B7" + "C8" + "D9" + "E0" + "F1" + "A2" + "B3" + "C4" + "D5"
        + "E6" + "F7" + "A8" + "B9" + "C0" + "D1" + "E2" + "F3" + "A4" + "B5"
        + "C6" + "D7" + "E8" + "F9" + "A0" + "B1";

    private const string DifferentRequestHash =
        "B8" + "C1" + "D2" + "E3" + "F4" + "A5" + "B6" + "C7" + "D8" + "E9"
        + "F0" + "A1" + "B2" + "C3" + "D4" + "E5" + "F6" + "A7" + "B8" + "C9"
        + "D0" + "E1" + "F2" + "A3" + "B4" + "C5" + "D6" + "E7" + "F8" + "A9"
        + "B0" + "C1";

    [Fact]
    public async Task New_key_is_acquired_with_configured_expiration()
    {
        await using var connection = await OpenDatabaseAsync();
        await using var context = await CreateSeededContextAsync(connection);
        await using var transaction = await context.Database.BeginTransactionAsync();
        var retentionPeriod = TimeSpan.FromHours(6);
        var coordinator = CreateCoordinator(context, retentionPeriod);

        var result = await coordinator.ClaimAsync(UserId, "new-key", RequestHash);

        Assert.Equal(IdempotencyClaimOutcome.Acquired, result.Outcome);
        Assert.Equal(IdempotencyRecordStatus.InProgress, result.Record.Status);
        Assert.Equal("new-key", result.Record.IdempotencyKey);
        Assert.Equal(RequestHash, result.Record.RequestHash);
        Assert.InRange(
            result.Record.ExpiresAt - result.Record.CreatedAt,
            retentionPeriod - TimeSpan.FromMilliseconds(1),
            retentionPeriod + TimeSpan.FromMilliseconds(1));
        Assert.Same(transaction, context.Database.CurrentTransaction);
    }

    [Fact]
    public async Task Completed_record_with_matching_hash_returns_replay_response()
    {
        await using var connection = await OpenDatabaseAsync();
        await CreateCompletedRecordAsync(connection, "replay-key", RequestHash);

        await using var context = CreateContext(connection);
        await using var transaction = await context.Database.BeginTransactionAsync();
        var result = await CreateCoordinator(context).ClaimAsync(
            UserId,
            "replay-key",
            RequestHash);

        Assert.Equal(IdempotencyClaimOutcome.Replay, result.Outcome);
        Assert.Equal(201, result.ResponseStatusCode);
        Assert.Equal("""{"transactionId":"txn-123"}""", result.ResponseBody);
    }

    [Fact]
    public async Task Existing_key_with_different_hash_returns_conflict()
    {
        await using var connection = await OpenDatabaseAsync();
        await CreateCompletedRecordAsync(connection, "conflict-key", RequestHash);

        await using var context = CreateContext(connection);
        await using var transaction = await context.Database.BeginTransactionAsync();
        var result = await CreateCoordinator(context).ClaimAsync(
            UserId,
            "conflict-key",
            DifferentRequestHash);

        Assert.Equal(IdempotencyClaimOutcome.Conflict, result.Outcome);
        Assert.Equal(201, result.Record.ResponseStatusCode);
    }

    [Fact]
    public async Task Existing_in_progress_record_returns_in_progress()
    {
        await using var connection = await OpenDatabaseAsync();
        await using (var setupContext = await CreateSeededContextAsync(connection))
        {
            await using var setupTransaction =
                await setupContext.Database.BeginTransactionAsync();
            await CreateCoordinator(setupContext).ClaimAsync(
                UserId,
                "in-progress-key",
                RequestHash);
            await setupTransaction.CommitAsync();
        }

        await using var context = CreateContext(connection);
        await using var transaction = await context.Database.BeginTransactionAsync();
        var result = await CreateCoordinator(context).ClaimAsync(
            UserId,
            "in-progress-key",
            RequestHash);

        Assert.Equal(IdempotencyClaimOutcome.InProgress, result.Outcome);
        Assert.Equal(IdempotencyRecordStatus.InProgress, result.Record.Status);
    }

    [Fact]
    public async Task Conflict_with_invisible_record_requires_rolling_back_outer_transaction()
    {
        await using var connection = await OpenDatabaseAsync();
        await CreateCompletedRecordAsync(connection, "invisible-key", RequestHash);

        var interceptor = new HideFirstIdempotencyReadInterceptor();
        await using var context = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite(connection)
                .AddInterceptors(interceptor)
                .Options);
        await using var transaction = await context.Database.BeginTransactionAsync();

        var exception = await Assert.ThrowsAsync<IdempotencyClaimRetryRequiredException>(() =>
            CreateCoordinator(context).ClaimAsync(
                UserId,
                "invisible-key",
                RequestHash));

        Assert.Contains("Roll back the entire outer transaction before retrying.", exception.Message);
        Assert.Equal(1, interceptor.HiddenReadCount);
        Assert.Same(transaction, context.Database.CurrentTransaction);
    }

    [Fact]
    public async Task Expired_record_still_protects_its_key_until_deleted()
    {
        await using var connection = await OpenDatabaseAsync();
        await using (var setupContext = await CreateSeededContextAsync(connection))
        {
            setupContext.IdempotencyRecords.Add(new IdempotencyRecord
            {
                Id = Guid.NewGuid(),
                UserId = UserId,
                IdempotencyKey = "expired-key",
                RequestHash = RequestHash,
                Status = IdempotencyRecordStatus.InProgress,
                CreatedAt = DateTimeOffset.UtcNow.AddDays(-2),
                ExpiresAt = DateTimeOffset.UtcNow.AddDays(-1)
            });
            await setupContext.SaveChangesAsync();
        }

        await using var context = CreateContext(connection);
        await using var transaction = await context.Database.BeginTransactionAsync();
        var result = await CreateCoordinator(context).ClaimAsync(
            UserId,
            "expired-key",
            RequestHash);

        Assert.Equal(IdempotencyClaimOutcome.InProgress, result.Outcome);
    }

    [Fact]
    public async Task Completion_persists_response_without_committing_outer_transaction()
    {
        await using var connection = await OpenDatabaseAsync();
        await using var context = await CreateSeededContextAsync(connection);
        await using var transaction = await context.Database.BeginTransactionAsync();
        var coordinator = CreateCoordinator(context);
        var claim = await coordinator.ClaimAsync(UserId, "complete-key", RequestHash);

        await coordinator.CompleteAsync(
            claim.Record,
            202,
            """{"accepted":true}""");

        Assert.Equal(IdempotencyRecordStatus.Completed, claim.Record.Status);
        Assert.Equal(202, claim.Record.ResponseStatusCode);
        Assert.Equal("""{"accepted":true}""", claim.Record.ResponseBody);
        Assert.Same(transaction, context.Database.CurrentTransaction);
        var stored = await context.IdempotencyRecords
            .AsNoTracking()
            .SingleAsync(record => record.Id == claim.Record.Id);
        Assert.Equal(202, stored.ResponseStatusCode);
        Assert.Equal("""{"accepted":true}""", stored.ResponseBody);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \t\r\n")]
    public async Task Invalid_idempotency_keys_are_rejected(string? key)
    {
        await using var connection = await OpenDatabaseAsync();
        await using var context = CreateContext(connection);

        await Assert.ThrowsAsync<IdempotencyValidationException>(() =>
            CreateCoordinator(context).ClaimAsync(UserId, key, RequestHash));
    }

    [Fact]
    public async Task Overlong_key_is_rejected()
    {
        await using var connection = await OpenDatabaseAsync();
        await using var context = CreateContext(connection);

        await Assert.ThrowsAsync<IdempotencyValidationException>(() =>
            CreateCoordinator(context).ClaimAsync(
                UserId,
                new string('k', 256),
                RequestHash));
    }

    [Fact]
    public async Task Empty_user_id_is_rejected()
    {
        await using var connection = await OpenDatabaseAsync();
        await using var context = CreateContext(connection);

        await Assert.ThrowsAsync<IdempotencyValidationException>(() =>
            CreateCoordinator(context).ClaimAsync(Guid.Empty, "key", RequestHash));
    }

    [Fact]
    public async Task Invalid_hashes_are_rejected()
    {
        await using var connection = await OpenDatabaseAsync();
        await using var context = CreateContext(connection);
        var coordinator = CreateCoordinator(context);

        foreach (var invalidHash in new string?[]
                 {
                     null,
                     string.Empty,
                     new string('a', 63),
                     new string('g', 64)
                 })
        {
            await Assert.ThrowsAsync<IdempotencyValidationException>(() =>
                coordinator.ClaimAsync(UserId, "key", invalidHash));
        }
    }

    [Fact]
    public async Task Oversized_response_body_is_rejected_without_truncation()
    {
        await using var connection = await OpenDatabaseAsync();
        await using var context = await CreateSeededContextAsync(connection);
        await using var transaction = await context.Database.BeginTransactionAsync();
        var coordinator = CreateCoordinator(context);
        var claim = await coordinator.ClaimAsync(UserId, "oversized-key", RequestHash);
        var oversizedBody = new string('x', 32_769);

        await Assert.ThrowsAsync<IdempotencyValidationException>(() =>
            coordinator.CompleteAsync(claim.Record, 200, oversizedBody));

        Assert.Equal(IdempotencyRecordStatus.InProgress, claim.Record.Status);
        Assert.Null(claim.Record.ResponseBody);
    }

    [Theory]
    [InlineData(99)]
    [InlineData(600)]
    public async Task Completion_rejects_status_codes_outside_http_range(int statusCode)
    {
        await using var connection = await OpenDatabaseAsync();
        await using var context = await CreateSeededContextAsync(connection);
        await using var transaction = await context.Database.BeginTransactionAsync();
        var claim = await CreateCoordinator(context)
            .ClaimAsync(UserId, "invalid-status-key", RequestHash);

        await Assert.ThrowsAsync<IdempotencyValidationException>(() =>
            CreateCoordinator(context).CompleteAsync(claim.Record, statusCode, "{}"));
    }

    [Fact]
    public async Task Claim_without_active_transaction_is_rejected()
    {
        await using var connection = await OpenDatabaseAsync();
        await using var context = CreateContext(connection);

        await Assert.ThrowsAsync<IdempotencyTransactionRequiredException>(() =>
            CreateCoordinator(context).ClaimAsync(UserId, "no-transaction", RequestHash));
    }

    [Fact]
    public async Task Claim_propagates_cancellation_without_disposing_outer_transaction()
    {
        await using var connection = await OpenDatabaseAsync();
        await using var context = await CreateSeededContextAsync(connection);
        await using var transaction = await context.Database.BeginTransactionAsync();
        using var cancellationSource = new CancellationTokenSource();
        cancellationSource.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CreateCoordinator(context).ClaimAsync(
                UserId,
                "cancelled-key",
                RequestHash,
                cancellationSource.Token));

        Assert.Same(transaction, context.Database.CurrentTransaction);
    }

    [Fact]
    public async Task Caller_rollback_also_rolls_back_the_claimed_record()
    {
        await using var connection = await OpenDatabaseAsync();
        await using (var context = await CreateSeededContextAsync(connection))
        {
            await using var transaction = await context.Database.BeginTransactionAsync();
            var claim = await CreateCoordinator(context)
                .ClaimAsync(UserId, "rollback-key", RequestHash);
            Assert.Equal(IdempotencyClaimOutcome.Acquired, claim.Outcome);
            await transaction.RollbackAsync();
        }

        await using var verifyContext = CreateContext(connection);
        Assert.Equal(
            0,
            await verifyContext.IdempotencyRecords.CountAsync(
                record => record.UserId == UserId
                    && record.IdempotencyKey == "rollback-key"));
    }

    [Fact]
    public async Task Database_unique_index_remains_authoritative_for_duplicate_records()
    {
        await using var connection = await OpenDatabaseAsync();
        await using var context = await CreateSeededContextAsync(connection);
        await using var transaction = await context.Database.BeginTransactionAsync();
        var firstClaim = await CreateCoordinator(context)
            .ClaimAsync(UserId, "unique-index-key", RequestHash);
        Assert.Equal(IdempotencyClaimOutcome.Acquired, firstClaim.Outcome);

        context.IdempotencyRecords.Add(new IdempotencyRecord
        {
            Id = Guid.NewGuid(),
            UserId = UserId,
            IdempotencyKey = "unique-index-key",
            RequestHash = DifferentRequestHash,
            Status = IdempotencyRecordStatus.InProgress,
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(24)
        });

        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
    }

    private static async Task CreateCompletedRecordAsync(
        SqliteConnection connection,
        string key,
        string hash)
    {
        await using var context = await CreateSeededContextAsync(connection);
        await using var transaction = await context.Database.BeginTransactionAsync();
        var coordinator = CreateCoordinator(context);
        var claim = await coordinator.ClaimAsync(UserId, key, hash);
        await coordinator.CompleteAsync(
            claim.Record,
            201,
            """{"transactionId":"txn-123"}""");
        await transaction.CommitAsync();
    }

    private static async Task<SqliteConnection> OpenDatabaseAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        return connection;
    }

    private static async Task<ApplicationDbContext> CreateSeededContextAsync(
        SqliteConnection connection)
    {
        var context = CreateContext(connection);
        await context.Database.EnsureCreatedAsync();
        if (!await context.Users.AnyAsync(user => user.Id == UserId))
        {
            context.Users.Add(new User
            {
                Id = UserId,
                FullName = "Idempotency Test User",
                Email = "idempotency-coordinator@example.com",
                NormalizedEmail = "IDEMPOTENCY-COORDINATOR@EXAMPLE.COM",
                PasswordHash = "test-hash",
                Role = UserRole.Customer
            });
            await context.SaveChangesAsync();
        }

        return context;
    }

    private static ApplicationDbContext CreateContext(SqliteConnection connection) =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .Options);

    private static IdempotencyCoordinator CreateCoordinator(
        ApplicationDbContext context,
        TimeSpan? retentionPeriod = null) =>
        new(
            context,
            Options.Create(new IdempotencyOptions
            {
                RetentionPeriod = retentionPeriod ?? TimeSpan.FromHours(24)
            }));

    private sealed class HideFirstIdempotencyReadInterceptor : DbCommandInterceptor
    {
        private int _hiddenReadCount;

        public int HiddenReadCount => Volatile.Read(ref _hiddenReadCount);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains(
                    "\"IdempotencyRecords\"",
                    StringComparison.OrdinalIgnoreCase)
                && command.CommandText.TrimStart().StartsWith(
                    "SELECT",
                    StringComparison.OrdinalIgnoreCase)
                && Interlocked.CompareExchange(ref _hiddenReadCount, 1, 0) == 0)
            {
                var whereIndex = command.CommandText.IndexOf(
                    "WHERE",
                    StringComparison.OrdinalIgnoreCase);
                if (whereIndex < 0)
                {
                    throw new InvalidOperationException(
                        "The idempotency lookup query did not contain a WHERE clause.");
                }

                command.CommandText = command.CommandText.Insert(
                    whereIndex + "WHERE".Length,
                    " 1 = 0 AND");
            }

            return base.ReaderExecutingAsync(
                command,
                eventData,
                result,
                cancellationToken);
        }
    }
}
