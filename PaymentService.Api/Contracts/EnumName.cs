using System.Text.RegularExpressions;

namespace PaymentService.Api.Contracts;

/// <summary>
/// Формат enum-имен в JSON-контракте: UPPER_SNAKE_CASE (CREATED,
/// PROVIDER_ACCEPTED, FAILED_RETRYABLE и т.д.) — как в схеме БД.
/// </summary>
internal static partial class EnumName
{
    private static readonly Regex WordBoundary = new("(?<=[a-z0-9])(?=[A-Z])", RegexOptions.Compiled);

    public static string ToSnapshot(Enum value)
    {
        return WordBoundary.Replace(value.ToString(), "_").ToUpperInvariant();
    }
}