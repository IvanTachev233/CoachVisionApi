using CoachVision.Data.Webhooks;
using CoachVision.TestSupport;
using Npgsql;

namespace CoachVision.Data.Tests;

/// <summary>
/// <c>tenants_with_due_work</c> is the timer's one look across tenants: these tests prove it finds
/// the tenants the timer has something to do for, and gives away nothing but their ids.
/// </summary>
[Collection(VisionDbCollection.Name)]
public sealed class DueWorkTests(VisionPostgresFixture fixture)
{
    private static readonly DateTime Now = new(2026, 12, 29, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("an overdue upload", true)]
    [InlineData("an upload still in its grace", false)]
    [InlineData("a stalled queued job", true)]
    [InlineData("a stalled processing job", true)]
    [InlineData("a job being worked on", false)]
    [InlineData("a job that ended long ago", false)]
    [InlineData("a due event", true)]
    [InlineData("an event due later", false)]
    [InlineData("a delivered event", false)]
    [InlineData("an event given up", false)]
    [InlineData("a due event but no webhook", false)]
    public async Task Exactly_the_tenants_with_something_due_are_found(string has, bool found)
    {
        await using var migrator = await fixture.OpenMigratorConnectionAsync();
        var tenantId = Guid.NewGuid();
        await ExecuteAsync(migrator, $"INSERT INTO tenants (id, name, created_at) VALUES ('{tenantId}', 'tenant', now())");
        var (status, minutesAgo) = has switch
        {
            "an overdue upload" => ("awaiting_upload", 11),
            "an upload still in its grace" => ("awaiting_upload", 9),
            "a stalled queued job" => ("queued", 181),
            "a stalled processing job" => ("processing", 181),
            "a job being worked on" => ("processing", 179),
            _ => ("completed", 600),
        };
        var at = Now.AddMinutes(-minutesAgo).ToString("O");
        var jobId = $"job_{Guid.NewGuid():N}"[..30];
        await ExecuteAsync(migrator, $"""
            INSERT INTO jobs (id, tenant_id, status, schema_version, lift, features, subject_id, training_allowed, created_at, updated_at, upload_expires_at)
            VALUES ('{jobId}', '{tenantId}', '{status}', '1.0', 'squat', ARRAY['velocity'], 'sub_1', false, '{at}', '{at}', '{at}')
            """);
        if (has != "a due event but no webhook")
        {
            await ExecuteAsync(migrator, $"INSERT INTO webhook_endpoints (tenant_id, url, secret, created_at, updated_at) VALUES ('{tenantId}', 'https://tenant.invalid/', 'whsec_test', now(), now())");
        }

        if (has.Contains("event", StringComparison.Ordinal))
        {
            var (next, delivered, gaveUp) = has switch
            {
                "an event due later" => (Now.AddSeconds(1), "NULL", "NULL"),
                "a delivered event" => (Now, "now()", "NULL"),
                "an event given up" => (Now, "NULL", "now()"),
                _ => (Now, "NULL", "NULL"),
            };
            await ExecuteAsync(migrator, $"""
                INSERT INTO webhook_deliveries (id, tenant_id, job_id, type, body, created_at, attempts, next_attempt_at, delivered_at, gave_up_at)
                VALUES ('{jobId.Replace("job_", "evt_", StringComparison.Ordinal)}', '{tenantId}', '{jobId}', 'job.completed', '{"{}"}', now(), 0, '{next:O}', {delivered}, {gaveUp})
                """);
        }

        using var db = VisionPostgresFixture.CreateContext(fixture.RuntimeConnectionString);
        var tenants = await DueWork.TenantsAsync(db, Now, TestContext.Current.CancellationToken);

        Assert.Equal(found ? 1 : 0, tenants.Count(id => id == tenantId));
    }

    [Fact]
    public async Task The_function_returns_tenant_ids_and_nothing_else()
    {
        await using var runtime = await fixture.OpenRuntimeConnectionAsync();
        await using var command = runtime.CreateCommand();
        command.CommandText = "SELECT * FROM tenants_with_due_work(now(), now(), now())";
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["tenant_id"], Enumerable.Range(0, reader.FieldCount).Select(reader.GetName));
        Assert.Equal(typeof(Guid), reader.GetFieldType(0));
    }

    [Fact]
    public async Task Public_has_no_execute_on_the_function()
    {
        await using var migrator = await fixture.OpenMigratorConnectionAsync();
        await using var command = migrator.CreateCommand();
        command.CommandText = "SELECT has_function_privilege('public', 'tenants_with_due_work(timestamptz, timestamptz, timestamptz)', 'EXECUTE')";

        Assert.False((bool)(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken))!);
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>It runs as the owner of the tables: a caller's temporary table must never stand in for one.</summary>
    [Fact]
    public async Task The_look_searches_temporary_tables_last()
    {
        await using var admin = new NpgsqlConnection(fixture.MigratorConnectionString);
        await admin.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = admin.CreateCommand();
        command.CommandText = "SELECT array_to_string(proconfig, ';') FROM pg_proc WHERE proname = 'tenants_with_due_work'";
        Assert.Equal("search_path=public, pg_temp", await command.ExecuteScalarAsync(TestContext.Current.CancellationToken));
    }
}
