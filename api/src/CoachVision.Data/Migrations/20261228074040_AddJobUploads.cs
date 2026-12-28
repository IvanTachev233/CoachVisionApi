using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoachVision.Data.Migrations
{
    /// <summary>
    /// V3b: what creating and reading a job through the API needs on <c>jobs</c>: the declared
    /// video and its upload URL, the idempotency key with the hash of its request, the stored
    /// video, the plate that was used, and how many marked analyses were spent.
    ///
    /// Only columns, a check and an index on a table that already has row-level security and a
    /// table-wide grant for the run-time role, so it needs neither here. Every column is nullable
    /// or has a default: the API version before this one keeps working on the new schema, which
    /// is why this is applied before the deploy.
    /// </summary>
    public partial class AddJobUploads : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "idempotency_key",
                table: "jobs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "marks_used",
                table: "jobs",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "plate",
                table: "jobs",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "rendition",
                table: "jobs",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<byte[]>(
                name: "request_hash",
                table: "jobs",
                type: "bytea",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "upload_content_type",
                table: "jobs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "upload_expires_at",
                table: "jobs",
                type: "timestamptz",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "upload_mode",
                table: "jobs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "upload_session_url",
                table: "jobs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "upload_size_bytes",
                table: "jobs",
                type: "bigint",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_jobs_tenant_id_idempotency_key",
                table: "jobs",
                columns: new[] { "tenant_id", "idempotency_key" },
                unique: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_jobs_marks_used",
                table: "jobs",
                sql: "marks_used BETWEEN 0 AND 3");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_jobs_tenant_id_idempotency_key",
                table: "jobs");

            migrationBuilder.DropCheckConstraint(
                name: "CK_jobs_marks_used",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "idempotency_key",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "marks_used",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "plate",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "rendition",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "request_hash",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "upload_content_type",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "upload_expires_at",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "upload_mode",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "upload_session_url",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "upload_size_bytes",
                table: "jobs");
        }
    }
}
