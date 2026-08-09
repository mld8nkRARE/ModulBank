namespace PaymentService.Infrastructure.Outbox;

/// <summary>
/// Настройки фонового диспетчера outbox (секция конфигурации
/// <see cref="SectionName"/>). Все значения имеют дефолты — приложение
/// работает и без секции.
/// </summary>
public sealed class OutboxDispatcherOptions
{
    public const string SectionName = "OutboxDispatcher";

    /// <summary>
    /// Период recovery-скана: выбираются PENDING и просроченные FAILED_RETRYABLE
    /// записи. Работает одинаково при обычной работе и сразу после старта
    /// контейнера после падения.
    /// </summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>Максимум строк, просматриваемых за один скан (claim каждой — отдельной FOR UPDATE SKIP LOCKED).</summary>
    public int BatchSize { get; set; } = 50;

    /// <summary>
    /// Grace-окно в момент остановки хоста: начатый HTTP-вызов к провайдеру
    /// успевает завершиться (до этого таймаута работа прерывается принудительно).
    /// Должен быть меньше HostOptions.ShutdownTimeout.
    /// </summary>
    public TimeSpan ShutdownGracePeriod { get; set; } = TimeSpan.FromSeconds(8);
}