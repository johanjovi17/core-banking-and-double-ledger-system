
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

            entity.Property(user => user.CreatedAt)
                .IsRequired()
                .HasColumnType("timestamp with time zone")
                .HasDefaultValueSql("CURRENT_TIMESTAMP");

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

            entity.Property(account => account.CreatedAt)
                .IsRequired()
                .HasColumnType("timestamp with time zone")
                .HasDefaultValueSql("CURRENT_TIMESTAMP");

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
                .IsRequired()
                .HasColumnType("uuid");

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

            entity.Property(entry => entry.CreatedAt)
                .IsRequired()
                .HasColumnType("timestamp with time zone")
                .HasDefaultValueSql("CURRENT_TIMESTAMP");

            entity.HasIndex(entry => entry.AccountId);
            entity.HasIndex(entry => entry.TransactionId);
            entity.HasIndex(entry => entry.CreatedAt);

            entity.HasOne<Account>()
                .WithMany()
                .HasForeignKey(entry => entry.AccountId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.ToTable(table =>
                table.HasCheckConstraint(
                    "CK_LedgerEntries_Amount_Positive",
                    "\"Amount\" > 0"));
        });
    }
}
