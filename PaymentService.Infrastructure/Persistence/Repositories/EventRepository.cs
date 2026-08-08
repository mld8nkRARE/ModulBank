using Microsoft.EntityFrameworkCore;
using PaymentService.Application.Repositories;
using PaymentService.Domain.Events;

namespace PaymentService.Infrastructure.Persistence.Repositories;

public sealed class EventRepository : IEventRepository
{
    private readonly PaymentDbContext _dbContext;

    public EventRepository(PaymentDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    public Task AppendAsync(OperationEvent operationEvent, CancellationToken cancellationToken = default)
    {
        _dbContext.Events.Add(operationEvent);
        return Task.CompletedTask;
    }

    public async Task<IReadOnlyList<OperationEvent>> GetByOperationIdAsync(string operationId, CancellationToken cancellationToken = default)
    {
        return await _dbContext.Events
            .Where(e => e.OperationId == operationId)
            .OrderBy(e => e.OccurredAt)
            .ThenBy(e => e.EventId)
            .ToListAsync(cancellationToken);
    }
}