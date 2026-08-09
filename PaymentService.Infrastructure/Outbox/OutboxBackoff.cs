namespace PaymentService.Infrastructure.Outbox;

/// <summary>
/// Алгоритм отложенного повторения outbox-записи: экспоненциальный рост от
/// базовой задержки 200 мс (множитель 2) с полным jitter 0.5–1.5 — тот же,
/// что используется в <c>HttpClientPaymentClient</c> между HTTP-попытками.
/// Расчёт повторяется на каждом прогоне диспетчера, поэтому при перезапуске
/// процесса пауза берётся заново от текущего attempt_count.
/// </summary>
internal static class OutboxBackoff
{
    private static readonly TimeSpan BaseDelay = TimeSpan.FromMilliseconds(200);

    /// <summary>Пауза перед следующей попыткой для n-й по счёту попытки (n = 1, 2, …).</summary>
    public static TimeSpan ForAttempt(int attempt)
    {
        double baseMs = BaseDelay.TotalMilliseconds * Math.Pow(2, attempt - 1);
        double jitteredMs = baseMs * (0.5 + Random.Shared.NextDouble());
        return TimeSpan.FromMilliseconds(jitteredMs);
    }

    /// <summary>
    /// Пауза между пересмотрами записи с Fatal-исходом. Повторять бессмысленно,
    /// но запись не удаляется: по истечении паузы диспетчер увидит её снова и
    /// залогирует повторившийся отказ (позволяет оператору наблюдать проблему).
    /// </summary>
    public static TimeSpan FatalReexamineInterval => TimeSpan.FromHours(24);
}