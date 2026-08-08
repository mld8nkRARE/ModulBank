using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PaymentService.Application.Repositories;
using PaymentService.Infrastructure.Persistence.Repositories;

namespace PaymentService.Infrastructure.Persistence;

public static class PersistenceServiceCollectionExtensions
{
    public static IServiceCollection AddPaymentPersistence(
        this IServiceCollection services, string connectionString)
    {
        services.AddDbContext<PaymentDbContext>(options => options.UseNpgsql(connectionString));

        services.AddScoped<IUnitOfWork, UnitOfWork>();
        services.AddScoped<IOperationRepository, OperationRepository>();
        services.AddScoped<IOutboxRepository, OutboxRepository>();
        services.AddScoped<IEventRepository, EventRepository>();

        return services;
    }
}