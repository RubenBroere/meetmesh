using System;
using Microsoft.EntityFrameworkCore.Migrations;
using NodaTime;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace MeetMesh.Core.Migrations
{
    /// <inheritdoc />
    public partial class InitialCreate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterDatabase()
                .Annotation("Npgsql:PostgresExtension:btree_gist", ",,");

            migrationBuilder.CreateTable(
                name: "data_protection_keys",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    friendly_name = table.Column<string>(type: "text", nullable: true),
                    xml = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_data_protection_keys", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "users",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    keycloak_subject = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    email = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: false),
                    display_name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    created_at = table.Column<Instant>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_users", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "booking_links",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    slug = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    title = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    allowed_durations = table.Column<int[]>(type: "integer[]", nullable: false),
                    buffer_before_minutes = table.Column<int>(type: "integer", nullable: false),
                    buffer_after_minutes = table.Column<int>(type: "integer", nullable: false),
                    expires_at = table.Column<Instant>(type: "timestamp with time zone", nullable: true),
                    max_uses = table.Column<int>(type: "integer", nullable: true),
                    current_uses = table.Column<int>(type: "integer", nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_at = table.Column<Instant>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_booking_links", x => x.id);
                    table.ForeignKey(
                        name: "FK_booking_links_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "mock_busy_events",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    calendar_id = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: false),
                    title = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    time_slot = table.Column<Interval>(type: "tstzrange", nullable: false),
                    created_at = table.Column<Instant>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_mock_busy_events", x => x.id);
                    table.ForeignKey(
                        name: "FK_mock_busy_events_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "synced_polls",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    provider = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    poll_url = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false),
                    external_poll_id = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    title = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: true),
                    participant_name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    participant_email = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: true),
                    external_response_id = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    encrypted_provider_token = table.Column<string>(type: "text", nullable: true),
                    respect_working_hours = table.Column<bool>(type: "boolean", nullable: false),
                    mark_buffer_overlap_as_maybe = table.Column<bool>(type: "boolean", nullable: false),
                    is_enabled = table.Column<bool>(type: "boolean", nullable: false),
                    sync_status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    last_error_code = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    last_error_message = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    consecutive_failures = table.Column<int>(type: "integer", nullable: false),
                    latest_candidate_end_at = table.Column<Instant>(type: "timestamp with time zone", nullable: true),
                    last_synced_at = table.Column<Instant>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<Instant>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<Instant>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_synced_polls", x => x.id);
                    table.ForeignKey(
                        name: "FK_synced_polls_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "user_connections",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    google_email = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: false),
                    encrypted_refresh_token = table.Column<string>(type: "text", nullable: false),
                    encrypted_access_token = table.Column<string>(type: "text", nullable: true),
                    access_token_expires_at = table.Column<Instant>(type: "timestamp with time zone", nullable: true),
                    connected_at = table.Column<Instant>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<Instant>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_user_connections", x => x.id);
                    table.ForeignKey(
                        name: "FK_user_connections_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "user_settings",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    time_zone_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    buffer_before_minutes = table.Column<int>(type: "integer", nullable: false),
                    buffer_after_minutes = table.Column<int>(type: "integer", nullable: false),
                    weekly_windows = table.Column<string>(type: "jsonb", nullable: false),
                    failure_webhook_url = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                    updated_at = table.Column<Instant>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_user_settings", x => x.id);
                    table.ForeignKey(
                        name: "FK_user_settings_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "bookings",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    booking_link_id = table.Column<Guid>(type: "uuid", nullable: false),
                    guest_name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    guest_email = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: false),
                    duration_minutes = table.Column<int>(type: "integer", nullable: false),
                    time_slot = table.Column<Interval>(type: "tstzrange", nullable: false),
                    status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    google_event_id = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    created_at = table.Column<Instant>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_bookings", x => x.id);
                    table.ForeignKey(
                        name: "FK_bookings_booking_links_booking_link_id",
                        column: x => x.booking_link_id,
                        principalTable: "booking_links",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_bookings_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "poll_sync_attempts",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    synced_poll_id = table.Column<Guid>(type: "uuid", nullable: false),
                    started_at = table.Column<Instant>(type: "timestamp with time zone", nullable: false),
                    completed_at = table.Column<Instant>(type: "timestamp with time zone", nullable: true),
                    status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    slots_evaluated = table.Column<int>(type: "integer", nullable: false),
                    slots_marked_available = table.Column<int>(type: "integer", nullable: false),
                    slots_marked_maybe = table.Column<int>(type: "integer", nullable: false),
                    error_code = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    error_message = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_poll_sync_attempts", x => x.id);
                    table.ForeignKey(
                        name: "FK_poll_sync_attempts_synced_polls_synced_poll_id",
                        column: x => x.synced_poll_id,
                        principalTable: "synced_polls",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "monitored_calendars",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_connection_id = table.Column<Guid>(type: "uuid", nullable: false),
                    google_calendar_id = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: false),
                    summary = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: false),
                    is_primary = table.Column<bool>(type: "boolean", nullable: false),
                    is_enabled = table.Column<bool>(type: "boolean", nullable: false),
                    webhook_channel_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    webhook_resource_id = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    webhook_channel_token = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    webhook_expires_at = table.Column<Instant>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_monitored_calendars", x => x.id);
                    table.ForeignKey(
                        name: "FK_monitored_calendars_user_connections_user_connection_id",
                        column: x => x.user_connection_id,
                        principalTable: "user_connections",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_booking_links_slug",
                table: "booking_links",
                column: "slug",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_booking_links_user_id",
                table: "booking_links",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "IX_bookings_booking_link_id",
                table: "bookings",
                column: "booking_link_id");

            migrationBuilder.CreateIndex(
                name: "IX_bookings_user_id",
                table: "bookings",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "IX_mock_busy_events_user_id",
                table: "mock_busy_events",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "IX_monitored_calendars_user_connection_id_google_calendar_id",
                table: "monitored_calendars",
                columns: new[] { "user_connection_id", "google_calendar_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_monitored_calendars_webhook_channel_id",
                table: "monitored_calendars",
                column: "webhook_channel_id",
                unique: true,
                filter: "webhook_channel_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_poll_sync_attempts_synced_poll_id_started_at",
                table: "poll_sync_attempts",
                columns: new[] { "synced_poll_id", "started_at" });

            migrationBuilder.CreateIndex(
                name: "IX_synced_polls_user_id_provider_external_poll_id",
                table: "synced_polls",
                columns: new[] { "user_id", "provider", "external_poll_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_synced_polls_user_id_sync_status",
                table: "synced_polls",
                columns: new[] { "user_id", "sync_status" });

            migrationBuilder.CreateIndex(
                name: "IX_user_connections_user_id",
                table: "user_connections",
                column: "user_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_user_settings_user_id",
                table: "user_settings",
                column: "user_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_users_email",
                table: "users",
                column: "email",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_users_keycloak_subject",
                table: "users",
                column: "keycloak_subject",
                unique: true);

            migrationBuilder.Sql(
                """
                ALTER TABLE bookings
                ADD CONSTRAINT ex_bookings_user_interval_no_overlap
                EXCLUDE USING gist (user_id WITH =, time_slot WITH &&)
                WHERE (status <> 'Cancelled');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                "ALTER TABLE bookings DROP CONSTRAINT IF EXISTS ex_bookings_user_interval_no_overlap;");

            migrationBuilder.DropTable(
                name: "bookings");

            migrationBuilder.DropTable(
                name: "data_protection_keys");

            migrationBuilder.DropTable(
                name: "mock_busy_events");

            migrationBuilder.DropTable(
                name: "monitored_calendars");

            migrationBuilder.DropTable(
                name: "poll_sync_attempts");

            migrationBuilder.DropTable(
                name: "user_settings");

            migrationBuilder.DropTable(
                name: "booking_links");

            migrationBuilder.DropTable(
                name: "user_connections");

            migrationBuilder.DropTable(
                name: "synced_polls");

            migrationBuilder.DropTable(
                name: "users");
        }
    }
}
