using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Merchello.Core.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class AddProductReviews : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ReviewsJson",
                table: "merchelloStores",
                type: "nvarchar(max)",
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateTable(
                name: "merchelloProductReviews",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    StoreId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ProductRootId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ProductId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    CustomerId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    InvoiceId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    OrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    AuthorName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    AuthorEmail = table.Column<string>(type: "nvarchar(320)", maxLength: 320, nullable: true),
                    ReviewerLocation = table.Column<string>(type: "nvarchar(150)", maxLength: 150, nullable: true),
                    VariantSummary = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true),
                    Rating = table.Column<int>(type: "int", nullable: false),
                    Title = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    Body = table.Column<string>(type: "nvarchar(max)", maxLength: 5000, nullable: false),
                    Status = table.Column<int>(type: "int", nullable: false, defaultValue: 0),
                    IsVerifiedBuyer = table.Column<bool>(type: "bit", nullable: false, defaultValue: false),
                    HelpfulYesCount = table.Column<int>(type: "int", nullable: false, defaultValue: 0),
                    HelpfulNoCount = table.Column<int>(type: "int", nullable: false, defaultValue: 0),
                    MerchantReply = table.Column<string>(type: "nvarchar(4000)", maxLength: 4000, nullable: true),
                    MerchantReplyDateUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    MerchantReplyAuthorName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    PhotosJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    SourceProvider = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false, defaultValue: "merchello"),
                    ExternalReviewId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    DateReviewedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    DateCreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    DateUpdatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    IsAnonymized = table.Column<bool>(type: "bit", nullable: false, defaultValue: false),
                    ExtendedData = table.Column<string>(type: "nvarchar(max)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_merchelloProductReviews", x => x.Id);
                    table.ForeignKey(
                        name: "FK_merchelloProductReviews_merchelloCustomers_CustomerId",
                        column: x => x.CustomerId,
                        principalTable: "merchelloCustomers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_merchelloProductReviews_merchelloInvoices_InvoiceId",
                        column: x => x.InvoiceId,
                        principalTable: "merchelloInvoices",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_merchelloProductReviews_merchelloProductRoots_ProductRootId",
                        column: x => x.ProductRootId,
                        principalTable: "merchelloProductRoots",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "merchelloReviewInvitations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    StoreId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    InvoiceId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    CustomerId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    CustomerEmail = table.Column<string>(type: "nvarchar(320)", maxLength: 320, nullable: false),
                    CustomerName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    TokenHash = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    TokenExpiresUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    ProviderAlias = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false, defaultValue: "merchello"),
                    Status = table.Column<int>(type: "int", nullable: false, defaultValue: 0),
                    ScheduledForUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    SentAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    CompletedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ReminderSentAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    AttemptCount = table.Column<int>(type: "int", nullable: false, defaultValue: 0),
                    LastError = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true),
                    ProductItemsJson = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    ExternalReferenceId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    DateCreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_merchelloReviewInvitations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_merchelloReviewInvitations_merchelloInvoices_InvoiceId",
                        column: x => x.InvoiceId,
                        principalTable: "merchelloInvoices",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "merchelloReviewVotes",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ReviewId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    VoterHash = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    IsHelpful = table.Column<bool>(type: "bit", nullable: false),
                    DateCreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_merchelloReviewVotes", x => x.Id);
                    table.ForeignKey(
                        name: "FK_merchelloReviewVotes_merchelloProductReviews_ReviewId",
                        column: x => x.ReviewId,
                        principalTable: "merchelloProductReviews",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProductReviews_CustomerId",
                table: "merchelloProductReviews",
                column: "CustomerId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProductReviews_DateReviewedUtc",
                table: "merchelloProductReviews",
                column: "DateReviewedUtc");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProductReviews_InvoiceId",
                table: "merchelloProductReviews",
                column: "InvoiceId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProductReviews_ProductRootId_Status_DateReviewedUtc",
                table: "merchelloProductReviews",
                columns: new[] { "ProductRootId", "Status", "DateReviewedUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProductReviews_SourceProvider_ExternalReviewId_Global",
                table: "merchelloProductReviews",
                columns: new[] { "SourceProvider", "ExternalReviewId" },
                unique: true,
                filter: "[StoreId] IS NULL AND [ExternalReviewId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProductReviews_Status",
                table: "merchelloProductReviews",
                column: "Status");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProductReviews_StoreId",
                table: "merchelloProductReviews",
                column: "StoreId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloProductReviews_StoreId_SourceProvider_ExternalReviewId",
                table: "merchelloProductReviews",
                columns: new[] { "StoreId", "SourceProvider", "ExternalReviewId" },
                unique: true,
                filter: "[StoreId] IS NOT NULL AND [ExternalReviewId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloReviewInvitations_CustomerId",
                table: "merchelloReviewInvitations",
                column: "CustomerId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloReviewInvitations_InvoiceId_ProviderAlias",
                table: "merchelloReviewInvitations",
                columns: new[] { "InvoiceId", "ProviderAlias" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloReviewInvitations_Status_ScheduledForUtc",
                table: "merchelloReviewInvitations",
                columns: new[] { "Status", "ScheduledForUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_merchelloReviewInvitations_StoreId",
                table: "merchelloReviewInvitations",
                column: "StoreId");

            migrationBuilder.CreateIndex(
                name: "IX_merchelloReviewInvitations_TokenHash",
                table: "merchelloReviewInvitations",
                column: "TokenHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_merchelloReviewVotes_ReviewId_VoterHash",
                table: "merchelloReviewVotes",
                columns: new[] { "ReviewId", "VoterHash" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "merchelloReviewInvitations");

            migrationBuilder.DropTable(
                name: "merchelloReviewVotes");

            migrationBuilder.DropTable(
                name: "merchelloProductReviews");

            migrationBuilder.DropColumn(
                name: "ReviewsJson",
                table: "merchelloStores");
        }
    }
}
