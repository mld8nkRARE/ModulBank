# Payment Idempotency Service

Сервис проводит платёжную операцию через внешний `provider-simulator` и гарантирует:
**одной операции соответствует ровно один платёж провайдера**, а финальный статус
определяется только callback-квитанцией — при повторах, конкурентных запросах,
потерянных HTTP-ответах и перезапусках.

Стек: .NET 10 (ASP.NET Core Minimal API), PostgreSQL, EF Core, Polly, Serilog,
OpenTelemetry (метрики в Prometheus-формате), xUnit + Testcontainers.

## Быстрый старт

Требуется Docker с поддержкой Compose v2. Образ provider-simulator публичный,
`docker login` не нужен.

```bash
docker compose up --build --wait
```

`--wait` дожидается готовности всех сервисов (healthcheck'и). Проверка:

```bash
curl http://localhost:8080/health
# {"status":"healthy"}
```

Сервисы:

| Сервис              | Порт | Назначение                                    |
|---------------------|------|-----------------------------------------------|
| candidate-service   | 8080 | API платёжной системы                         |
| provider-simulator  | 8081 | Эмулятор внешнего провайдера (callback-ками)  |
| postgres            | 5432 | Постоянное хранилище (внутри compose-сети)    |

## Обязательный API

| Метод | Маршрут                          | Успешный статус | Назначение |
|-------|----------------------------------|-----------------|------------|
| GET   | `/health`                        | 200             | Готовность |
| POST  | `/operations`                   | 201    | Создание операции |
| POST  | `/operations/{id}/submit`       | 202 или 200 | Надёжно запланировать отправку |
| POST  | `/receipts`                     | 204    | Принять callback-квитанцию |
| GET   | `/operations/{id}`              | 200    | Текущее состояние |
| GET   | `/operations/{id}/events`       | 200    | История переходов |

## Сквозной сценарий (реальные ответы)

### 1. Создание операции

```bash
curl -i -X POST http://localhost:8080/operations \
  -H "Content-Type: application/json" \
  -d '{"operationId":"op-readme-1","amount":"1000.00","currency":"RUB","description":"Плата за заказ"}'
```

```text
HTTP/1.1 201 Created
{"operationId":"op-readme-1","amount":1000.00,"currency":"RUB","description":"Оплата заказа","status":"CREATED","providerPaymentId":null}
```

### 2. Отправка (submit)

```bash
curl -i -X POST http://localhost:8080/operations/op-readme-1/submit \
  -H "Content-Type: application/json"
```

```text
HTTP/1.1 202 Accepted
{"operationId":"op-readme-1","amount":1000.00,"currency":"RUB","description":"Оплата заказа","status":"PROCESSING","providerPaymentId":null}
```

Submit атомарно сохраняет намерение в outbox и переводит операцию в `PROCESSING`.
Внешний вызов и callback выполняются автоматически фоновым диспетчером —
дополнительных действий не требуется.

### 3. Состояние после callback

По истечении пары секунд провайдер присылает callback-квитанцию:

```bash
curl http://localhost:8080/operations/op-readme-1
```

```text
HTTP/1.1 200 OK
{"operationId":"op-readme-1","amount":1000.00,"currency":"RUB","description":"Оплата заказа","status":"COMPLETED","providerPaymentId":"dd5e3372-da6e-43b5-aa79-12bcea3f7079"}
```

### 4. История событий

```bash
curl http://localhost:8080/operations/op-readme-1/events
```

```json
[
  {"eventId":1,"type":"CREATED","fromStatus":null,"toStatus":"CREATED","message":"Operation created","occurredAt":"2026-08-09T14:13:41.63529+00:00"},
  {"eventId":2,"type":"SUBMIT_REQUESTED","fromStatus":"CREATED","toStatus":"PROCESSING","message":"Submit requested; outbox message queued.","occurredAt":"2026-08-09T14:13:41.78908+00:00"},
  {"eventId":3,"type":"PROVIDER_ACCEPTED","fromStatus":"PROCESSING","toStatus":"PROCESSING","message":"Provider accepted payment; providerPaymentId = dd5e3372-da6e-43b5-aa79-12bcea3f7079","occurredAt":"2026-08-09T14:13:41.896265+00:00"},
  {"eventId":4,"type":"COMPLETED","fromStatus":"PROCESSING","toStatus":"COMPLETED","message":"Receipt applied: result=COMPLETED","occurredAt":"2026-08-09T14:13:42.388007+00:00"}
]
```

### 5. Аудит: ровно один платёж

Внутренний аудит провайдера (строки `payment accepted` с `replay:false`):

```bash
docker logs $(docker compose ps -q provider-simulator) | grep 'payment accepted' | grep 'op-readme-1'
```

```text
{"time":"2026-08-09T14:13:41.879164148Z","level":"INFO","msg":"payment accepted","operationId":"op-readme-1","providerPaymentId":"dd5e3372-da6e-43b5-aa79-12bcea3f7079","correlationId":"op-readme-1","replay":false}
```

Для операции `op-readme-1` такая строка ровно одна.

## Конкурентные submit

Пять параллельных `submit` одной операции — ровно один создаёт намерение (202),
остальные повторно используют сохранённое состояние (200), платежей создаётся
один:

```bash
seq 1 5 | xargs -P 5 -I {} curl -s -o /dev/null -w "%{http_code}\n" \
  -X POST http://localhost:8080/operations/op-readme-2/submit
```

```text
202
200
200
200
200
```

```bash
curl http://localhost:8080/operations/op-readme-2
# {"operationId":"op-readme-2","amount":500.00,"currency":"RUB","status":"COMPLETED","providerPaymentId":"695f2aba-..."}
```

## Восстановление после перезапуска

Намерение хранится в PostgreSQL до внешнего вызова; после перезапуска диспетчер
автоматически продолжает `PROCESSING`-операции с тем же `Idempotency-Key`:

```bash
curl -i -X POST http://localhost:8080/operations/op-readme-3/submit -H "Content-Type: application/json"   # 202
docker compose restart candidate-service        # рестарт в процессе обработки
curl http://localhost:8080/operations/op-readme-3   # -> COMPLETED через несколько секунд
curl http://localhost:8080/operations/op-readme-3/events
```

```text
[..., {"eventId":11,"type":"PROVIDER_ACCEPTED",...},
 {"eventId":12,"type":"COMPLETED","fromStatus":"PROCESSING","toStatus":"COMPLETED",
  "message":"Receipt applied: result=COMPLETED","occurredAt":"..."}]
```

Мы проверяли: рестарт контейнера посреди обработки не создаёт второй платёж
(аудит `payment accepted` для операции остаётся единичным), операция доходит до
`COMPLETED`.

## Архитектура (кратко)

- **Transactional Outbox**: `submit` в одной транзакции записывает `PROCESSING` +
  строку `outbox_messages`; внешний вызов провайдера происходит после commit,
  фоновым диспетчером.
- **Пессимистичная блокировка** (`FOR UPDATE`) строки операции в каждой
  транзакции — ровно один создатель намерения при гонке; блокировка не держится
  на время HTTP-вызова провайдера (квитанция может прийти раньше ответа).
- **Callbacks**: применяются одной транзакцией; повторная квитанция — 204 без
  нового перехода; конфликтная/запоздалая — `RECEIPT_IGNORED`; чужой
  `providerPaymentId` — 409.
- **Восстановление**: диспетчер сканирует `PENDING`/`FAILED_RETRYABLE` строки
  после рестарта; ретраи к провайдеру с фиксированным `Idempotency-Key` и
  экспоненциальным backoff + jitter.

Код идемпотентности: `PaymentService.Infrastructure/Outbox/OutboxDispatcherService.cs`
и `PaymentService.Application/Operations/`.

## Переменные окружения

| Переменная | Назначение | По умолчанию |
|---|---|---|
| `PROVIDER_URL` | Базовый адрес provider-simulator | `http://provider-simulator:8081` |
| `CALLBACK_URL` | Куда провайдер шлёт квитанции (переменная симулятора) | `http://candidate-service:8080/receipts` |
| `ConnectionStrings__Payments` | Строка подключения к PostgreSQL | `Host=postgres;Port=5432;Database=payments;Username=payments;Password=payments` |
| `ASPNETCORE_URLS` | Порт входа API | `http://+:8080` |

## Метрики и логи

```bash
curl -s http://localhost:8080/metrics | grep -E 'payment|outbox'
# outbox_backlog_size{otel_scope_name="PaymentService"} 0
# outbox_oldest_pending_age_seconds{otel_scope_name="PaymentService"} 0
# operations_finalized_total{otel_scope_name="PaymentService",result="completed"} 1
# receipts_processed_total{otel_scope_name="PaymentService",outcome="applied"} 1
docker compose logs -f candidate-service        # структурированные JSON-логи
```

## Тесты

```bash
# Unit/integration: Domain и Api — без Docker; Infrastructure использует
# Testcontainers Postgres (нужен Docker)
dotnet test PaymentService.sln

# End-to-end против настоящего provider-simulator (поднимает compose-стек
# целиком; требуются Docker и доступ к реестру образов)
dotnet test tests/PaymentService.EndToEndTests
```