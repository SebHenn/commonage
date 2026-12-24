using Microsoft.EntityFrameworkCore.Migrations;
using NpgsqlTypes;

#nullable disable

namespace Commonage.Web.Data.Migrations
{
    /// <summary>
    /// Makes search find the parts of "H.Schmidt", "Haus/Hof", "12.03.1953" and "1930-1955": the search columns read the text through
    /// commonage_index_text, which is commonage_fold with the dot, the slash and a hyphen before a digit turned into spaces. The
    /// people's folded names keep using commonage_fold. A generated column cannot change its expression on PostgreSQL before 17,
    /// so the two search columns and their indexes are dropped and created again, which also indexes every existing row anew.
    /// </summary>
    public partial class SearchJoinedWords : Migration
    {
        private const string ItemsWithoutSplitting = "setweight(to_tsvector('simple', commonage_fold(coalesce(\"Title\", ''))), 'A') || setweight(to_tsvector('simple', commonage_fold(coalesce(\"TagNames\", '') || ' ' || coalesce(\"DateText\", ''))), 'B') || setweight(to_tsvector('simple', commonage_fold(coalesce(\"Description\", ''))), 'C')";
        private const string ItemsWithSplitting = "setweight(to_tsvector('simple', commonage_index_text(coalesce(\"Title\", ''))), 'A') || setweight(to_tsvector('simple', commonage_index_text(coalesce(\"TagNames\", '') || ' ' || coalesce(\"DateText\", ''))), 'B') || setweight(to_tsvector('simple', commonage_index_text(coalesce(\"Description\", ''))), 'C')";
        private const string TextsWithoutSplitting = "setweight(to_tsvector('simple', commonage_fold(coalesce(\"Text\", ''))), 'D')";
        private const string TextsWithSplitting = "setweight(to_tsvector('simple', commonage_index_text(coalesce(\"Text\", ''))), 'D')";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Calls commonage_fold when it runs, so the later switch to the unaccent extension still applies. The schema is written
            // out: pg_restore runs with an empty search path, and a generated column that uses this function is computed while
            // the table is restored.
            migrationBuilder.Sql("""
                DO $do$
                BEGIN
                    EXECUTE format(
                        'CREATE FUNCTION commonage_index_text(text) RETURNS text LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS %L',
                        format($f$SELECT regexp_replace(%I.commonage_fold($1), '[./]|-(?=[0-9])', ' ', 'g')$f$, current_schema()));
                END
                $do$;
                """);
            Replace(migrationBuilder, ItemsWithSplitting, TextsWithSplitting);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            Replace(migrationBuilder, ItemsWithoutSplitting, TextsWithoutSplitting);
            migrationBuilder.Sql("DROP FUNCTION commonage_index_text(text);");
        }

        private static void Replace(MigrationBuilder migrationBuilder, string itemsSql, string textsSql)
        {
            ReplaceColumn(migrationBuilder, "ArchiveItems", itemsSql);
            ReplaceColumn(migrationBuilder, "ItemFileTexts", textsSql);
        }

        private static void ReplaceColumn(MigrationBuilder migrationBuilder, string table, string newSql)
        {
            migrationBuilder.DropIndex(name: $"IX_{table}_SearchVector", table: table);
            migrationBuilder.DropColumn(name: "SearchVector", table: table);
            migrationBuilder.AddColumn<NpgsqlTsVector>(
                name: "SearchVector",
                table: table,
                type: "tsvector",
                nullable: true,
                computedColumnSql: newSql,
                stored: true);
            migrationBuilder.CreateIndex(
                name: $"IX_{table}_SearchVector",
                table: table,
                column: "SearchVector")
                .Annotation("Npgsql:IndexMethod", "GIN");
        }
    }
}
