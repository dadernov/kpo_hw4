using VyshMarket.BuildingBlocks.Persistence;

namespace VyshMarket.Payments.Infrastructure;

public static class Schema
{
    public const string Ddl = """
        CREATE TABLE IF NOT EXISTS accounts (
            id          uuid           PRIMARY KEY,
            user_id     uuid           NOT NULL UNIQUE,           -- у пользователя не более одного счёта
            balance     numeric(18, 2) NOT NULL DEFAULT 0 CHECK (balance >= 0),
            version     bigint         NOT NULL DEFAULT 0,        -- для Compare-and-Swap
            created_at  timestamptz    NOT NULL DEFAULT now(),
            updated_at  timestamptz    NOT NULL DEFAULT now()
        );

        -- Журнал операций (цепочка транзакций по счёту): позволяет восстановить и проверить баланс.
        CREATE TABLE IF NOT EXISTS account_operations (
            id               uuid           PRIMARY KEY,
            account_id       uuid           NOT NULL REFERENCES accounts (id),
            kind             text           NOT NULL CHECK (kind IN ('TOP_UP', 'WITHDRAWAL')),
            amount           numeric(18, 2) NOT NULL,              -- со знаком: +пополнение, -списание
            balance_after    numeric(18, 2) NOT NULL,
            order_id         uuid           NULL UNIQUE,           -- не более одного списания на заказ (страховка на уровне БД)
            idempotency_key  text           NULL,
            created_at       timestamptz    NOT NULL DEFAULT now()
        );
        CREATE UNIQUE INDEX IF NOT EXISTS ux_account_operations_idempotency
            ON account_operations (account_id, idempotency_key) WHERE idempotency_key IS NOT NULL;
        CREATE INDEX IF NOT EXISTS ix_account_operations_account ON account_operations (account_id, created_at);

        -- Решение по оплате заказа. PK = order_id: бизнес-ключ идемпотентности (exactly-once списание).
        CREATE TABLE IF NOT EXISTS payments (
            order_id        uuid           PRIMARY KEY,
            user_id         uuid           NOT NULL,
            amount          numeric(18, 2) NOT NULL,
            status          text           NOT NULL CHECK (status IN ('PROCESSING', 'SUCCEEDED', 'FAILED')),
            failure_reason  text           NULL,
            created_at      timestamptz    NOT NULL DEFAULT now(),
            processed_at    timestamptz    NULL
        );

        -- Transactional Inbox: PK = message_id — дубль сообщения физически не вставится второй раз.
        CREATE TABLE IF NOT EXISTS inbox_messages (
            message_id       uuid        PRIMARY KEY,
            type             text        NOT NULL,
            payload          jsonb       NOT NULL,
            received_at      timestamptz NOT NULL DEFAULT now(),
            processed_at     timestamptz NULL,
            attempts         int         NOT NULL DEFAULT 0,
            next_attempt_at  timestamptz NOT NULL DEFAULT now(),
            last_error       text        NULL
        );
        CREATE INDEX IF NOT EXISTS ix_inbox_pending ON inbox_messages (next_attempt_at) WHERE processed_at IS NULL;
        """ + DbInitializer.OutboxDdl;
}
