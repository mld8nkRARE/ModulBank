using Microsoft.Extensions.DependencyInjection;
using PaymentService.Application.Metrics;
using PaymentService.Application.Operations;

namespace PaymentService.Application;

public static class ApplicationServiceCollectionExtensions
{
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        services.AddSingleton<PaymentMetrics>();

        services.AddScoped<CreateOperationHandler>();
        services.AddScoped<GetOperationHandler>();
        services.AddScoped<GetOperationEventsHandler>();
        services.AddScoped<SubmitOperationHandler>();
        services.AddScoped<ApplyReceiptHandler>();

        return services;
    }
}