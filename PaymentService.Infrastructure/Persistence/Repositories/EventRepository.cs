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
}