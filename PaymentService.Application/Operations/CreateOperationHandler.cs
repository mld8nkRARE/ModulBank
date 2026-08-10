using PaymentService.Application.Metrics;
using PaymentService.Application.Repositories;
using PaymentService.Domain.Events;
using PaymentService.Domain.Operations;

namespace PaymentService.Application.Operations;

/// <summary>
/// Создание операции в статусе CREATED: доменная фабрика, сохранение и
/// событие CREATED — всё в одной транзакции.
/// </summary>
public sealed class CreateOperationHandler
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly IOperationRepository _operations;
    private readonly IEventRepository _events;
    private readonly PaymentMetrics _metrics;

    public CreateOperationHandler(
        IUnitOfWork unitOfWork,
        IOperationRepository operations,
        IEventRepository events,
        PaymentMetrics metrics)
    {
        _unitOfWork = unitOfWork;
        _operations = operations;
        _events = events;
        _metrics = metrics;
    }

    public async Task<OperationDto> HandleAsync(CreateOperationCommand command, CancellationToken cancellationToken = default)
    {
        await using var transaction = await _unitOfWork.BeginTransactionAsync(cancellationToken);

        var existing = await _operations.GetByIdAsync(command.OperationId, cancellationToken);
        if (existing is not null)
        {
            await transaction.RollbackAsync(cancellationToken);
            throw new OperationAlreadyExistsException(command.OperationId);
        }

        var operation = Operation.Create(
            command.OperationId,
            command.Amount,
            command.Currency,
            command.Description,
            DateTimeOffset.UtcNow);

        await _operations.AddAsync(operation, cancellationToken);
        await _events.AppendAsync(
            new OperationEvent(
                operation.OperationId,
                EventType.Created,
                fromStatus: null,
                toStatus: OperationStatus.Created,
                message: "Operation created",
                occurredAt: DateTimeOffset.UtcNow),
            cancellationToken);

        await _unitOfWork.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        _metrics.OperationCreated();

        return new OperationDto(
            operation.OperationId,
            operation.Amount,
            operation.Currency,
            operation.Description,
            operation.Status,
            operation.ProviderPaymentId,
            operation.CreatedAt,
            operation.UpdatedAt);
    }
}