using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LineGuard.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// Engine-level append-only guard for AuditLogs, in addition to the least-privilege grants in
    /// deploy/postgres/least-privilege.sql. Any UPDATE, DELETE or TRUNCATE raises an exception.
    /// </summary>
    public partial class AuditLogAppendOnlyGuard : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                CREATE OR REPLACE FUNCTION lineguard_audit_append_only() RETURNS trigger
                LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION 'AuditLogs is append-only (% blocked)', TG_OP
                        USING ERRCODE = 'insufficient_privilege';
                END;
                $$;

                CREATE TRIGGER trg_auditlogs_no_update_delete
                    BEFORE UPDATE OR DELETE ON "AuditLogs"
                    FOR EACH ROW EXECUTE FUNCTION lineguard_audit_append_only();

                CREATE TRIGGER trg_auditlogs_no_truncate
                    BEFORE TRUNCATE ON "AuditLogs"
                    FOR EACH STATEMENT EXECUTE FUNCTION lineguard_audit_append_only();
                """);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER IF EXISTS trg_auditlogs_no_truncate ON "AuditLogs";
                DROP TRIGGER IF EXISTS trg_auditlogs_no_update_delete ON "AuditLogs";
                DROP FUNCTION IF EXISTS lineguard_audit_append_only();
                """);
        }
    }
}
