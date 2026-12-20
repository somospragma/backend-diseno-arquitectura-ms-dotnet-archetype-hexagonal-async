using Microsoft.EntityFrameworkCore;

namespace Pragma.Accounts.Infrastructure.Persistence;

/// <summary>Persistence entity: never leaves the adapter.</summary>
internal sealed class AccountEntity
{
    public string Id { get; set; } = string.Empty;

    public string HolderName { get; set; } = string.Empty;

    public string Email { get; set; } = string.Empty;

    public string AccountType { get; set; } = string.Empty;

    public decimal Balance { get; set; }

    public string Status { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; }

    public string OwnerId { get; set; } = string.Empty;

    /// <summary>Soft delete marker, hidden by a global query filter.</summary>
    public DateTimeOffset? DeletedAt { get; set; }

    /// <summary>Optimistic concurrency token, incremented on every update.</summary>
    public long Version { get; set; }
}

internal static class OutboxStatus
{
    public const string Pending = "PENDING";
    public const string Sent = "SENT";
    public const string DeadLettered = "DEAD";
}

/// <summary>Transactional outbox row: written in the same transaction as the aggregate.</summary>
internal sealed class OutboxMessageEntity
{
    public string Id { get; set; } = string.Empty;

    public string EventType { get; set; } = string.Empty;

    public string Payload { get; set; } = string.Empty;

    public string? CorrelationId { get; set; }

    /// <summary>UTC. DateTime (not DateTimeOffset) so that range queries work in every provider.</summary>
    public DateTime OccurredAt { get; set; }

    public string Status { get; set; } = OutboxStatus.Pending;

    public int Attempts { get; set; }

    public DateTime NextAttemptAt { get; set; }

    public string? LastError { get; set; }

    public DateTime? ProcessedAt { get; set; }
}

/// <summary>Idempotency-Key reservation. The composite primary key is the unique constraint that closes the race.</summary>
internal sealed class IdempotencyKeyEntity
{
    public string OwnerId { get; set; } = string.Empty;

    public string Key { get; set; } = string.Empty;

    public string RequestHash { get; set; } = string.Empty;

    public int? StatusCode { get; set; }

    public string? ResponseBody { get; set; }

    public string? Location { get; set; }

    public DateTime CreatedAt { get; set; }
}

internal sealed class AccountsDbContext(DbContextOptions<AccountsDbContext> options) : DbContext(options)
{
    public DbSet<AccountEntity> Accounts => Set<AccountEntity>();

    public DbSet<OutboxMessageEntity> OutboxMessages => Set<OutboxMessageEntity>();

    public DbSet<IdempotencyKeyEntity> IdempotencyKeys => Set<IdempotencyKeyEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        // Trigram index support for the holder name search (LIKE '%text%').
        modelBuilder.HasPostgresExtension("pg_trgm");

        var account = modelBuilder.Entity<AccountEntity>();
        account.ToTable("accounts");
        account.HasKey(a => a.Id).HasName("pk_accounts");
        account.Property(a => a.Id).HasColumnName("id").HasMaxLength(64);
        account.Property(a => a.HolderName).HasColumnName("holder_name").HasMaxLength(120).IsRequired();
        account.Property(a => a.Email).HasColumnName("email").HasMaxLength(254).IsRequired();
        account.Property(a => a.AccountType).HasColumnName("account_type").HasMaxLength(30).IsRequired();
        account.Property(a => a.Balance).HasColumnName("balance").HasPrecision(19, 4);
        account.Property(a => a.Status).HasColumnName("status").HasMaxLength(20).IsRequired();
        account.Property(a => a.CreatedAt).HasColumnName("created_at");
        account.Property(a => a.OwnerId).HasColumnName("owner_id").HasMaxLength(64).IsRequired();
        account.Property(a => a.DeletedAt).HasColumnName("deleted_at");
        account.Property(a => a.Version).HasColumnName("version").IsConcurrencyToken();
        account.HasQueryFilter(a => a.DeletedAt == null);

        // Indexes follow the real filters: owner (authorization scope), status, account type and holder name.
        const string Live = "deleted_at IS NULL";
        account.HasIndex(a => new { a.OwnerId, a.Id }).HasDatabaseName("ix_accounts_owner_id_id").HasFilter(Live);
        account.HasIndex(a => new { a.Status, a.Id }).HasDatabaseName("ix_accounts_status_id").HasFilter(Live);
        account.HasIndex(a => new { a.AccountType, a.Id }).HasDatabaseName("ix_accounts_account_type_id").HasFilter(Live);
        account.HasIndex(a => a.HolderName).HasDatabaseName("ix_accounts_holder_name_trgm")
            .HasMethod("gin").HasOperators("gin_trgm_ops").HasFilter(Live);

        var outbox = modelBuilder.Entity<OutboxMessageEntity>();
        outbox.ToTable("outbox_messages");
        outbox.HasKey(m => m.Id).HasName("pk_outbox_messages");
        outbox.Property(m => m.Id).HasColumnName("id").HasMaxLength(64);
        outbox.Property(m => m.EventType).HasColumnName("event_type").HasMaxLength(64).IsRequired();
        outbox.Property(m => m.Payload).HasColumnName("payload").IsRequired();
        outbox.Property(m => m.CorrelationId).HasColumnName("correlation_id").HasMaxLength(64);
        outbox.Property(m => m.OccurredAt).HasColumnName("occurred_at");
        outbox.Property(m => m.Status).HasColumnName("status").HasMaxLength(10).IsRequired();
        outbox.Property(m => m.Attempts).HasColumnName("attempts");
        outbox.Property(m => m.NextAttemptAt).HasColumnName("next_attempt_at");
        outbox.Property(m => m.LastError).HasColumnName("last_error").HasMaxLength(500);
        outbox.Property(m => m.ProcessedAt).HasColumnName("processed_at");
        outbox.HasIndex(m => new { m.NextAttemptAt, m.OccurredAt }).HasDatabaseName("ix_outbox_messages_pending_next_attempt_at")
            .HasFilter("status = 'PENDING'");

        var idempotency = modelBuilder.Entity<IdempotencyKeyEntity>();
        idempotency.ToTable("idempotency_keys");
        idempotency.HasKey(k => new { k.OwnerId, k.Key }).HasName("pk_idempotency_keys");
        idempotency.Property(k => k.OwnerId).HasColumnName("owner_id").HasMaxLength(64);
        idempotency.Property(k => k.Key).HasColumnName("idempotency_key").HasMaxLength(128);
        idempotency.Property(k => k.RequestHash).HasColumnName("request_hash").HasMaxLength(64).IsRequired();
        idempotency.Property(k => k.StatusCode).HasColumnName("status_code");
        idempotency.Property(k => k.ResponseBody).HasColumnName("response_body");
        idempotency.Property(k => k.Location).HasColumnName("location").HasMaxLength(256);
        idempotency.Property(k => k.CreatedAt).HasColumnName("created_at");
        idempotency.HasIndex(k => k.CreatedAt).HasDatabaseName("ix_idempotency_keys_created_at");
    }
}
