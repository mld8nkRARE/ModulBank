namespace PaymentService.Infrastructure.ProviderPayment;

/// <summary>
/// Исход обращения к платёжному провайдеру.
/// </summary>
public enum ProviderSubmitStatus
{
    /// <summary>Провайдер принял платёж и назначил providerPaymentId.</summary>
    Accepted,

    /// <summary>Временная ошибка: имеет смысл повторить позже (сеть, таймаут, 503).</summary>
    Transient,

    /// <summary>Осмысленный ответ провайдера: повтор не изменит результат.</summary>
    Fatal
}

/// <summary>
/// Результат <see cref="IProviderPaymentClient.SubmitPaymentAsync"/>.
/// Клиент никогда не бросает исключение наружу после исчерпания попыток:
/// вместо этого возвращается <see cref="ProviderSubmitStatus.Transient"/>
/// с человекочитаемой причиной для диспетчера outbox.
/// </summary>
public sealed record ProviderSubmitResult(ProviderSubmitStatus Status, string? ProviderPaymentId, string Reason)
{
    public static ProviderSubmitResult Accepted(string providerPaymentId)
        => new(ProviderSubmitStatus.Accepted, providerPaymentId, "Accepted");

    public static ProviderSubmitResult Transient(string reason)
        => new(ProviderSubmitStatus.Transient, ProviderPaymentId: null, Reason: reason);

    public static ProviderSubmitResult Fatal(string reason)
        => new(ProviderSubmitStatus.Fatal, ProviderPaymentId: null, Reason: reason);
}