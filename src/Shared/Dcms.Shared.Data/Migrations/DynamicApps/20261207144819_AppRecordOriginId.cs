using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Dcms.Shared.Data.Migrations.DynamicApps
{
    /// <inheritdoc />
    public partial class AppRecordOriginId : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "OriginId",
                schema: "apps",
                table: "records",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_records_TenantId_EnvironmentId_InstanceId_OriginId",
                schema: "apps",
                table: "records",
                columns: new[] { "TenantId", "EnvironmentId", "InstanceId", "OriginId" },
                filter: "\"OriginId\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_records_TenantId_EnvironmentId_InstanceId_OriginId",
                schema: "apps",
                table: "records");

            migrationBuilder.DropColumn(
                name: "OriginId",
                schema: "apps",
                table: "records");
        }
    }
}
