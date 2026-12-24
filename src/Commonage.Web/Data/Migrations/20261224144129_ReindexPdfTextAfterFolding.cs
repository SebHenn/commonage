using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Commonage.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class ReindexPdfTextAfterFolding : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The search column of the PDF text is computed with the folding function; an archive that switched to unaccent
            // earlier kept the text indexed under the old folding.
            migrationBuilder.Sql("UPDATE \"ItemFileTexts\" SET \"Text\" = \"Text\";");

        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {

        }
    }
}
