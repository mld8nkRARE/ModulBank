using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace PaymentService.Infrastructure.Persistence;

internal static class EnumValueConverters
{
    /// <summary>
    /// Enum -> строку в БД с верхним регистром как в схеме: PENDING, DISPATCHED,
    /// FAILED_RETRYABLE, CREATED, PROCESSING ... Конвертит по camel-case
    /// имени enum-значения в UPPER_SNAKE_CASE.
    /// </summary>
    public static ValueConverter<TEnum, string> Create<TEnum>() where TEnum : struct, Enum
    {
        return new ValueConverter<TEnum, string>(
            value => ToDatabaseName(value),
            value => ConvertFrom<TEnum>(value));
    }

    public static ValueConverter<TEnum?, string?> CreateNullable<TEnum>() where TEnum : struct, Enum
    {
        return new ValueConverter<TEnum?, string?>(
            value => value == null ? null : ToDatabaseName(value.Value),
            value => value == null ? null : ConvertFrom<TEnum>(value));
    }

    private static string ToDatabaseName<TEnum>(TEnum value) where TEnum : struct, Enum
    {
        // FailedRetryable -> FAILED_RETRYABLE, ProviderAccepted -> PROVIDER_ACCEPTED
        return Regex.Replace(value.ToString(), "(?<!^)([A-Z])", "_$1").ToUpperInvariant();
    }

    private static TEnum ConvertFrom<TEnum>(string value) where TEnum : struct, Enum
    {
        return (TEnum)Enum.Parse(typeof(TEnum), value, ignoreCase: true);
    }
}