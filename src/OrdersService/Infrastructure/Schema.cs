using VyshMarket.BuildingBlocks.Persistence;

namespace VyshMarket.Orders.Infrastructure;

public static class Schema
{
    public const string Ddl = """
        CREATE TABLE IF NOT EXISTS orders (
            id              uuid           PRIMARY KEY,
            user_id         uuid           NOT NULL,
            amount          numeric(18, 2) NOT NULL CHECK (amount > 0),
            description     text           NOT NULL,
            status          text           NOT NULL CHECK (status IN ('NEW', 'FINISHED', 'CANCELLED')),
            failure_reason  text           NULL,
            created_at      timestamptz    NOT NULL DEFAULT now(),
            updated_at      timestamptz    NOT NULL DEFAULT now()
        );
        CREATE INDEX IF NOT EXISTS ix_orders_user ON orders (user_id, created_at DESC);
        """ + DbInitializer.OutboxDdl;
}
