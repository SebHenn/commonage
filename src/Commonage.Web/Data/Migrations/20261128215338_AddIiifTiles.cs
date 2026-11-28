using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Commonage.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddIiifTiles : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "TileAttempts",
                table: "MediaFiles",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "TileGeneration",
                table: "MediaFiles",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "TileHeight",
                table: "MediaFiles",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "TileRotation",
                table: "MediaFiles",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "TileSource",
                table: "MediaFiles",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "TileSourceVersion",
                table: "MediaFiles",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "TileWidth",
                table: "MediaFiles",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "TilesPresent",
                table: "MediaFiles",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "OfferIiif",
                table: "ArchiveSettings",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "TileAttempts",
                table: "MediaFiles");

            migrationBuilder.DropColumn(
                name: "TileGeneration",
                table: "MediaFiles");

            migrationBuilder.DropColumn(
                name: "TileHeight",
                table: "MediaFiles");

            migrationBuilder.DropColumn(
                name: "TileRotation",
                table: "MediaFiles");

            migrationBuilder.DropColumn(
                name: "TileSource",
                table: "MediaFiles");

            migrationBuilder.DropColumn(
                name: "TileSourceVersion",
                table: "MediaFiles");

            migrationBuilder.DropColumn(
                name: "TileWidth",
                table: "MediaFiles");

            migrationBuilder.DropColumn(
                name: "TilesPresent",
                table: "MediaFiles");

            migrationBuilder.DropColumn(
                name: "OfferIiif",
                table: "ArchiveSettings");
        }
    }
}
