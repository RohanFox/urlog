using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Urlog.Core.Metadata.Migrations
{
    /// <inheritdoc />
    public partial class RejectReasonsAndTimeFromFile : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "reject_reasons",
                table: "files",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "time_from_file_rows",
                table: "files",
                type: "INTEGER",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "reject_reasons",
                table: "files");

            migrationBuilder.DropColumn(
                name: "time_from_file_rows",
                table: "files");
        }
    }
}
