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

    public async Task<IReadOnlyList<string>> GetDueOperationIdsAsync(
        int limit, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        // Только идентификаторы due-строк; сама блокировка строки выполняется
        // отдельным claim'ом GetForUpdateByOperationIdAsync, чтобы между сканом
        // и claim'ом можно было проверить сторожевой словарь диспетчера.
        // Столбец-скаляр обязан называться value (требование EF Core).
        string sql = """
            SELECT operation_id AS value
            FROM outbox_messages
            WHERE status = 'PENDING'
               OR (status = 'FAILED_RETRYABLE' AND next_attempt_at <= {0})
            ORDER BY created_at, id
            LIMIT {1}
            """;

        return await _dbContext.Database
            .SqlQueryRaw<string>(sql, now, limit)
            .ToListAsync(cancellationToken);
    }

    public async Task<OutboxMessage?> GetForUpdateByOperationIdAsync(
        string operationId, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        if (_dbContext.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException(
                "OutboxRepository.GetForUpdateByOperationIdAsync requires an already-open transaction " +
                "so that the row stays locked until the dispatcher commits the dispatch result.");
        }

        FormattableString sql = $"""
            SELECT * FROM outbox_messages
            WHERE operation_id = {operationId}
              AND (status = 'PENDING' OR (status = 'FAILED_RETRYABLE' AND next_attempt_at <= {now}))
            LIMIT 1
            FOR UPDATE SKIP LOCKED
            """;

        return await _dbContext.OutboxMessages
            .FromSqlInterpolated(sql)
            .FirstOrDefaultAsync(cancellationToken);
    }
}