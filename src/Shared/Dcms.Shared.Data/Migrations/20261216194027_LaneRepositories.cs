using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Dcms.Shared.Data.Migrations
{
    /// <inheritdoc />
    public partial class LaneRepositories : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LaneReposAt",
                schema: "tenancy",
                table: "tenants",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RepoFullName",
                schema: "tenancy",
                table: "environment_lanes",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "RepoId",
                schema: "tenancy",
                table: "environment_lanes",
                type: "bigint",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "LaneReposAt",
                schema: "tenancy",
                table: "tenants");

            migrationBuilder.DropColumn(
                name: "RepoFullName",
                schema: "tenancy",
                table: "environment_lanes");

            migrationBuilder.DropColumn(
                name: "RepoId",
                schema: "tenancy",
                table: "environment_lanes");
        }
    }
}
