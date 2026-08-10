using System.Text.Json;
using PaymentService.Api.Contracts;
using PaymentService.Application.Operations;
using PaymentService.Domain.Operations;
using Serilog.Context;

namespace PaymentService.Api.Endpoints;

/// <summary>
/// Callback-квитанции провайдера: единственный источник финального статуса
/// операции (COMPLETED/REJECTED). Повторные/запоздалые/конфликтные квитанции
/// обрабатываются идемпотентно в ApplyReceiptHandler.
/// </summary>
public static class ReceiptsEndpoints
{
    public static IEndpointRouteBuilder MapReceiptsEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGroup("/receipts").MapPost(string.Empty, ApplyReceiptAsync);

        return app;
    }

    private static async Task<IResult> ApplyReceiptAsync(
        ReceiptRequest request,
        ApplyReceiptHandler handler,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        string? validationError = ValidateReceiptRequest(request);
        if (validationError is not null)
        {
            return Results.BadRequest(new { message = validationError });
        }

        var result = request.Result switch
        {
            "COMPLETED" => ReceiptResult.Success,
            _ => ReceiptResult.Rejected
        };

        // /receipts также без operationId в маршруте: помещаем в LogContext,
        // чтобы логи обработки квитанции несли идентификатор операции.
        using (LogContext.PushProperty("OperationId", request.OperationId!.Trim()))
        {
            var outcome = await handler.HandleAsync(
                request.OperationId!.Trim(),
                request.ProviderPaymentId!.Trim(),
                result,
                cancellationToken);

            switch (outcome.Kind)
            {
                case ApplyReceiptOutcomeKind.NotFound:
                    // Неизвестная операция: провайдер не должен слать по ней квитанции.
                    // Логируем warning с полным телом квитанции для расследования.
                    loggerFactory.CreateLogger("ReceiptsEndpoint").LogWarning(
                        "Receipt for unknown operation ignored: {ReceiptBody}",
                        JsonSerializer.Serialize(request));
                    return Results.NotFound(new { message = $"Operation '{request.OperationId}' was not found." });

                case ApplyReceiptOutcomeKind.ProviderIdConflict:
                    // Рассинхронизация с провайдером: сигнальный error в лог.
                    loggerFactory.CreateLogger("ReceiptsEndpoint").LogError(
                        "Receipt providerPaymentId mismatch: operationId={OperationId} existing={Existing} received={Received}",
                        request.OperationId, outcome.Operation.ProviderPaymentId, request.ProviderPaymentId);
                    return Results.Conflict(new
                    {
                        message = $"Receipt providerPaymentId '{request.ProviderPaymentId}' does not match operation '{request.OperationId}'."
                    });

                case ApplyReceiptOutcomeKind.Applied:
                case ApplyReceiptOutcomeKind.DuplicateIgnored:
                case ApplyReceiptOutcomeKind.LateConflictIgnored:
                    return Results.NoContent();

                default:
                    return Results.StatusCode(StatusCodes.Status500InternalServerError);
            }
        }
    }

    private static string? ValidateReceiptRequest(ReceiptRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.ProviderPaymentId))
        {
            return "providerPaymentId is required and must be a non-empty string.";
        }

        if (string.IsNullOrWhiteSpace(request.OperationId))
        {
            return "operationId is required and must be a non-empty string.";
        }

        if (!string.Equals(request.Result, "COMPLETED", StringComparison.Ordinal) &&
            !string.Equals(request.Result, "REJECTED", StringComparison.Ordinal))
        {
            return "result must be either 'COMPLETED' or 'REJECTED'.";
        }

        return null;
    }
}