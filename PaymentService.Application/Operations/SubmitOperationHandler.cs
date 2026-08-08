using System.Text.Json;
using PaymentService.Application.Repositories;
using PaymentService.Domain.Events;
using PaymentService.Domain.Operations;
using PaymentService.Domain.Outbox;

namespace PaymentService.Application.Operations;

/// <summary>Исход обработки submit-запроса.</summary>
public enum SubmitOutcomeKind
{
    /// <summary>Операция не найдена — HTTP 404.</summary>
    NotFound,

    /// <summary>Операция уже не в CREATED — повторный submit, HTTP 200.</summary>
    AlreadyProcessed,

    /// <summary>Переход создан: outbox-запись + событие + PROCESSING, HTTP 202.</summary>
    Submitted
}

public sealed record SubmitResult(SubmitOutcomeKind Kind, OperationDto Operation);

/// <summary>
/// Обработка POST /operations/{id}/submit строго по алгоритму (Промт 0, п.1):
/// одна транзакция БД — SELECT ... FOR UPDATE строки operations, ветвление по
/// текущему статусу, вставка в outbox_messages + событие + смена статуса, commit.
/// Пессимистичная блокировка строки делает ровно один конкурентный submit
/// победителем; остальные после её освобождения видят уже не CREATED.
/// </summary>
public sealed class SubmitOperationHandler
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly IOperationRepository _operations;
    private readonly IOutboxRepository _outbox;
    private readonly IEventRepository _events;

    public SubmitOperationHandler(
        IUnitOfWork unitOfWork,
        IOperationRepository operations,
        IOutboxRepository outbox,
        IEventRepository events)
    {
        _unitOfWork = unitOfWork;
        _operations = operations;
        _outbox = outbox;
        _events = events;
    }

    public async Task<SubmitResult> HandleAsync(string operationId, CancellationToken cancellationToken = default)
    {
        await using var transaction = await _unitOfWork.BeginTransactionAsync(cancellationToken);

        var operation = await _operations.GetForUpdateAsync(operationId, cancellationToken);
        if (operation is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return new SubmitResult(SubmitOutcomeKind.NotFound, null!);
        }

        if (!operation.TryStartSubmission())
        {
            // Статус уже PROCESSING/COMPLETED/REJECTED: повторный submit не ошибка,
            // новая outbox-запись не создаётся — отдаём текущее состояние.
            await transaction.RollbackAsync(cancellationToken);
            return new SubmitResult(SubmitOutcomeKind.AlreadyProcessed, ToDto(operation));
        }

        var now = DateTimeOffset.UtcNow;
        string payload = JsonSerializer.Serialize(new
        {
            type = "submit",
            operationId = operation.OperationId,
            amount = operation.Amount,
            currency = operation.Currency,
            description = operation.Description,
            submittedAt = now
        });

        await _outbox.AddAsync(new OutboxMessage(
                operationId,
                idempotencyKey: operationId,
                payload,
                now),
            cancellationToken);

        await _events.AppendAsync(new OperationEvent(
                operationId,
                EventType.SubmitRequested,
                fromStatus: OperationStatus.Created,
                toStatus: OperationStatus.Processing,
                message: "Submit requested; outbox message queued.",
                occurredAt: now),
            cancellationToken);

        await _unitOfWork.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return new SubmitResult(SubmitOutcomeKind.Submitted, ToDto(operation));
    }

    private static OperationDto ToDto(Operation operation)
    {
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