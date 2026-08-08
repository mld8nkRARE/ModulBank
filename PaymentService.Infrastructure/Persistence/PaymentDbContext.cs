using Microsoft.EntityFrameworkCore;
using PaymentService.Domain.Events;
using PaymentService.Domain.Operations;
using PaymentService.Domain.Outbox;

namespace PaymentService.Infrastructure.Persistence;

/// <summary>
/// Единственный источник истины: PostgreSQL. Схема версионируется EF Core
/// миграциями; EnsureCreated не используется.
/// </summary>
public sealed class PaymentDbContext : DbContext
{
    public PaymentDbContext(DbContextOptions<PaymentDbContext> options)
        : base(options)
    {
    }

    public DbSet<Operation> Operations => Set<Operation>();

    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    public DbSet<OperationEvent> Events => Set<OperationEvent>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(PaymentDbContext).Assembly);
    }
}