
using CoreBanking.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace CoreBanking.Api.Data;

public class ApplicationDbContext : DbContext
{
    public ApplicationDbContext(
        DbContextOptions<ApplicationDbContext> options)
        : base(options)
    {
    }

    public DbSet<User> Users => Set<User>();

    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();

    public DbSet<Account> Accounts => Set<Account>();

    public DbSet<LedgerEntry> LedgerEntries => Set<LedgerEntry>();

    public DbSet<Transaction> Transactions => Set<Transaction>();

    public DbSet<LedgerAccount> LedgerAccounts => Set<LedgerAccount>();

    public DbSet<IdempotencyRecord> IdempotencyRecords => Set<IdempotencyRecord>();

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        EnsureLedgerEntriesAreImmutable();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(
        bool acceptAllChangesOnSuccess,
        CancellationToken cancellationToken = default)
    {
        EnsureLedgerEntriesAreImmutable();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<User>(entity =>
        {
            entity.HasKey(user => user.Id);

            entity.Property(user => user.FullName)
                .IsRequired()
                .HasMaxLength(150);

            entity.Property(user => user.Email)
                .IsRequired()
                .HasMaxLength(254);

            entity.Property(user => user.NormalizedEmail)
                .IsRequired()
                .HasMaxLength(254);

            entity.Property(user => user.PasswordHash)
                .IsRequired();

            entity.Property(user => user.Role)
                .IsRequired()
                .HasDefaultValue(UserRole.Customer);

            var userCreatedAt = entity.Property(user => user.CreatedAt)
                .IsRequired()
                .HasColumnType("timestamp with time zone");
            if (Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite")
            {
                userCreatedAt.HasConversion(
                    createdAt => createdAt.UtcDateTime.Ticks,
                    utcTicks => new DateTimeOffset(utcTicks, TimeSpan.Zero))
                    .ValueGeneratedNever();
            }
            else
            {
                userCreatedAt.HasDefaultValueSql("CURRENT_TIMESTAMP");
            }

            entity.HasIndex(user => user.NormalizedEmail)
                .IsUnique();
        });

        modelBuilder.Entity<RefreshToken>(entity =>
        {
            entity.HasKey(token => token.Id);

            entity.Property(token => token.TokenHash)
                .IsRequired()
                .HasMaxLength(64);

            entity.Property(token => token.FamilyId)
                .IsRequired();

            entity.Property(token => token.CreatedAt)
                .IsRequired()
                .HasColumnType("timestamp with time zone");

            entity.Property(token => token.ExpiresAt)
                .IsRequired()
                .HasColumnType("timestamp with time zone");

            entity.Property(token => token.FamilyExpiresAt)
                .IsRequired()
                .HasColumnType("timestamp with time zone");

            entity.Property(token => token.RevokedAt)
                .HasColumnType("timestamp with time zone");

            entity.Property(token => token.ReplacedByTokenHash)
                .HasMaxLength(64);

            entity.HasIndex(token => token.TokenHash)
                .IsUnique();

            entity.HasIndex(token => token.FamilyId);

            entity.HasOne<User>()
                .WithMany()
                .HasForeignKey(token => token.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<IdempotencyRecord>(entity =>
        {
            entity.HasKey(record => record.Id);

            entity.Property(record => record.UserId)
                .IsRequired();

            entity.Property(record => record.IdempotencyKey)
                .IsRequired()
                .HasMaxLength(255);

            entity.Property(record => record.RequestHash)
                .IsRequired()
                .HasMaxLength(64);

            entity.Property(record => record.Status)
                .IsRequired()
                .HasConversion<int>()
                .HasColumnType("integer");

            entity.Property(record => record.ResponseStatusCode)
                .HasColumnType("integer");

            entity.Property(record => record.ResponseBody)
                .HasMaxLength(32_768);

            entity.Property(record => record.CreatedAt)
                .IsRequired()
                .HasColumnType("timestamp with time zone")
                .HasDefaultValueSql("CURRENT_TIMESTAMP");

            entity.Property(record => record.ExpiresAt)
                .IsRequired()
                .HasColumnType("timestamp with time zone");

            entity.HasIndex(record => new { record.UserId, record.IdempotencyKey })
                .IsUnique()
                .HasDatabaseName("UX_IdempotencyRecords_UserId_IdempotencyKey");

            entity.HasOne<User>()
                .WithMany()
                .HasForeignKey(record => record.UserId)
                .OnDelete(DeleteBehavior.Restrict);

            var idempotencyKeyCheck = Database.ProviderName
                == "Microsoft.EntityFrameworkCore.Sqlite"
                ? """length(trim("IdempotencyKey", char(9) || char(10) || char(11) || char(12) || char(13) || char(32))) > 0"""
                : "\"IdempotencyKey\" ~ '[^[:space:]]'";
            entity.ToTable(table =>
            {
                table.HasCheckConstraint(
                    "CK_IdempotencyRecords_Status",
                    "\"Status\" IN (0, 1)");
                table.HasCheckConstraint(
                    "CK_IdempotencyRecords_ResponseState",
                    """
                    ("Status" = 0 AND "ResponseStatusCode" IS NULL AND "ResponseBody" IS NULL)
                    OR ("Status" = 1 AND "ResponseStatusCode" IS NOT NULL AND "ResponseBody" IS NOT NULL)
                    """);
                table.HasCheckConstraint(
                    "CK_IdempotencyRecords_ResponseStatusCode",
                    """
                    "ResponseStatusCode" IS NULL
                    OR ("ResponseStatusCode" >= 100 AND "ResponseStatusCode" <= 599)
                    """);
                table.HasCheckConstraint(
                    "CK_IdempotencyRecords_IdempotencyKey",
                    idempotencyKeyCheck);
            });
        });

        modelBuilder.Entity<Account>(entity =>
        {
            entity.HasKey(account => account.Id);

            entity.Property(account => account.AccountNumber)
                .IsRequired()
                .HasMaxLength(12);

            entity.Property(account => account.AccountType)
                .IsRequired()
                .HasConversion<int>()
                .HasColumnType("integer");

            entity.Property(account => account.Currency)
                .IsRequired()
                .HasMaxLength(3);

            entity.Property(account => account.Balance)
                .IsRequired()
                .HasColumnType("bigint")
                .HasDefaultValue(0L);

            entity.Property(account => account.Status)
                .IsRequired()
                .HasConversion<int>()
                .HasColumnType("integer")
                .HasDefaultValue(AccountStatus.Active);

            entity.Property(account => account.Version)
                .IsRequired()
                .HasColumnType("bigint")
                .HasDefaultValue(1L)
                .IsConcurrencyToken();

            var accountCreatedAt = entity.Property(account => account.CreatedAt)
                .IsRequired()
                .HasColumnType("timestamp with time zone");
            if (Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite")
            {
                accountCreatedAt.HasConversion(
                    createdAt => createdAt.UtcDateTime.Ticks,
                    utcTicks => new DateTimeOffset(utcTicks, TimeSpan.Zero))
                    .ValueGeneratedNever();
            }
            else
            {
                accountCreatedAt.HasDefaultValueSql("CURRENT_TIMESTAMP");
            }

            entity.HasIndex(account => account.AccountNumber)
                .IsUnique();

            entity.HasIndex(account => account.UserId);

            entity.HasOne<User>()
                .WithMany()
                .HasForeignKey(account => account.UserId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.ToTable(table =>
            {
                var accountNumberConstraint = Database.ProviderName
                    == "Microsoft.EntityFrameworkCore.Sqlite"
                    ? """length("AccountNumber") = 12 AND "AccountNumber" NOT GLOB '*[^0-9]*'"""
                    : """char_length("AccountNumber") = 12 AND "AccountNumber" !~ '[^0-9]'""";
                table.HasCheckConstraint(
                    "CK_Accounts_AccountNumber",
                    accountNumberConstraint);

                table.HasCheckConstraint(
                    "CK_Accounts_Currency",
                    Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite"
                        ? """length("Currency") = 3"""
                        : """char_length("Currency") = 3""");
            });
        });

        modelBuilder.Entity<LedgerEntry>(entity =>
        {
            entity.HasKey(entry => entry.Id);

            entity.Property(entry => entry.TransactionId)
                .IsRequired()
                .HasColumnType("uuid");

            entity.Property(entry => entry.AccountId)
                .HasColumnType("uuid");

            entity.Property(entry => entry.LedgerAccountId)
                .HasColumnType("uuid");

            entity.Property(entry => entry.IsPostingAnchor)
                .IsRequired()
                .HasDefaultValue(false);

            entity.Property(entry => entry.EntryType)
                .IsRequired()
                .HasConversion<int>()
                .HasColumnType("integer");

            entity.Property(entry => entry.Amount)
                .IsRequired()
                .HasColumnType("bigint");

            entity.Property(entry => entry.BalanceAfter)
                .IsRequired()
                .HasColumnType("bigint");

            var ledgerEntryCreatedAt = entity.Property(entry => entry.CreatedAt)
                .IsRequired()
                .HasColumnType("timestamp with time zone");
            if (Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite")
            {
                ledgerEntryCreatedAt.HasConversion(
                    createdAt => createdAt.UtcDateTime.Ticks,
                    utcTicks => new DateTimeOffset(utcTicks, TimeSpan.Zero))
                    .ValueGeneratedNever();
            }
            else
            {
                ledgerEntryCreatedAt.HasDefaultValueSql("CURRENT_TIMESTAMP");
            }

            entity.HasIndex(entry => entry.AccountId);
            entity.HasIndex(entry => entry.LedgerAccountId);
            entity.HasIndex(entry => entry.CreatedAt);
            entity.HasIndex(entry => entry.TransactionId)
                .IsUnique()
                .HasFilter("\"IsPostingAnchor\" = TRUE")
                .HasDatabaseName("UX_LedgerEntries_PostingAnchor_TransactionId");

            entity.HasOne(entry => entry.Account)
                .WithMany()
                .HasForeignKey(entry => entry.AccountId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(entry => entry.LedgerAccount)
                .WithMany(account => account.LedgerEntries)
                .HasForeignKey(entry => entry.LedgerAccountId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(entry => entry.Transaction)
                .WithMany(transaction => transaction.LedgerEntries)
                .HasForeignKey(entry => entry.TransactionId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.ToTable(table =>
            {
                table.HasCheckConstraint(
                    "CK_LedgerEntries_Amount_Positive",
                    "\"Amount\" > 0");
                table.HasCheckConstraint(
                    "CK_LedgerEntries_ExactlyOneAccount",
                    """
                    ("AccountId" IS NOT NULL AND "LedgerAccountId" IS NULL)
                    OR ("AccountId" IS NULL AND "LedgerAccountId" IS NOT NULL)
                    """);
            });
        });

        modelBuilder.Entity<Transaction>(entity =>
        {
            entity.HasKey(transaction => transaction.Id);

            entity.Property(transaction => transaction.SourceAccountId)
                .HasColumnType("uuid");

            entity.Property(transaction => transaction.DestinationAccountId)
                .HasColumnType("uuid");

            entity.Property(transaction => transaction.Amount)
                .IsRequired()
                .HasColumnType("bigint");

            entity.Property(transaction => transaction.Type)
                .IsRequired()
                .HasConversion<int>()
                .HasColumnType("integer");

            entity.Property(transaction => transaction.Status)
                .IsRequired()
                .HasConversion<int>()
                .HasColumnType("integer")
                .IsConcurrencyToken();

            entity.Property(transaction => transaction.Description)
                .HasMaxLength(500);

            var transactionCreatedAt = entity.Property(transaction => transaction.CreatedAt)
                .IsRequired()
                .HasColumnType("timestamp with time zone");
            if (Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite")
            {
                // SQLite cannot order DateTimeOffset values, so tests store UTC ticks for server-side paging.
                transactionCreatedAt.HasConversion(
                    createdAt => createdAt.UtcDateTime.Ticks,
                    utcTicks => new DateTimeOffset(utcTicks, TimeSpan.Zero))
                    .ValueGeneratedNever();
            }
            else
            {
                transactionCreatedAt.HasDefaultValueSql("CURRENT_TIMESTAMP");
            }

            entity.HasIndex(transaction => transaction.SourceAccountId);
            entity.HasIndex(transaction => transaction.DestinationAccountId);
            entity.HasIndex(transaction => transaction.CreatedAt);
            entity.HasIndex(transaction => transaction.OriginalTransactionId)
                .IsUnique()
                .HasFilter("\"OriginalTransactionId\" IS NOT NULL")
                .HasDatabaseName("UX_Transactions_OriginalTransactionId");

            entity.HasOne(transaction => transaction.OriginalTransaction)
                .WithOne(transaction => transaction.Reversal)
                .HasForeignKey<Transaction>(transaction => transaction.OriginalTransactionId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(transaction => transaction.SourceAccount)
                .WithMany()
                .HasForeignKey(transaction => transaction.SourceAccountId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(transaction => transaction.DestinationAccount)
                .WithMany()
                .HasForeignKey(transaction => transaction.DestinationAccountId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.ToTable(table =>
            {
                table.HasCheckConstraint(
                    "CK_Transactions_Amount_Positive",
                    "\"Amount\" > 0");
                table.HasCheckConstraint(
                    "CK_Transactions_AccountShape",
                    """
                    ("Type" = 0 AND "SourceAccountId" IS NULL AND "DestinationAccountId" IS NOT NULL)
                    OR ("Type" = 1 AND "SourceAccountId" IS NOT NULL AND "DestinationAccountId" IS NULL)
                    OR ("Type" = 2 AND "SourceAccountId" IS NOT NULL AND "DestinationAccountId" IS NOT NULL AND "SourceAccountId" <> "DestinationAccountId")
                    """);
            });
        });

        modelBuilder.Entity<LedgerAccount>(entity =>
        {
            entity.HasKey(account => account.Id);

            entity.Property(account => account.Code)
                .IsRequired()
                .HasMaxLength(50);

            entity.Property(account => account.Name)
                .IsRequired()
                .HasMaxLength(200);

            entity.Property(account => account.AccountType)
                .IsRequired()
                .HasConversion<int>()
                .HasColumnType("integer");

            entity.Property(account => account.Currency)
                .IsRequired()
                .HasMaxLength(3);

            entity.Property(account => account.Balance)
                .IsRequired()
                .HasColumnType("bigint")
                .HasDefaultValue(0L);

            entity.Property(account => account.Version)
                .IsRequired()
                .HasColumnType("bigint")
                .HasDefaultValue(1L)
                .IsConcurrencyToken();

            entity.Property(account => account.IsActive)
                .IsRequired()
                .HasDefaultValue(true);

            entity.Property(account => account.CreatedAt)
                .IsRequired()
                .HasColumnType("timestamp with time zone")
                .HasDefaultValueSql("CURRENT_TIMESTAMP");

            entity.HasIndex(account => account.Code)
                .IsUnique();

            entity.ToTable(table =>
                table.HasCheckConstraint(
                    "CK_LedgerAccounts_Currency",
                    Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite"
                        ? """length("Currency") = 3"""
                        : """char_length("Currency") = 3"""));
        });
    }

    private void EnsureLedgerEntriesAreImmutable()
    {
        ChangeTracker.DetectChanges();
        if (ChangeTracker.Entries<LedgerEntry>().Any(entry =>
                entry.State is EntityState.Modified or EntityState.Deleted))
        {
            throw new InvalidOperationException(
                "Ledger entries are immutable; updates and deletions are not allowed.");
        }
    }
}
