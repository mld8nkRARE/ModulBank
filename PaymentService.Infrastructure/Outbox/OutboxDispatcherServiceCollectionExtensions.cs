using System.Threading.Channels;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace PaymentService.Infrastructure.Outbox;

/// <summary>
/// Регистрация фонового диспетчера outbox: настройки из секции
/// "OutboxDispatcher", канал быстрого пути (после успешного submit) и
/// сам <see cref="OutboxDispatcherService"/> как hosted service.
/// </summary>
public static class OutboxDispatcherServiceCollectionExtensions
{
    public static IServiceCollection AddOutboxDispatcher(
        this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<OutboxDispatcherOptions>(
            configuration.GetSection(OutboxDispatcherOptions.SectionName));

        // Канал немедленной подачи в диспетчер: после успешного commit submit
        // эндпоинта сюда пишется operationId. TryWrite не блокирует: при полном
        // канале запись отбрасывается — recovery-скан всё равно подберёт
        // PENDING-запись из БД.
        services.AddSingleton(_ => Channel.CreateBounded<string>(
            new BoundedChannelOptions(1024)
            {
                FullMode = BoundedChannelFullMode.DropWrite,
                SingleReader = true,
                SingleWriter = false
            }));

        services.AddHostedService<OutboxDispatcherService>();

        return services;
    }
}