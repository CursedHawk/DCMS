using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Dcms.Shared.Data.Migrations.Sites
{
    /// <inheritdoc />
    public partial class RepoBindingsShareRepos : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_repo_bindings_RepoFullName",
                schema: "sites",
                table: "repo_bindings");

            migrationBuilder.CreateIndex(
                name: "IX_repo_bindings_RepoFullName",
                schema: "sites",
                table: "repo_bindings",
                column: "RepoFullName");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_repo_bindings_RepoFullName",
                schema: "sites",
                table: "repo_bindings");

            migrationBuilder.CreateIndex(
                name: "IX_repo_bindings_RepoFullName",
                schema: "sites",
                table: "repo_bindings",
                column: "RepoFullName",
                unique: true);
        }
    }
}
