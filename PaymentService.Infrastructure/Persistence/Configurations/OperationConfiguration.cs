using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using PaymentService.Domain.Operations;

namespace PaymentService.Infrastructure.Persistence.Configurations;

public sealed class OperationConfiguration : IEntityTypeConfiguration<Operation>
{
    public void Configure(EntityTypeBuilder<Operation> builder)
    {
        builder.ToTable("operations");

        builder.HasKey(o => o.OperationId);
        builder.Property(o => o.OperationId)
            .HasColumnName("operation_id");

        builder.Property(o => o.Amount)
            .HasColumnName("amount")
            .HasPrecision(18, 2);

        builder.Property(o => o.Currency)
            .HasColumnName("currency");

        builder.Property(o => o.Description)
            .HasColumnName("description");

        builder.Property(o => o.Status)
            .HasColumnName("status")
            .HasConversion(EnumValueConverters.Create<OperationStatus>());

        builder.Property(o => o.ProviderPaymentId)
            .HasColumnName("provider_payment_id");

        builder.Property(o => o.CreatedAt)
            .HasColumnName("created_at");

        builder.Property(o => o.UpdatedAt)
            .HasColumnName("updated_at");

        // Строевой инвариант: один providerPaymentId не может относиться к двум
        // операциям (unique partial index).
        builder.HasIndex(o => o.ProviderPaymentId)
            .IsUnique()
            .HasFilter("\"provider_payment_id\" IS NOT NULL")
            .HasDatabaseName("ix_operations_provider_payment_id");
    }
}