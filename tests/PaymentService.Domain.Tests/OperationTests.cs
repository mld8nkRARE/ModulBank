using PaymentService.Domain.Operations;

namespace PaymentService.Domain.Tests;

public class OperationTests
{
    private static Operation CreateOperation() =>
        Operation.Create("op-1", 100.25m, "RUB", "Тестовый платёж", new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

    [Fact]
    public void Create_InitializesAggregateInCreatedState()
    {
        var operation = CreateOperation();

        Assert.Equal("op-1", operation.OperationId);
        Assert.Equal(100.25m, operation.Amount);
        Assert.Equal("RUB", operation.Currency);
        Assert.Equal(OperationStatus.Created, operation.Status);
        Assert.Null(operation.ProviderPaymentId);
    }

    [Fact]
    public void TryStartSubmission_FromCreated_ReturnsTrueAndTransitionsToProcessing()
    {
        var operation = CreateOperation();

        bool result = operation.TryStartSubmission();

        Assert.True(result);
        Assert.Equal(OperationStatus.Processing, operation.Status);
    }

    [Fact]
    public void TryStartSubmission_WhenAlreadyProcessing_ReturnsFalseAndKeepsState()
    {
        var operation = CreateOperation();
        operation.TryStartSubmission();

        bool result = operation.TryStartSubmission();

        Assert.False(result);
        Assert.Equal(OperationStatus.Processing, operation.Status);
    }

    [Fact]
    public void TryStartSubmission_WhenCompleted_ReturnsFalseAndKeepsState()
    {
        var operation = CreateOperation();
        operation.TryStartSubmission();
        var outcome = operation.TryApplyReceipt("p-1", ReceiptResult.Success);

        bool result = operation.TryStartSubmission();

        Assert.Equal(ReceiptApplicationOutcome.Applied, outcome);
        Assert.False(result);
        Assert.Equal(OperationStatus.Completed, operation.Status);
    }

    [Fact]
    public void TrySetProviderPaymentId_WhenNotSet_ReturnsTrueAndSetsIt()
    {
        var operation = CreateOperation();

        bool result = operation.TrySetProviderPaymentId("p-1");

        Assert.True(result);
        Assert.Equal("p-1", operation.ProviderPaymentId);
    }

    [Fact]
    public void TrySetProviderPaymentId_WhenSameId_ReturnsFalseAndKeepsValue()
    {
        var operation = CreateOperation();
        operation.TrySetProviderPaymentId("p-1");

        bool result = operation.TrySetProviderPaymentId("p-1");

        Assert.False(result);
        Assert.Equal("p-1", operation.ProviderPaymentId);
    }

    [Fact]
    public void TrySetProviderPaymentId_WhenDifferentId_ThrowsConflict()
    {
        var operation = CreateOperation();
        operation.TrySetProviderPaymentId("p-1");

        var ex = Assert.Throws<ProviderPaymentIdConflictException>(() => operation.TrySetProviderPaymentId("p-2"));

        Assert.Equal("op-1", ex.OperationId);
        Assert.Equal("p-1", ex.ExistingProviderPaymentId);
        Assert.Equal("p-2", ex.IncomingProviderPaymentId);
        Assert.Equal("p-1", operation.ProviderPaymentId);
    }

    [Fact]
    public void TryApplyReceipt_EarlyReceipt_Success_SetsProviderIdAndCompletes()
    {
        var operation = CreateOperation();

        var outcome = operation.TryApplyReceipt("p-1", ReceiptResult.Success);

        Assert.Equal(ReceiptApplicationOutcome.Applied, outcome);
        Assert.Equal("p-1", operation.ProviderPaymentId);
        Assert.Equal(OperationStatus.Completed, operation.Status);
    }

    [Fact]
    public void TryApplyReceipt_EarlyReceipt_Rejected_SetsProviderIdAndRejects()
    {
        var operation = CreateOperation();

        var outcome = operation.TryApplyReceipt("p-1", ReceiptResult.Rejected);

        Assert.Equal(ReceiptApplicationOutcome.Applied, outcome);
        Assert.Equal("p-1", operation.ProviderPaymentId);
        Assert.Equal(OperationStatus.Rejected, operation.Status);
    }

    [Fact]
    public void TryApplyReceipt_Processing_Success_Completes()
    {
        var operation = CreateOperation();
        operation.TryStartSubmission();
        operation.TrySetProviderPaymentId("p-1");

        var outcome = operation.TryApplyReceipt("p-1", ReceiptResult.Success);

        Assert.Equal(ReceiptApplicationOutcome.Applied, outcome);
        Assert.Equal(OperationStatus.Completed, operation.Status);
    }

    [Fact]
    public void TryApplyReceipt_Processing_Rejected_Rejects()
    {
        var operation = CreateOperation();
        operation.TryStartSubmission();
        operation.TrySetProviderPaymentId("p-1");

        var outcome = operation.TryApplyReceipt("p-1", ReceiptResult.Rejected);

        Assert.Equal(ReceiptApplicationOutcome.Applied, outcome);
        Assert.Equal(OperationStatus.Rejected, operation.Status);
    }

    [Fact]
    public void TryApplyReceipt_Duplicate_SameFinalStatus_ReturnsDuplicateIgnored()
    {
        var operation = CreateOperation();
        operation.TryStartSubmission();
        operation.TrySetProviderPaymentId("p-1");
        operation.TryApplyReceipt("p-1", ReceiptResult.Success);

        var outcome = operation.TryApplyReceipt("p-1", ReceiptResult.Success);

        Assert.Equal(ReceiptApplicationOutcome.DuplicateIgnored, outcome);
        Assert.Equal(OperationStatus.Completed, operation.Status);
    }

    [Fact]
    public void TryApplyReceipt_Duplicate_RejectedAfterRejected_ReturnsDuplicateIgnored()
    {
        var operation = CreateOperation();
        operation.TryApplyReceipt("p-1", ReceiptResult.Rejected);

        var outcome = operation.TryApplyReceipt("p-1", ReceiptResult.Rejected);

        Assert.Equal(ReceiptApplicationOutcome.DuplicateIgnored, outcome);
        Assert.Equal(OperationStatus.Rejected, operation.Status);
    }

    [Fact]
    public void TryApplyReceipt_LateConflicting_ReturnsLateConflictIgnoredAndKeepsStatus()
    {
        var operation = CreateOperation();
        operation.TryApplyReceipt("p-1", ReceiptResult.Success);

        var outcome = operation.TryApplyReceipt("p-1", ReceiptResult.Rejected);

        Assert.Equal(ReceiptApplicationOutcome.LateConflictIgnored, outcome);
        Assert.Equal(OperationStatus.Completed, operation.Status);
    }

    [Fact]
    public void TryApplyReceipt_LateConflicting_CompletedAfterRejected_ReturnsLateConflictIgnored()
    {
        var operation = CreateOperation();
        operation.TryApplyReceipt("p-1", ReceiptResult.Rejected);

        var outcome = operation.TryApplyReceipt("p-1", ReceiptResult.Success);

        Assert.Equal(ReceiptApplicationOutcome.LateConflictIgnored, outcome);
        Assert.Equal(OperationStatus.Rejected, operation.Status);
    }

    [Fact]
    public void TryApplyReceipt_ProviderIdMismatch_ReturnsProviderIdConflictAndDoesNotChangeState()
    {
        var operation = CreateOperation();
        operation.TryStartSubmission();
        operation.TrySetProviderPaymentId("p-1");

        var outcome = operation.TryApplyReceipt("p-2", ReceiptResult.Success);

        Assert.Equal(ReceiptApplicationOutcome.ProviderIdConflict, outcome);
        Assert.Equal(OperationStatus.Processing, operation.Status);
        Assert.Equal("p-1", operation.ProviderPaymentId);
    }
}