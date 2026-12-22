using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Commonage.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddOaiSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "OaiContactAddress",
                table: "ArchiveSettings",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "OfferOai",
                table: "ArchiveSettings",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "PublicAddress",
                table: "ArchiveSettings",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "OaiContactAddress",
                table: "ArchiveSettings");

            migrationBuilder.DropColumn(
                name: "OfferOai",
                table: "ArchiveSettings");

            migrationBuilder.DropColumn(
                name: "PublicAddress",
                table: "ArchiveSettings");
        }
    }
}
