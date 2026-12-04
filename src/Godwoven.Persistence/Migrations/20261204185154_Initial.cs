using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Godwoven.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class Initial : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "players",
                columns: table => new
                {
                    Id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    DisplayName = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Rating = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_players", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "matches",
                columns: table => new
                {
                    Id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Mode = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    PlayerAId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    PlayerBId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    PlayerAName = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    PlayerBName = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Catalog = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    FactionA = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    FactionB = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Outcome = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    WinnerSeat = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: true),
                    Reason = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    GloryA = table.Column<int>(type: "integer", nullable: false),
                    GloryB = table.Column<int>(type: "integer", nullable: false),
                    RatingABefore = table.Column<int>(type: "integer", nullable: false),
                    RatingBBefore = table.Column<int>(type: "integer", nullable: false),
                    RatingAAfter = table.Column<int>(type: "integer", nullable: true),
                    RatingBAfter = table.Column<int>(type: "integer", nullable: true),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    EndedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_matches", x => x.Id);
                    table.ForeignKey(
                        name: "FK_matches_players_PlayerAId",
                        column: x => x.PlayerAId,
                        principalTable: "players",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_matches_players_PlayerBId",
                        column: x => x.PlayerBId,
                        principalTable: "players",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "match_events",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn),
                    MatchId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Seq = table.Column<long>(type: "bigint", nullable: false),
                    Type = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    PayloadJson = table.Column<string>(type: "jsonb", nullable: false),
                    RecordedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_match_events", x => x.Id);
                    table.ForeignKey(
                        name: "FK_match_events_matches_MatchId",
                        column: x => x.MatchId,
                        principalTable: "matches",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_match_events_MatchId_Seq",
                table: "match_events",
                columns: new[] { "MatchId", "Seq" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_matches_EndedAt",
                table: "matches",
                column: "EndedAt");

            migrationBuilder.CreateIndex(
                name: "IX_matches_Mode_StartedAt",
                table: "matches",
                columns: new[] { "Mode", "StartedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_matches_PlayerAId_StartedAt",
                table: "matches",
                columns: new[] { "PlayerAId", "StartedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_matches_PlayerBId_StartedAt",
                table: "matches",
                columns: new[] { "PlayerBId", "StartedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "match_events");

            migrationBuilder.DropTable(
                name: "matches");

            migrationBuilder.DropTable(
                name: "players");
        }
    }
}
