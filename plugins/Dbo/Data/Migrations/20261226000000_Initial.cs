using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using NetPress.Data;

namespace NetPress.Plugins.Dbo.Data.Migrations;

/// <summary>SQLite、PostgreSQL、MySQL 共用的 NP-DBO 初始迁移。</summary>
[DbContext(typeof(DboDbContext))]
[Migration("20261226000000_Initial")]
internal sealed class Initial : Migration
{
    private const string Prefix = DboIds.TablePrefix;

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        var runsTable = Prefix + "cleanup_runs";
        migrationBuilder.CreateTable(
            name: runsTable,
            columns: table => new
            {
                id = table.Column<long>(nullable: false),
                trigger = table.Column<string>(maxLength: 20, nullable: false),
                actor = table.Column<string>(maxLength: 128, nullable: false),
                kind = table.Column<string>(maxLength: 20, nullable: false),
                summary_json = table.Column<string>(type: migrationBuilder.Json(), nullable: false),
                total_affected = table.Column<long>(nullable: false, defaultValue: 0L),
                reclaimed_bytes = table.Column<long>(nullable: true),
                duration_ms = table.Column<int>(nullable: false, defaultValue: 0),
                status = table.Column<string>(maxLength: 20, nullable: false),
                error_message = table.Column<string>(maxLength: 1000, nullable: true),
                created_at = table.Column<DateTime>(type: migrationBuilder.Timestamp(), nullable: false),
            },
            constraints: table => table.PrimaryKey($"pk_{runsTable}", x => x.id));
        migrationBuilder.AddIdentity(runsTable, "id");
        migrationBuilder.CreateIndex($"ix_{runsTable}_created_at", runsTable, "created_at");

        var queriesTable = Prefix + "saved_queries";
        migrationBuilder.CreateTable(
            name: queriesTable,
            columns: table => new
            {
                id = table.Column<long>(nullable: false),
                name = table.Column<string>(maxLength: 120, nullable: false),
                sql = table.Column<string>(type: migrationBuilder.Text(), nullable: false),
                description = table.Column<string>(maxLength: 500, nullable: true),
                created_by = table.Column<string>(maxLength: 128, nullable: false),
                created_at = table.Column<DateTime>(type: migrationBuilder.Timestamp(), nullable: false),
                updated_at = table.Column<DateTime>(type: migrationBuilder.Timestamp(), nullable: false),
            },
            constraints: table => table.PrimaryKey($"pk_{queriesTable}", x => x.id));
        migrationBuilder.AddIdentity(queriesTable, "id");
        migrationBuilder.CreateIndex($"ix_{queriesTable}_updated_at", queriesTable, "updated_at");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.DropTable(Prefix + "saved_queries");
        migrationBuilder.DropTable(Prefix + "cleanup_runs");
    }
}
