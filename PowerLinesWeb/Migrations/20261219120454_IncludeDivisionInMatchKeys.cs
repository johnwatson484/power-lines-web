using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PowerLinesWeb.Migrations
{
    /// <inheritdoc />
    public partial class IncludeDivisionInMatchKeys : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_results_date_homeTeam_awayTeam",
                table: "results");

            migrationBuilder.DropIndex(
                name: "IX_fixtures_date_homeTeam_awayTeam",
                table: "fixtures");

            migrationBuilder.CreateIndex(
                name: "IX_results_division_date_homeTeam_awayTeam",
                table: "results",
                columns: new[] { "division", "date", "homeTeam", "awayTeam" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_fixtures_division_date_homeTeam_awayTeam",
                table: "fixtures",
                columns: new[] { "division", "date", "homeTeam", "awayTeam" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_results_division_date_homeTeam_awayTeam",
                table: "results");

            migrationBuilder.DropIndex(
                name: "IX_fixtures_division_date_homeTeam_awayTeam",
                table: "fixtures");

            migrationBuilder.CreateIndex(
                name: "IX_results_date_homeTeam_awayTeam",
                table: "results",
                columns: new[] { "date", "homeTeam", "awayTeam" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_fixtures_date_homeTeam_awayTeam",
                table: "fixtures",
                columns: new[] { "date", "homeTeam", "awayTeam" },
                unique: true);
        }
    }
}
