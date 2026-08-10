using Microsoft.EntityFrameworkCore;
using PaymentService.Infrastructure.Persistence;

namespace PaymentService.Api.Endpoints;

/// <summary>
/// Готовность сервиса: /health проверяет фактическое подключение к PostgreSQL
/// (SELECT 1 с таймаутом 2 секунды). Сам маршрут регистрируется без
/// аутентификации и входа в compose healthcheck.
/// </summary>
public static class HealthEndpoints
{
    public static IEndpointRouteBuilder MapHealthEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGroup("/health").MapGet(string.Empty, HealthAsync);

        return app;
    }

    private static async Task<IResult> HealthAsync(
        PaymentDbContext dbContext,
        CancellationToken requestAborted)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(2));

        try
        {
            var connection = dbContext.Database.GetDbConnection();
            await connection.OpenAsync(timeoutCts.Token);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT 1";
            await command.ExecuteScalarAsync(timeoutCts.Token);
            await connection.CloseAsync();
            return Results.Ok(new { status = "healthy" });
        }
        catch (OperationCanceledException)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
    }
}