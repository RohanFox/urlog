using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Urlog.Core.Metadata.Migrations
{
    /// <inheritdoc />
    public partial class ParsedSource : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "source",
                table: "jobs",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "source_version",
                table: "jobs",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "parsed_source",
                table: "files",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "parsed_source_version",
                table: "files",
                type: "INTEGER",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "source",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "source_version",
                table: "jobs");

            migrationBuilder.DropColumn(
                name: "parsed_source",
                table: "files");

            migrationBuilder.DropColumn(
                name: "parsed_source_version",
                table: "files");
        }
    }
}
