using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoachVision.Data.Migrations
{
    /// <summary>
    /// V2b: where a tenant's webhooks go and what signs them (<c>webhook_endpoints</c>), the events
    /// and how far each delivery got (<c>webhook_deliveries</c>), both tenant-owned tables under
    /// row-level security like every other, and <c>tenants_with_due_work</c> for the timer.
    ///
    /// <c>tenants_with_due_work</c> is the second deliberate way past row security, beside
    /// <c>lookup_api_key_by_hash</c> (AddTenantIsolation, whose class comment says what it takes):
    /// the timer has no tenant to scope to until it knows which ones have something due. It returns
    /// their ids and nothing about what is due; the work is then done in each tenant's own scope.
    /// The cut-off times come from the caller, so that they stay in one place
    /// (<c>JobStore.UploadGrace</c>, <c>JobStore.StalledAfter</c>).
    ///
    /// Only adds to the schema, so the API version before this one keeps working on it. Must run as
    /// the migrator identity, as AddTenantIsolation.
    /// </summary>
    public partial class AddWebhooks : Migration
    {
        // Kept as a literal, the same as the other migrations: an applied migration's SQL is
        // never edited.
        private const string RuntimeRole = "vision_api_runtime";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "webhook_deliveries",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    job_id = table.Column<string>(type: "text", nullable: false),
                    type = table.Column<string>(type: "text", nullable: false),
                    body = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamptz", nullable: false),
                    attempts = table.Column<int>(type: "integer", nullable: false),
                    next_attempt_at = table.Column<DateTime>(type: "timestamptz", nullable: false),
                    delivered_at = table.Column<DateTime>(type: "timestamptz", nullable: true),
                    gave_up_at = table.Column<DateTime>(type: "timestamptz", nullable: true),
                    last_status = table.Column<int>(type: "integer", nullable: true),
                    last_error = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_webhook_deliveries", x => x.id);
                    table.CheckConstraint("CK_webhook_deliveries_type", "type IN ('job.completed', 'job.failed')");
                    table.ForeignKey(
                        name: "FK_webhook_deliveries_jobs_tenant_id_job_id",
                        columns: x => new { x.tenant_id, x.job_id },
                        principalTable: "jobs",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "webhook_endpoints",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    url = table.Column<string>(type: "text", nullable: false),
                    secret = table.Column<string>(type: "text", nullable: false),
                    next_secret = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamptz", nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamptz", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_webhook_endpoints", x => x.tenant_id);
                    table.CheckConstraint("CK_webhook_endpoints_url", "url LIKE 'https://%'");
                    table.ForeignKey(
                        name: "FK_webhook_endpoints_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_jobs_updated_at",
                table: "jobs",
                column: "updated_at",
                filter: "status IN ('queued', 'processing')");

            migrationBuilder.CreateIndex(
                name: "IX_jobs_upload_expires_at",
                table: "jobs",
                column: "upload_expires_at",
                filter: "status = 'awaiting_upload'");

            migrationBuilder.CreateIndex(
                name: "IX_webhook_deliveries_tenant_id_job_id",
                table: "webhook_deliveries",
                columns: new[] { "tenant_id", "job_id" });

            migrationBuilder.CreateIndex(
                name: "IX_webhook_deliveries_tenant_id_next_attempt_at",
                table: "webhook_deliveries",
                columns: new[] { "tenant_id", "next_attempt_at" },
                filter: "delivered_at IS NULL AND gave_up_at IS NULL");

            foreach (var table in new[] { "webhook_endpoints", "webhook_deliveries" })
            {
                migrationBuilder.Sql($"GRANT SELECT, INSERT, UPDATE, DELETE ON {table} TO {RuntimeRole};");
                migrationBuilder.Sql($"ALTER TABLE {table} ENABLE ROW LEVEL SECURITY;");
                migrationBuilder.Sql($"ALTER TABLE {table} FORCE ROW LEVEL SECURITY;");
                migrationBuilder.Sql($"""
                    CREATE POLICY tenant_isolation ON {table}
                        USING (tenant_id = app_current_tenant_id())
                        WITH CHECK (tenant_id = app_current_tenant_id());
                    """);
            }

            migrationBuilder.Sql("""
                CREATE FUNCTION tenants_with_due_work(p_now timestamptz, p_overdue_since timestamptz, p_stalled_since timestamptz)
                RETURNS TABLE(tenant_id uuid)
                LANGUAGE sql STABLE SECURITY DEFINER SET search_path = public, pg_temp AS $$
                    SELECT j.tenant_id FROM jobs j
                    WHERE j.status = 'awaiting_upload' AND j.upload_expires_at < p_overdue_since
                    UNION
                    SELECT j.tenant_id FROM jobs j
                    WHERE j.status IN ('queued', 'processing') AND j.updated_at < p_stalled_since
                    UNION
                    SELECT d.tenant_id FROM webhook_deliveries d JOIN webhook_endpoints e ON e.tenant_id = d.tenant_id
                    WHERE d.delivered_at IS NULL AND d.gave_up_at IS NULL AND d.next_attempt_at <= p_now
                $$;
                """);
            migrationBuilder.Sql("REVOKE ALL ON FUNCTION tenants_with_due_work(timestamptz, timestamptz, timestamptz) FROM PUBLIC;");
            migrationBuilder.Sql($"GRANT EXECUTE ON FUNCTION tenants_with_due_work(timestamptz, timestamptz, timestamptz) TO {RuntimeRole};");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The tables take their policies and grants along.
            migrationBuilder.Sql("DROP FUNCTION IF EXISTS tenants_with_due_work(timestamptz, timestamptz, timestamptz);");

            migrationBuilder.DropTable(
                name: "webhook_deliveries");

            migrationBuilder.DropTable(
                name: "webhook_endpoints");

            migrationBuilder.DropIndex(
                name: "IX_jobs_updated_at",
                table: "jobs");

            migrationBuilder.DropIndex(
                name: "IX_jobs_upload_expires_at",
                table: "jobs");
        }
    }
}
