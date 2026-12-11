using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Dcms.Shared.Data.Migrations.Sites
{
    /// <inheritdoc />
    public partial class UniqueSiteKeys : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // A key twice in one environment: the oldest site keeps it, each other gets the key with
            // a suffix of its own id (still at most 64 characters), so it goes on as a site of its own.
            migrationBuilder.Sql("""
                WITH twice AS (
                    SELECT "Id", row_number() OVER (PARTITION BY "TenantId", "EnvironmentId", "EnvironmentKey" ORDER BY "CreatedAt", "Id") AS n
                    FROM sites.sites WHERE "EnvironmentKey" IS NOT NULL)
                UPDATE sites.sites s
                SET "EnvironmentKey" = left(s."EnvironmentKey", 55) || '-' || substr(md5(s."Id"::text), 1, 8)
                FROM twice WHERE twice."Id" = s."Id" AND twice.n > 1;
                """);

            migrationBuilder.DropIndex(
                name: "IX_sites_TenantId_EnvironmentKey",
                schema: "sites",
                table: "sites");

            migrationBuilder.CreateIndex(
                name: "IX_sites_TenantId_EnvironmentId_EnvironmentKey",
                schema: "sites",
                table: "sites",
                columns: new[] { "TenantId", "EnvironmentId", "EnvironmentKey" },
                unique: true,
                filter: "\"EnvironmentKey\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_sites_TenantId_EnvironmentId_EnvironmentKey",
                schema: "sites",
                table: "sites");

            migrationBuilder.CreateIndex(
                name: "IX_sites_TenantId_EnvironmentKey",
                schema: "sites",
                table: "sites",
                columns: new[] { "TenantId", "EnvironmentKey" });
        }
    }
}
