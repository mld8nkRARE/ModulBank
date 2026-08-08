namespace PaymentService.Application.Operations;

public sealed record CreateOperationCommand(
    string OperationId,
    decimal Amount,
    string Currency,
    string? Description);