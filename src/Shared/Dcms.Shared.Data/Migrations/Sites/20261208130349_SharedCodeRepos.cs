using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Dcms.Shared.Data.Migrations.Sites
{
    /// <inheritdoc />
    public partial class SharedCodeRepos : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "GitReleaseBranch",
                schema: "sites",
                table: "sites",
                type: "character varying(256)",
                maxLength: 256,
                nullable: false,
                defaultValue: "release");

            migrationBuilder.AddColumn<string>(
                name: "ReleaseBranch",
                schema: "sites",
                table: "repo_bindings",
                type: "character varying(256)",
                maxLength: 256,
                nullable: false,
                defaultValue: "release");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "GitReleaseBranch",
                schema: "sites",
                table: "sites");

            migrationBuilder.DropColumn(
                name: "ReleaseBranch",
                schema: "sites",
                table: "repo_bindings");
        }
    }
}
