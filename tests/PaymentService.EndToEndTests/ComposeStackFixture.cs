using System.Diagnostics;
using Xunit;

namespace PaymentService.EndToEndTests;

/// <summary>
/// Поднимает ПОЛНЫЙ docker-compose стек (candidate-service + реальный
/// provider-simulator + postgres) один раз на весь набор e2e-тестов.
///
/// У Testcontainers для .NET нет официального модуля Docker Compose
/// (issue testcontainers-dotnet#122 открыт с 2019 года) — поэтому дергаем
/// `docker compose` напрямую через CLI:
///   InitializeAsync -> up --build --wait (healthcheck-синхронизация)
///   DisposeAsync    -> down -v (полный сброс volume)
///
/// Требует Docker CLI на машине прогона тестов.
/// </summary>
[CollectionDefinition(nameof(ComposeStackCollection))]
public sealed class ComposeStackCollection : ICollectionFixture<ComposeStackFixture>
{
}

public sealed class ComposeStackFixture : IAsyncLifetime
{
    /// <summary>Базовый URL сервиса кандидата с хоста (порт публикуется в compose).</summary>
    public const string CandidateBaseUrl = "http://localhost:8080";

    /// <summary>Базовый URL provider-simulator с хоста.</summary>
    public const string ProviderBaseUrl = "http://localhost:8081";

    private static readonly string ComposeFile = FindComposeFile();

    public async Task InitializeAsync()
    {
        // --wait ждёт healthcheck'и (candidate-service: curl /health,
        // postgres: pg_isready) с таймаутом 180 с.
        try
        {
            await RunComposeAsync("up --build --wait --wait-timeout 180");
        }
        catch (InvalidOperationException)
        {
            // Офлайн-окружение без пула mcr.microsoft.com: rebuild невозможен,
            // но стек уже существует (образы закэшированы) — поднимаем как есть.
            await RunComposeAsync("up --wait --wait-timeout 180");
        }
    }

    public Task DisposeAsync()
    {
        return RunComposeAsync("down -v");
    }

    /// <summary>Перезапуск контейнера candidate-service (имитация падения во время обработки).</summary>
    public static Task RestartCandidateAsync() => RunComposeAsync("restart candidate-service");

    /// <summary>Остановка provider-simulator (имитация недоступности внешнего провайдера).</summary>
    public static Task StopProviderAsync() => RunComposeAsync("stop provider-simulator");

    /// <summary>Возобновление provider-simulator.</summary>
    public static Task StartProviderAsync() => RunComposeAsync("start provider-simulator");

    /// <summary>
    /// Аудит симулятора по логам (у образа нет публичного API статистики):
    /// количество строк "payment accepted" с данным operationId.
    /// Непустой результат должен быть ровно 1 — ни одного повторного платежа.
    /// </summary>
    public static async Task<int> CountProviderAcceptedAsync(string operationId)
    {
        string containerId = (await RunComposeAsync("ps -q provider-simulator")).Trim();
        if (string.IsNullOrEmpty(containerId))
        {
            return 0;
        }

        string logs = await RunDockerLogsAsync(containerId);
        return logs
            .Split('\n')
            .Count(line =>
                line.Contains("payment accepted", StringComparison.Ordinal)
                && line.Contains($"\"operationId\":\"{operationId}\"", StringComparison.Ordinal));
    }

    /// <summary>
    /// `docker logs` без shell-редиректа: Process.Start не запускает shell,
    /// поэтому "2>&1" в Arguments передавалась бы docker CLI как литеральный
    /// аргумент и ломала его. Оба потока (stdout + stderr) читаются явно через
    /// RedirectStandardOutput/RedirectStandardError и склеиваются — парсеру
    /// безразлично, в какой поток симулятор пишет свои строки лога.
    /// </summary>
    private static async Task<string> RunDockerLogsAsync(string containerId)
    {
        var psi = new ProcessStartInfo("docker", $"logs {containerId}")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };

        using var process = Process.Start(psi)!;
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        string stdout = await stdoutTask;
        string stderr = await stderrTask;
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"docker logs {containerId} failed: {stderr}");
        }

        return stdout + stderr;
    }

    /// <summary>Выполняет docker compose -f ... с переданными аргументами, возвращает stdout.</summary>
    private static Task<string> RunComposeAsync(string arguments) =>
        RunDockerAsync($"compose -f \"{ComposeFile}\" {arguments}");

    private static async Task<string> RunDockerAsync(string arguments)
    {
        var psi = new ProcessStartInfo("docker", arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };

        using var process = Process.Start(psi)!;
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        string stdout = await stdoutTask;
        string stderr = await stderrTask;
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"docker {arguments} failed: {stderr}");
        }

        return stdout;
    }

    private static string FindComposeFile()
    {
        // Решение может собираться/запускаться из любой папки: ищем корень
        // репозитория по маркеру compose.yaml (корневой уровень решения).
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            string candidate = Path.Combine(directory.FullName, "compose.yaml");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException(
            "compose.yaml не найден: e2e-тесты должны запускаться из склонированного репозитория решения.");
    }
}