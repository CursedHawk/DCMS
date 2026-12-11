using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Dcms.Shared.Data.Migrations.Media
{
    /// <inheritdoc />
    public partial class MediaOriginSha256 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "OriginSha256",
                schema: "media",
                table: "media_assets",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_media_assets_TenantId_OriginSha256",
                schema: "media",
                table: "media_assets",
                columns: new[] { "TenantId", "OriginSha256" },
                filter: "\"OriginSha256\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_media_assets_TenantId_Sha256",
                schema: "media",
                table: "media_assets",
                columns: new[] { "TenantId", "Sha256" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_media_assets_TenantId_OriginSha256",
                schema: "media",
                table: "media_assets");

            migrationBuilder.DropIndex(
                name: "IX_media_assets_TenantId_Sha256",
                schema: "media",
                table: "media_assets");

            migrationBuilder.DropColumn(
                name: "OriginSha256",
                schema: "media",
                table: "media_assets");
        }
    }
}
