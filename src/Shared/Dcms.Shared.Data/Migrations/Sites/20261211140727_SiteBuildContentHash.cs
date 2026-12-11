using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Dcms.Shared.Data.Migrations.Sites
{
    /// <inheritdoc />
    public partial class SiteBuildContentHash : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ContentHash",
                schema: "sites",
                table: "site_builds",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ReusedFromBuildId",
                schema: "sites",
                table: "site_builds",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_site_builds_TenantId_ContentHash",
                schema: "sites",
                table: "site_builds",
                columns: new[] { "TenantId", "ContentHash" },
                filter: "\"ContentHash\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_site_builds_TenantId_ContentHash",
                schema: "sites",
                table: "site_builds");

            migrationBuilder.DropColumn(
                name: "ContentHash",
                schema: "sites",
                table: "site_builds");

            migrationBuilder.DropColumn(
                name: "ReusedFromBuildId",
                schema: "sites",
                table: "site_builds");
        }
    }
}
