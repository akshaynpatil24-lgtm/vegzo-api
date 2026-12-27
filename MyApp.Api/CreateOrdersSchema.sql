ALTER TABLE dbo."Orders"
    ADD COLUMN IF NOT EXISTS "IdempotencyKey" VARCHAR(64),
    ADD COLUMN IF NOT EXISTS "OrderStatus" VARCHAR(30) NOT NULL DEFAULT 'Placed',
    ADD COLUMN IF NOT EXISTS "PaymentMethod" VARCHAR(50)
        NOT NULL DEFAULT 'Cash/UPI on delivery',
    ADD COLUMN IF NOT EXISTS "PaymentStatus" VARCHAR(30)
        NOT NULL DEFAULT 'Pending',
    ADD COLUMN IF NOT EXISTS "HandlingCharge" NUMERIC(12, 2)
        NOT NULL DEFAULT 0;

CREATE UNIQUE INDEX IF NOT EXISTS "UX_Orders_UserId_IdempotencyKey"
    ON dbo."Orders" ("UserId", "IdempotencyKey")
    WHERE "IdempotencyKey" IS NOT NULL;

CREATE UNIQUE INDEX IF NOT EXISTS "UX_Orders_OrderNumber"
    ON dbo."Orders" ("OrderNumber");

CREATE INDEX IF NOT EXISTS "IX_Orders_UserId_OrderedAt"
    ON dbo."Orders" ("UserId", "OrderedAt" DESC);

CREATE INDEX IF NOT EXISTS "IX_OrderItems_OrderId"
    ON dbo."OrderItems" ("OrderId");
