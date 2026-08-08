using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using PaymentService.Domain.Events;
using PaymentService.Domain.Operations;

namespace PaymentService.Infrastructure.Persistence.Configurations;

public sealed class OperationEventConfiguration : IEntityTypeConfiguration<OperationEvent>
{
    public void Configure(EntityTypeBuilder<OperationEvent> builder)
    {
        builder.ToTable("events");

        builder.HasKey(x => x.EventId);
        builder.Property(x => x.EventId)
            .HasColumnName("event_id");

        builder.Property(x => x.OperationId)
            .HasColumnName("operation_id");

        builder.HasOne(x => x.Operation).WithMany().HasForeignKey(x => x.OperationId);

        builder.Property(x => x.Type)
            .HasColumnName("type")
            .HasConversion(EnumValueConverters.Create<EventType>());

        builder.Property(x => x.FromStatus)
            .HasColumnName("from_status")
            .HasConversion(EnumValueConverters.CreateNullable<OperationStatus>());

        builder.Property(x => x.ToStatus)
            .HasColumnName("to_status")
            .HasConversion(EnumValueConverters.CreateNullable<OperationStatus>());

        builder.Property(x => x.Message)
            .HasColumnName("message");

        builder.Property(x => x.OccurredAt)
            .HasColumnName("occurred_at");
    }
}