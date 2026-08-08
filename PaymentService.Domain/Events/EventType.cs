namespace PaymentService.Domain.Events;

/// <summary>
/// Типы событий операции, пишутся в таблицу events.
/// </summary>
public enum EventType
{
    /// <summary>Операция создана (Created).</summary>
    Created,

    /// <summary>Операция переведена в Processing: создана запись outbox с намерением отправить.</summary>
    SubmitRequested,

    /// <summary>Провайдер принял платёж: получен providerPaymentId.</summary>
    ProviderAccepted,

    /// <summary>Квитанция о успехе применена: операция переведена в Completed.</summary>
    Completed,

    /// <summary>Квитанция об отказе применена: операция переведена в Rejected.</summary>
    Rejected,

    /// <summary>Поздняя конфликтующая квитанция проигнорирована.</summary>
    ReceiptIgnored
}