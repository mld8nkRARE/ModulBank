using Microsoft.EntityFrameworkCore;
using PaymentService.Application.Repositories;
using PaymentService.Domain.Outbox;

namespace PaymentService.Infrastructure.Persistence.Repositories;

public sealed class OutboxRepository : IOutboxRepository
{
    private readonly PaymentDbContext _dbContext;

    public OutboxRepository(PaymentDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    public Task AddAsync(OutboxMessage message, CancellationToken cancellationToken = default)
    {
        _dbContext.OutboxMessages.Add(message);
        return Task.CompletedTask;
    }

    public async Task<IReadOnlyList<OutboxMessage>> GetDueForDispatchAsync(
        int limit, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        if (_dbContext.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException(
                "OutboxRepository.GetDueForDispatchAsync requires an already-open transaction " +
                "so that FOR UPDATE SKIP LOCKED rows are reserved for the dispatcher worker.");
        }

        FormattableString sql = $"""
            SELECT * FROM outbox_messages
            WHERE status = 'PENDING'
               OR (status = 'FAILED_RETRYABLE' AND next_attempt_at <= {now})
            ORDER BY created_at, id
            LIMIT {limit}
            FOR UPDATE SKIP LOCKED
            """;

        return await _dbContext.OutboxMessages.FromSqlInterpolated(sql).ToListAsync(cancellationToken);
    }
}