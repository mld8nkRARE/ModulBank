using System.Diagnostics.Metrics;

namespace PaymentService.Application.Metrics;

/// <summary>
/// Бизнес-счётчики приложения, выставляемые в OpenTelemetry (Prometheus).
/// Имена инструментов — публичный контракт для дашбордов и алёртов, поэтому
/// они зафиксированы и не меняются при рефакторингах. Агрегат по умолчанию
/// для Counter — cumulative, Prometheus-экспортёр пишет их как *_total
/// (суффикс входит в отображаемое имя семейства).
///
/// Тэги результата не должны разрастаться произвольно: каждый Counter
/// принимает фиксированный набор строковых значений (результаты доменных
/// переходов), поэтому размерность метрики ограничена.
/// </summary>
public sealed class PaymentMetrics
{
    public const string MeterName = "PaymentService";

    private readonly Counter<long> _operationsCreated;
    private readonly Counter<long> _operationsFinalized;
    private readonly Counter<long> _providerCallAttempts;
    private readonly Counter<long> _providerRetries;
    private readonly Counter<long> _receiptsProcessed;

    public PaymentMetrics()
    {
        var meter = new Meter(MeterName);

        _operationsCreated = meter.CreateCounter<long>("operations_created_total");
        _operationsFinalized = meter.CreateCounter<long>("operations_finalized_total");
        _providerCallAttempts = meter.CreateCounter<long>("provider_call_attempts_total");
        _providerRetries = meter.CreateCounter<long>("provider_retries_total");
        _receiptsProcessed = meter.CreateCounter<long>("receipts_processed_total");
    }

    /// <summary>Успешно созданная операция (только после commit транзакции).</summary>
    public void OperationCreated() => _operationsCreated.Add(1);

    /// <summary>Операция финализирована: result = "completed" | "rejected".</summary>
    public void OperationFinalized(string result)
    {
        _operationsFinalized.Add(1, new KeyValuePair<string, object?>("result", result));
    }

    /// <summary>Один HTTP-вызов провайдера: outcome = "success" | "transient_failure".</summary>
    public void ProviderCallAttempt(string outcome)
    {
        _providerCallAttempts.Add(1, new KeyValuePair<string, object?>("outcome", outcome));
    }

    /// <summary>Запланирован ретрай провайдера (Polly OnRetry).</summary>
    public void ProviderRetryScheduled() => _providerRetries.Add(1);

    /// <summary>Обработана квитанция: outcome = applied | duplicate | late_conflict | provider_id_conflict | not_found.</summary>
    public void ReceiptProcessed(string outcome)
    {
        _receiptsProcessed.Add(1, new KeyValuePair<string, object?>("outcome", outcome));
    }
}