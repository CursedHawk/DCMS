using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Dcms.Shared.Data.Migrations.Cms
{
    /// <inheritdoc />
    public partial class CollectionOrder : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "Position",
                schema: "cms",
                table: "content_items",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_content_items_collection_position",
                schema: "cms",
                table: "content_items",
                columns: new[] { "PluginInstanceId", "ContentType", "Position" },
                filter: "\"Position\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_content_items_collection_position",
                schema: "cms",
                table: "content_items");

            migrationBuilder.DropColumn(
                name: "Position",
                schema: "cms",
                table: "content_items");
        }
    }
}
