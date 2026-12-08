using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Dcms.Shared.Data.Migrations
{
    /// <inheritdoc />
    public partial class ConfigRepository : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ConfigRepoFullName",
                schema: "tenancy",
                table: "tenants",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "ConfigRepoId",
                schema: "tenancy",
                table: "tenants",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "GitConfigAt",
                schema: "tenancy",
                table: "tenants",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Branch",
                schema: "tenancy",
                table: "environments",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CodeBranch",
                schema: "tenancy",
                table: "environments",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ForkCommit",
                schema: "tenancy",
                table: "environments",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "HeadCommit",
                schema: "tenancy",
                table: "environments",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CommitSha",
                schema: "tenancy",
                table: "environment_baselines",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_environments_TenantId_Branch",
                schema: "tenancy",
                table: "environments",
                columns: new[] { "TenantId", "Branch" },
                unique: true,
                filter: "\"Branch\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_environments_TenantId_Branch",
                schema: "tenancy",
                table: "environments");

            migrationBuilder.DropColumn(
                name: "ConfigRepoFullName",
                schema: "tenancy",
                table: "tenants");

            migrationBuilder.DropColumn(
                name: "ConfigRepoId",
                schema: "tenancy",
                table: "tenants");

            migrationBuilder.DropColumn(
                name: "GitConfigAt",
                schema: "tenancy",
                table: "tenants");

            migrationBuilder.DropColumn(
                name: "Branch",
                schema: "tenancy",
                table: "environments");

            migrationBuilder.DropColumn(
                name: "CodeBranch",
                schema: "tenancy",
                table: "environments");

            migrationBuilder.DropColumn(
                name: "ForkCommit",
                schema: "tenancy",
                table: "environments");

            migrationBuilder.DropColumn(
                name: "HeadCommit",
                schema: "tenancy",
                table: "environments");

            migrationBuilder.DropColumn(
                name: "CommitSha",
                schema: "tenancy",
                table: "environment_baselines");
        }
    }
}
