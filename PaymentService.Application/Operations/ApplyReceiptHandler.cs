using PaymentService.Application.Metrics;
using PaymentService.Application.Repositories;
using PaymentService.Domain.Events;
using PaymentService.Domain.Operations;

namespace PaymentService.Application.Operations;

/// <summary>Исход обработки квитанции провайдера (POST /receipts).</summary>
public enum ApplyReceiptOutcomeKind
{
    /// <summary>Операция не найдена — HTTP 404.</summary>
    NotFound,

    /// <summary>Квитанция применена, операция финализирована — HTTP 204.</summary>
    Applied,

    /// <summary>Повтор идентичной квитанции, изменений нет — HTTP 204.</summary>
    DuplicateIgnored,

    /// <summary>Поздняя противоположная квитанция, статус не меняется — HTTP 204.</summary>
    LateConflictIgnored,

    /// <summary>Квитанция для другого providerPaymentId — HTTP 409.</summary>
    ProviderIdConflict
}

public sealed record ApplyReceiptResult(ApplyReceiptOutcomeKind Kind, OperationDto Operation);

/// <summary>
/// Обработка POST /receipts строго по алгоритму (Промт 0, п.4): вся логика
/// выполняется внутри одной транзакции с SELECT ... FOR UPDATE на строку
/// operations, чтобы чтение статуса и его изменение не разбивались на два
/// раунд-трипа и не гонялись с диспетчером outbox или параллельной квитанцией.
///
/// Ветвление по текущему состоянию:
///  - providerPaymentId ещё не задан — ранняя квитанция: проставляем его
///    из квитанции и финализируем;
///  - providerPaymentId задан и не совпадает — rollback + ProviderIdConflict (409),
///    сигнал рассинхронизации с провайдером;
///  - статус уже финальный, результат совпадает — commit без изменений (204),
///    событие НЕ дублируется;
///  - статус уже финальный, результат противоположный — событие ReceiptIgnored
///    с пояснением конфликта, статус не меняется (204);
///  - статус CREATED или PROCESSING — переход в COMPLETED/REJECTED по result
///    с событием (fromStatus -> toStatus) (204).
///
/// Переход возможен и напрямую из CREATED — штатный случай «квитанция пришла
/// раньше HTTP-ответа провайдера». Согласовано с логикой диспетчера outbox
/// (Промт 6): если квитанция обогнала диспетчера и уже выставила
/// providerPaymentId, диспетчер при своём Accepted-ответе увидит его
/// установленным и не будет перезаписывать.
/// </summary>
public sealed class ApplyReceiptHandler
{
    private const string SuccessResultName = "COMPLETED";
    private const string RejectedResultName = "REJECTED";

    private readonly IUnitOfWork _unitOfWork;
    private readonly IOperationRepository _operations;
    private readonly IEventRepository _events;
    private readonly PaymentMetrics _metrics;

    public ApplyReceiptHandler(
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

    /// <param name="receiptResult">Результат квитанции: Success (COMPLETED) или Rejected (REJECTED).</param>
    public async Task<ApplyReceiptResult> HandleAsync(
        string operationId,
        string providerPaymentId,
        ReceiptResult receiptResult,
        CancellationToken cancellationToken = default)
    {
        await using var transaction = await _unitOfWork.BeginTransactionAsync(cancellationToken);

        var operation = await _operations.GetForUpdateAsync(operationId, cancellationToken);
        if (operation is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            _metrics.ReceiptProcessed("not_found");
            return new ApplyReceiptResult(ApplyReceiptOutcomeKind.NotFound, null!);
        }

        OperationStatus fromStatus = operation.Status;
        ReceiptApplicationOutcome outcome = operation.TryApplyReceipt(providerPaymentId, receiptResult);

        switch (outcome)
        {
            case ReceiptApplicationOutcome.Applied:
                await _events.AppendAsync(new OperationEvent(
                    operation.OperationId,
                    OperationEventType(receiptResult),
                    fromStatus: fromStatus,
                    toStatus: operation.Status,
                    message: $"Receipt applied: result={ResultName(receiptResult)}",
                    occurredAt: DateTimeOffset.UtcNow),
                    cancellationToken);
                break;

            case ReceiptApplicationOutcome.DuplicateIgnored:
                // Повторная идентичная квитанция: commit без изменений, событие
                // не дублируется (прямое требование задания).
                break;

            case ReceiptApplicationOutcome.LateConflictIgnored:
                await _events.AppendAsync(new OperationEvent(
                    operation.OperationId,
                    EventType.ReceiptIgnored,
                    fromStatus: operation.Status,
                    toStatus: operation.Status,
                    message: $"Late conflicting receipt ignored: current={StatusName(operation.Status)}, received={ResultName(receiptResult)}",
                    occurredAt: DateTimeOffset.UtcNow),
                    cancellationToken);
                break;

            case ReceiptApplicationOutcome.ProviderIdConflict:
                // Рассинхронизация с провайдером: откат, ничего не меняем.
                await transaction.RollbackAsync(cancellationToken);
                _metrics.ReceiptProcessed("provider_id_conflict");
                return new ApplyReceiptResult(ApplyReceiptOutcomeKind.ProviderIdConflict, ToDto(operation));

            default:
                throw new InvalidOperationException($"Unknown receipt outcome: {outcome}");
        }

        await _unitOfWork.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        ApplyReceiptOutcomeKind kind =
            outcome == ReceiptApplicationOutcome.Applied
                ? ApplyReceiptOutcomeKind.Applied
                : outcome == ReceiptApplicationOutcome.DuplicateIgnored
                    ? ApplyReceiptOutcomeKind.DuplicateIgnored
                    : ApplyReceiptOutcomeKind.LateConflictIgnored;

        if (kind == ApplyReceiptOutcomeKind.Applied)
        {
            _metrics.OperationFinalized(ResultName(receiptResult).ToLowerInvariant());
            _metrics.ReceiptProcessed("applied");
        }
        else
        {
            _metrics.ReceiptProcessed(
                kind == ApplyReceiptOutcomeKind.DuplicateIgnored ? "duplicate" : "late_conflict");
        }

        return new ApplyReceiptResult(kind, ToDto(operation));
    }

    private static EventType OperationEventType(ReceiptResult result)
    {
        return result == ReceiptResult.Success ? EventType.Completed : EventType.Rejected;
    }

    private static string ResultName(ReceiptResult result)
    {
        return result == ReceiptResult.Success ? SuccessResultName : RejectedResultName;
    }

    private static string StatusName(OperationStatus status)
    {
        return status switch
        {
            OperationStatus.Created => "CREATED",
            OperationStatus.Processing => "PROCESSING",
            OperationStatus.Completed => "COMPLETED",
            OperationStatus.Rejected => "REJECTED",
            _ => status.ToString().ToUpperInvariant()
        };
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