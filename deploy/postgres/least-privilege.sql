-- LineGuard MES — PostgreSQL least-privilege setup (PRD §3.5)
--
-- Two roles:
--   lineguard_owner : owns the schema, runs EF Core migrations (CI/CD or DBA only).
--   lineguard_app   : used by the API at runtime. SELECT/INSERT/UPDATE on operational tables,
--                     SELECT/INSERT only on "AuditLogs", no DELETE anywhere, no DDL.
--
-- Run as a superuser. Passwords are supplied via psql variables, never stored in this file:
--   psql -v owner_password="'...'" -v app_password="'...'" -f least-privilege.sql

CREATE ROLE lineguard_owner LOGIN PASSWORD :owner_password;
CREATE ROLE lineguard_app   LOGIN PASSWORD :app_password;

CREATE DATABASE lineguard OWNER lineguard_owner;
\connect lineguard

REVOKE ALL ON SCHEMA public FROM PUBLIC;
GRANT USAGE, CREATE ON SCHEMA public TO lineguard_owner;
GRANT USAGE ON SCHEMA public TO lineguard_app;

-- ---- Run migrations now, as lineguard_owner: ----
--   LINEGUARD_MIGRATIONS_CONNECTION="Host=...;Database=lineguard;Username=lineguard_owner;Password=..." \
--   dotnet ef database update -p src/LineGuard.Infrastructure -s src/LineGuard.Infrastructure
-- ---- then grant runtime privileges (re-run after each migration that adds tables): ----

SET ROLE lineguard_owner;

GRANT SELECT, INSERT, UPDATE ON
    "Users", "RefreshTokens", "Machines", "SensorLogs", "Products",
    "ProductionBatches", "QcInspections", "DowntimeLogs", "AlertEvents"
TO lineguard_app;

-- Data Protection key ring (only used with DataProtection:PersistToDatabase=true).
GRANT SELECT, INSERT ON "DataProtectionKeys" TO lineguard_app;

-- Only needed with Simulator:SensorLogRetentionHours > 0 (raw telemetry purge). Never on operational tables.
-- GRANT DELETE ON "SensorLogs" TO lineguard_app;

-- Audit trail: append-only at the engine level.
GRANT SELECT, INSERT ON "AuditLogs" TO lineguard_app;
REVOKE UPDATE, DELETE, TRUNCATE ON "AuditLogs" FROM lineguard_app;

-- Identity sequences (SensorLogs.Id).
GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA public TO lineguard_app;

-- EF migrations history is read-only for the app.
GRANT SELECT ON "__EFMigrationsHistory" TO lineguard_app;

RESET ROLE;

-- Enforce encrypted connections for the app role in pg_hba.conf, e.g.:
--   hostssl lineguard lineguard_app 10.0.0.0/8 scram-sha-256
