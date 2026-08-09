namespace PaymentService.Infrastructure.ProviderPayment;

/// <summary>
/// HTTP-клиент к платёжному провайдеру. Контракт:
/// доставка одного платежа ровно с одним Idempotency-Key = operationId,
/// тело и заголовки идентичны на всех попытках, ретраи только после
/// инфраструктурных сбоев и HTTP 503.
/// </summary>
public interface IProviderPaymentClient
{
    /// <summary>
    /// Отправляет платёж провайдеру с внутренними ретраями. Возвращает
    /// Accepted (с providerPaymentId), либо Transient (повторить позже)
    /// или Fatal (повтор бессмыслен) — исключений наверх не бросает.
    /// </summary>
    Task<ProviderSubmitResult> SubmitPaymentAsync(
        string operationId,
        decimal amount,
        string currency,
        CancellationToken cancellationToken = default);
}