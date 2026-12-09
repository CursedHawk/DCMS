using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Dcms.Shared.Data.Migrations
{
    /// <inheritdoc />
    public partial class Solutions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_environment_baselines_TenantId_EnvironmentId",
                schema: "tenancy",
                table: "environment_baselines");

            migrationBuilder.AddColumn<Guid>(
                name: "PreferredSolutionId",
                schema: "tenancy",
                table: "environments",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "SolutionId",
                schema: "tenancy",
                table: "environment_migrations",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "SolutionId",
                schema: "tenancy",
                table: "environment_baselines",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "publishers",
                schema: "tenancy",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UniqueName = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    DisplayName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Prefix = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_publishers", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "solution_components",
                schema: "tenancy",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SolutionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Key = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    ItemId = table.Column<Guid>(type: "uuid", nullable: true),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    EnvironmentId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_solution_components", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "solution_environments",
                schema: "tenancy",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SolutionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Branch = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    HeadCommit = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ForkCommit = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    PromotesFrom = table.Column<List<Guid>>(type: "uuid[]", nullable: false, defaultValueSql: "'{}'::uuid[]"),
                    RequiredApprovals = table.Column<int>(type: "integer", nullable: false),
                    BranchSources = table.Column<string>(type: "text", nullable: true),
                    AutoDeployFrom = table.Column<string>(type: "text", nullable: true),
                    Version = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    Managed = table.Column<bool>(type: "boolean", nullable: false),
                    InstalledAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    EnvironmentId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_solution_environments", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "solutions",
                schema: "tenancy",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UniqueName = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    DisplayName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Description = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    PublisherId = table.Column<Guid>(type: "uuid", nullable: true),
                    RepoFullName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    RepoId = table.Column<long>(type: "bigint", nullable: true),
                    Imported = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_solutions", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_environment_migrations_TenantId_EnvironmentId_SolutionId",
                schema: "tenancy",
                table: "environment_migrations",
                columns: new[] { "TenantId", "EnvironmentId", "SolutionId" });

            migrationBuilder.CreateIndex(
                name: "IX_environment_baselines_TenantId_EnvironmentId_SolutionId",
                schema: "tenancy",
                table: "environment_baselines",
                columns: new[] { "TenantId", "EnvironmentId", "SolutionId" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.CreateIndex(
                name: "IX_publishers_TenantId_UniqueName",
                schema: "tenancy",
                table: "publishers",
                columns: new[] { "TenantId", "UniqueName" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_solution_components_TenantId_EnvironmentId_Kind_Key",
                schema: "tenancy",
                table: "solution_components",
                columns: new[] { "TenantId", "EnvironmentId", "Kind", "Key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_solution_components_TenantId_EnvironmentId_SolutionId",
                schema: "tenancy",
                table: "solution_components",
                columns: new[] { "TenantId", "EnvironmentId", "SolutionId" });

            migrationBuilder.CreateIndex(
                name: "IX_solution_environments_TenantId_EnvironmentId_SolutionId",
                schema: "tenancy",
                table: "solution_environments",
                columns: new[] { "TenantId", "EnvironmentId", "SolutionId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_solution_environments_TenantId_SolutionId_Branch",
                schema: "tenancy",
                table: "solution_environments",
                columns: new[] { "TenantId", "SolutionId", "Branch" },
                unique: true,
                filter: "\"Branch\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_solutions_TenantId_UniqueName",
                schema: "tenancy",
                table: "solutions",
                columns: new[] { "TenantId", "UniqueName" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "publishers",
                schema: "tenancy");

            migrationBuilder.DropTable(
                name: "solution_components",
                schema: "tenancy");

            migrationBuilder.DropTable(
                name: "solution_environments",
                schema: "tenancy");

            migrationBuilder.DropTable(
                name: "solutions",
                schema: "tenancy");

            migrationBuilder.DropIndex(
                name: "IX_environment_migrations_TenantId_EnvironmentId_SolutionId",
                schema: "tenancy",
                table: "environment_migrations");

            migrationBuilder.DropIndex(
                name: "IX_environment_baselines_TenantId_EnvironmentId_SolutionId",
                schema: "tenancy",
                table: "environment_baselines");

            migrationBuilder.DropColumn(
                name: "PreferredSolutionId",
                schema: "tenancy",
                table: "environments");

            migrationBuilder.DropColumn(
                name: "SolutionId",
                schema: "tenancy",
                table: "environment_migrations");

            migrationBuilder.DropColumn(
                name: "SolutionId",
                schema: "tenancy",
                table: "environment_baselines");

            migrationBuilder.CreateIndex(
                name: "IX_environment_baselines_TenantId_EnvironmentId",
                schema: "tenancy",
                table: "environment_baselines",
                columns: new[] { "TenantId", "EnvironmentId" },
                unique: true);
        }
    }
}
