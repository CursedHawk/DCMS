using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Dcms.Shared.Data.Migrations
{
    /// <inheritdoc />
    public partial class EnvironmentLanes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "LaneId",
                schema: "tenancy",
                table: "environments",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "environment_lanes",
                schema: "tenancy",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Color = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Order = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_environment_lanes", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_environments_LaneId",
                schema: "tenancy",
                table: "environments",
                column: "LaneId");

            migrationBuilder.CreateIndex(
                name: "IX_environment_lanes_TenantId_Name",
                schema: "tenancy",
                table: "environment_lanes",
                columns: new[] { "TenantId", "Name" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_environments_environment_lanes_LaneId",
                schema: "tenancy",
                table: "environments",
                column: "LaneId",
                principalSchema: "tenancy",
                principalTable: "environment_lanes",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_environments_environment_lanes_LaneId",
                schema: "tenancy",
                table: "environments");

            migrationBuilder.DropTable(
                name: "environment_lanes",
                schema: "tenancy");

            migrationBuilder.DropIndex(
                name: "IX_environments_LaneId",
                schema: "tenancy",
                table: "environments");

            migrationBuilder.DropColumn(
                name: "LaneId",
                schema: "tenancy",
                table: "environments");
        }
    }
}
