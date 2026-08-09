using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using PaymentService.Domain.Outbox;

namespace PaymentService.Infrastructure.Persistence.Configurations;

public sealed class OutboxMessageConfiguration : IEntityTypeConfiguration<OutboxMessage>
{
    public void Configure(EntityTypeBuilder<OutboxMessage> builder)
    {
        builder.ToTable("outbox_messages",
            table => table.HasCheckConstraint(
                "ck_outbox_messages_status",
                "\"status\" IN ('PENDING', 'DISPATCHED', 'FAILED_RETRYABLE')"));

        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id)
            .HasColumnName("id");

        builder.Property(x => x.OperationId)
            .HasColumnName("operation_id");

        builder.HasOne(x => x.Operation).WithMany().HasForeignKey(x => x.OperationId);

        builder.Property(x => x.IdempotencyKey)
            .HasColumnName("idempotency_key");

        builder.Property(x => x.Payload)
            .HasColumnName("payload")
            .HasColumnType("jsonb");

        builder.Property(x => x.Status)
            .HasColumnName("status")
            .HasConversion(EnumValueConverters.Create<OutboxStatus>());

        builder.Property(x => x.AttemptCount)
            .HasColumnName("attempt_count");

        builder.Property(x => x.NextAttemptAt)
            .HasColumnName("next_attempt_at");

        builder.Property(x => x.CreatedAt)
            .HasColumnName("created_at");

        builder.Property(x => x.DispatchedAt)
            .HasColumnName("dispatched_at");

        // Точка доступа к диспетчеризации — опрос due-записей диспетчером:
        // WHERE status = 'PENDING' OR (status = 'FAILED_RETRYABLE' AND
        // next_attempt_at <= now). Композитный индекс ускоряет этот скан при
        // растущей таблице (кардинальность FAILED_RETRYABLE намного выше, чем
        // PENDING, поэтому статус идёт первым).
        builder.HasIndex(x => new { x.Status, x.NextAttemptAt })
            .HasDatabaseName("IX_outbox_messages_status_next_attempt_at");
    }
}