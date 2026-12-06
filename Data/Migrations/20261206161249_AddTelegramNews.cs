using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace cd_newsfeed.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddTelegramNews : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "FeedType",
                table: "Posts",
                type: "nvarchar(10)",
                maxLength: 10,
                nullable: false,
                defaultValue: "Tech");

            migrationBuilder.CreateTable(
                name: "NewsCategories",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    Name = table.Column<string>(type: "nvarchar(80)", maxLength: 80, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NewsCategories", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "TelegramSyncHistory",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    TelegramChannelId = table.Column<int>(type: "int", nullable: true),
                    StartedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    CompletedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ImportedCount = table.Column<int>(type: "int", nullable: false),
                    Success = table.Column<bool>(type: "bit", nullable: false),
                    Error = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TelegramSyncHistory", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "TelegramSyncStates",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    IsPaused = table.Column<bool>(type: "bit", nullable: false),
                    FloodWaitUntilUtc = table.Column<DateTime>(type: "datetime2", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TelegramSyncStates", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "TelegramChannels",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    TelegramChannelId = table.Column<long>(type: "bigint", nullable: false),
                    Username = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    DisplayName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Description = table.Column<string>(type: "nvarchar(4000)", maxLength: 4000, nullable: true),
                    ProfileImagePath = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    CategoryId = table.Column<int>(type: "int", nullable: false),
                    Language = table.Column<string>(type: "nvarchar(12)", maxLength: 12, nullable: false),
                    IsActive = table.Column<bool>(type: "bit", nullable: false),
                    IsAutoPublishEnabled = table.Column<bool>(type: "bit", nullable: false),
                    RedistributionPermissionStatus = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    PermissionNotes = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true),
                    PermissionRecordedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    PermissionRecordedByUserId = table.Column<int>(type: "int", nullable: true),
                    SyncIntervalSeconds = table.Column<int>(type: "int", nullable: false),
                    InitialFetchLimit = table.Column<int>(type: "int", nullable: false),
                    MaxPostsPerSync = table.Column<int>(type: "int", nullable: false),
                    RetentionDays = table.Column<int>(type: "int", nullable: false),
                    DisplayPriority = table.Column<int>(type: "int", nullable: false),
                    LastMessageId = table.Column<int>(type: "int", nullable: false),
                    BackfillOffsetId = table.Column<int>(type: "int", nullable: true),
                    BackfillHighWatermark = table.Column<int>(type: "int", nullable: true),
                    ReconcileAfterMessageId = table.Column<int>(type: "int", nullable: false),
                    LastSyncedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    LastSuccessfulSyncAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    NextSyncAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ConsecutiveFailures = table.Column<int>(type: "int", nullable: false),
                    LastError = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    Version = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TelegramChannels", x => x.Id);
                    table.ForeignKey(
                        name: "FK_TelegramChannels_NewsCategories_CategoryId",
                        column: x => x.CategoryId,
                        principalTable: "NewsCategories",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "TelegramPosts",
                columns: table => new
                {
                    PostId = table.Column<int>(type: "int", nullable: false),
                    TelegramChannelId = table.Column<int>(type: "int", nullable: false),
                    ImportKey = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: false),
                    GroupedMediaId = table.Column<long>(type: "bigint", nullable: true),
                    TelegramMessageId = table.Column<int>(type: "int", nullable: false),
                    ImportedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    EditedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false),
                    IsSuppressed = table.Column<bool>(type: "bit", nullable: false),
                    ContentHash = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TelegramPosts", x => x.PostId);
                    table.ForeignKey(
                        name: "FK_TelegramPosts_Posts_PostId",
                        column: x => x.PostId,
                        principalTable: "Posts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_TelegramPosts_TelegramChannels_TelegramChannelId",
                        column: x => x.TelegramChannelId,
                        principalTable: "TelegramChannels",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "TelegramPostMedia",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    TelegramPostId = table.Column<int>(type: "int", nullable: false),
                    TelegramChannelId = table.Column<int>(type: "int", nullable: false),
                    TelegramMessageId = table.Column<int>(type: "int", nullable: false),
                    FilePath = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    ThumbnailPath = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    RemotePhotoId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Caption = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    EntitiesJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    MimeType = table.Column<string>(type: "nvarchar(30)", maxLength: 30, nullable: false),
                    Width = table.Column<int>(type: "int", nullable: false),
                    Height = table.Column<int>(type: "int", nullable: false),
                    FileSize = table.Column<long>(type: "bigint", nullable: false),
                    SortOrder = table.Column<int>(type: "int", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TelegramPostMedia", x => x.Id);
                    table.ForeignKey(
                        name: "FK_TelegramPostMedia_TelegramPosts_TelegramPostId",
                        column: x => x.TelegramPostId,
                        principalTable: "TelegramPosts",
                        principalColumn: "PostId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Posts_FeedType_Status_CreatedAt_Id",
                table: "Posts",
                columns: new[] { "FeedType", "Status", "CreatedAt", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_NewsCategories_Name",
                table: "NewsCategories",
                column: "Name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_TelegramChannels_CategoryId",
                table: "TelegramChannels",
                column: "CategoryId");

            migrationBuilder.CreateIndex(
                name: "IX_TelegramChannels_IsActive_NextSyncAtUtc",
                table: "TelegramChannels",
                columns: new[] { "IsActive", "NextSyncAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_TelegramChannels_TelegramChannelId",
                table: "TelegramChannels",
                column: "TelegramChannelId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_TelegramChannels_Username",
                table: "TelegramChannels",
                column: "Username",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_TelegramPostMedia_FilePath",
                table: "TelegramPostMedia",
                column: "FilePath");

            migrationBuilder.CreateIndex(
                name: "IX_TelegramPostMedia_TelegramChannelId_TelegramMessageId",
                table: "TelegramPostMedia",
                columns: new[] { "TelegramChannelId", "TelegramMessageId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_TelegramPostMedia_TelegramPostId",
                table: "TelegramPostMedia",
                column: "TelegramPostId");

            migrationBuilder.CreateIndex(
                name: "IX_TelegramPosts_TelegramChannelId_ImportKey",
                table: "TelegramPosts",
                columns: new[] { "TelegramChannelId", "ImportKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_TelegramPosts_TelegramChannelId_TelegramMessageId",
                table: "TelegramPosts",
                columns: new[] { "TelegramChannelId", "TelegramMessageId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_TelegramSyncHistory_TelegramChannelId_StartedAtUtc",
                table: "TelegramSyncHistory",
                columns: new[] { "TelegramChannelId", "StartedAtUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "TelegramPostMedia");

            migrationBuilder.DropTable(
                name: "TelegramSyncHistory");

            migrationBuilder.DropTable(
                name: "TelegramSyncStates");

            migrationBuilder.DropTable(
                name: "TelegramPosts");

            migrationBuilder.DropTable(
                name: "TelegramChannels");

            migrationBuilder.DropTable(
                name: "NewsCategories");

            migrationBuilder.DropIndex(
                name: "IX_Posts_FeedType_Status_CreatedAt_Id",
                table: "Posts");

            migrationBuilder.DropColumn(
                name: "FeedType",
                table: "Posts");
        }
    }
}
