using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Dcms.Shared.Data.Migrations
{
    /// <inheritdoc />
    public partial class GitWorkflow : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "PreviewBranches",
                schema: "tenancy",
                table: "tenants",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AutoDeployFrom",
                schema: "tenancy",
                table: "environments",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "BranchSources",
                schema: "tenancy",
                table: "environments",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "RequiredApprovals",
                schema: "tenancy",
                table: "environments",
                type: "integer",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PreviewBranches",
                schema: "tenancy",
                table: "tenants");

            migrationBuilder.DropColumn(
                name: "AutoDeployFrom",
                schema: "tenancy",
                table: "environments");

            migrationBuilder.DropColumn(
                name: "BranchSources",
                schema: "tenancy",
                table: "environments");

            migrationBuilder.DropColumn(
                name: "RequiredApprovals",
                schema: "tenancy",
                table: "environments");
        }
    }
}
