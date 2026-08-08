namespace PaymentService.Domain.Outbox;

/// <summary>
/// Состояние сообщения outbox: PENDING — ждёт отправки, DISPATCHED — отправлено,
/// FAILED_RETRYABLE — исчерпаны ретраи прогона, будет подобрано периодическим опросом.
/// </summary>
public enum OutboxStatus
{
    Pending,
    Dispatched,
    FailedRetryable
}