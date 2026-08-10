using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using PaymentService.Api.Contracts;
using PaymentService.Application.Operations;
using PaymentService.Domain.Operations;
using Serilog.Context;

namespace PaymentService.Api.Endpoints;

/// <summary>
/// Маршруты операций: создание, submit, текущее состояние и история событий.
/// Логика переходов находится в хендлерах Application-слоя; здесь — только
/// привязка HTTP-контракта (валидация, статус-коды, маппинг в OperationResponse).
/// </summary>
public static class OperationsEndpoints
{
    public static IEndpointRouteBuilder MapOperationsEndpoints(this IEndpointRouteBuilder app)
    {
        RouteGroupBuilder operations = app.MapGroup("/operations");

        operations.MapPost(string.Empty, CreateOperationAsync);
        operations.MapPost("{operationId}/submit", SubmitOperationAsync);
        operations.MapGet("{operationId}", GetOperationAsync);
        operations.MapGet("{operationId}/events", GetOperationEventsAsync);

        return app;
    }

    private static async Task<IResult> CreateOperationAsync(
        CreateOperationRequest request,
        CreateOperationHandler handler,
        CancellationToken cancellationToken)
    {
        string? validationError = ValidateCreateRequest(request);
        if (validationError is not null)
        {
            return Results.BadRequest(new { message = validationError });
        }

        // /operations не имеет operationId в маршруте — он приходит в теле:
        // кладём его в LogContext до разбора (middleware берёт его только из route).
        using (LogContext.PushProperty("OperationId", request.OperationId!.Trim()))
        {
            try
            {
                var operationDto = await handler.HandleAsync(new CreateOperationCommand(
                    request.OperationId!.Trim(),
                    decimal.Parse(request.Amount!, CultureInfo.InvariantCulture),
                    request.Currency!.Trim(),
                    string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim()),
                    cancellationToken);

                return Results.Created(
                    $"/operations/{operationDto.OperationId}",
                    OperationResponse.FromDto(operationDto));
            }
            catch (OperationAlreadyExistsException ex)
            {
                return Results.Conflict(new { message = ex.Message });
            }
            catch (ProviderPaymentIdConflictException ex)
            {
                return Results.Conflict(new { message = ex.Message });
            }
        }
    }

    private static async Task<IResult> SubmitOperationAsync(
        string operationId,
        SubmitOperationHandler handler,
        Channel<string> submitChannel,
        CancellationToken cancellationToken)
    {
        var result = await handler.HandleAsync(operationId, cancellationToken);

        switch (result.Kind)
        {
            case SubmitOutcomeKind.NotFound:
                return Results.NotFound(new { message = $"Operation '{operationId}' was not found." });

            case SubmitOutcomeKind.AlreadyProcessed:
                return Results.Ok(OperationResponse.FromDto(result.Operation));

            case SubmitOutcomeKind.Submitted:
                // Уведомление диспетчера выполняется ПОСЛЕ commit (вне транзакции).
                // TryWrite не блокирует: при полном канале запись отбрасывается —
                // recovery-скан всё равно подберёт PENDING-запись из БД.
                submitChannel.Writer.TryWrite(operationId);
                return Results.Accepted(
                    $"/operations/{operationId}",
                    OperationResponse.FromDto(result.Operation));

            default:
                return Results.StatusCode(StatusCodes.Status500InternalServerError);
        }
    }

    private static async Task<IResult> GetOperationAsync(
        string operationId,
        GetOperationHandler handler,
        CancellationToken cancellationToken)
    {
        var operation = await handler.HandleAsync(operationId, cancellationToken);
        return operation is null
            ? Results.NotFound(new { message = $"Operation '{operationId}' was not found." })
            : Results.Json(OperationResponse.FromDto(operation));
    }

    private static async Task<IResult> GetOperationEventsAsync(
        string operationId,
        GetOperationEventsHandler handler,
        CancellationToken cancellationToken)
    {
        var events = await handler.HandleAsync(operationId, cancellationToken);
        return events is null
            ? Results.NotFound(new { message = $"Operation '{operationId}' was not found." })
            : Results.Json(events.Select(OperationEventResponse.FromDomain));
    }

    private static string? ValidateCreateRequest(CreateOperationRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.OperationId))
        {
            return "operationId is required and must be a non-empty string.";
        }

        if (string.IsNullOrWhiteSpace(request.Amount) ||
            !Regex.IsMatch(request.Amount, @"^\d+(\.\d{1,2})?$"))
        {
            return "amount must be a decimal string in the format ^\\d+(\\.\\d{1,2})?$.";
        }

        if (!decimal.TryParse(request.Amount, CultureInfo.InvariantCulture, out decimal amount) ||
            amount <= 0)
        {
            return "amount must be greater than zero.";
        }

        if (!string.Equals(request.Currency, "RUB", StringComparison.Ordinal))
        {
            return "currency must be exactly 'RUB'.";
        }

        return null;
    }
}