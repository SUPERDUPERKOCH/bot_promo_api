using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace backend.Migrations
{
    /// <inheritdoc />
    public partial class InitialCreate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Audits",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    At = table.Column<long>(type: "bigint", nullable: false),
                    Action = table.Column<string>(type: "text", nullable: false),
                    Detail = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Audits", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Categories",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Name = table.Column<string>(type: "text", nullable: false),
                    Keywords = table.Column<string>(type: "text", nullable: false),
                    SellerId = table.Column<string>(type: "text", nullable: true),
                    Active = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Categories", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Settings",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    WriteSequence = table.Column<long>(type: "bigint", nullable: false),
                    Paused = table.Column<bool>(type: "boolean", nullable: false),
                    Mode = table.Column<string>(type: "text", nullable: false),
                    MinPrice = table.Column<decimal>(type: "numeric", nullable: false),
                    MaxPrice = table.Column<decimal>(type: "numeric", nullable: false),
                    MinDiscount = table.Column<int>(type: "integer", nullable: false),
                    MinScore = table.Column<int>(type: "integer", nullable: false),
                    MinRating = table.Column<decimal>(type: "numeric", nullable: false),
                    DiscountWeight = table.Column<int>(type: "integer", nullable: false),
                    HistoryWeight = table.Column<int>(type: "integer", nullable: false),
                    RelevanceWeight = table.Column<int>(type: "integer", nullable: false),
                    RatingWeight = table.Column<int>(type: "integer", nullable: false),
                    RequiredWords = table.Column<string>(type: "text", nullable: false),
                    ForbiddenWords = table.Column<string>(type: "text", nullable: false),
                    AllowedBrands = table.Column<string>(type: "text", nullable: false),
                    BlockedBrands = table.Column<string>(type: "text", nullable: false),
                    BlockedSellers = table.Column<string>(type: "text", nullable: false),
                    Zone = table.Column<string>(type: "text", nullable: false),
                    Days = table.Column<string>(type: "text", nullable: false),
                    StartHour = table.Column<int>(type: "integer", nullable: false),
                    EndHour = table.Column<int>(type: "integer", nullable: false),
                    PerHour = table.Column<int>(type: "integer", nullable: false),
                    PerDay = table.Column<int>(type: "integer", nullable: false),
                    IntervalMinutes = table.Column<int>(type: "integer", nullable: false),
                    RepeatHours = table.Column<int>(type: "integer", nullable: false),
                    RepeatDrop = table.Column<int>(type: "integer", nullable: false),
                    ManualMaxMinutes = table.Column<int>(type: "integer", nullable: false),
                    SearchMinutes = table.Column<int>(type: "integer", nullable: false),
                    LastSearchAt = table.Column<long>(type: "bigint", nullable: false),
                    Template = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Settings", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Destinations",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Name = table.Column<string>(type: "text", nullable: false),
                    Url = table.Column<string>(type: "text", nullable: false),
                    CategoryId = table.Column<int>(type: "integer", nullable: true),
                    Active = table.Column<bool>(type: "boolean", nullable: false),
                    Authorized = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Destinations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Destinations_Categories_CategoryId",
                        column: x => x.CategoryId,
                        principalTable: "Categories",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "Offers",
                columns: table => new
                {
                    Id = table.Column<string>(type: "text", nullable: false),
                    CategoryId = table.Column<int>(type: "integer", nullable: false),
                    Title = table.Column<string>(type: "text", nullable: false),
                    Url = table.Column<string>(type: "text", nullable: false),
                    Image = table.Column<string>(type: "text", nullable: true),
                    Brand = table.Column<string>(type: "text", nullable: true),
                    SellerId = table.Column<string>(type: "text", nullable: true),
                    CatalogId = table.Column<string>(type: "text", nullable: true),
                    Price = table.Column<decimal>(type: "numeric", nullable: false),
                    Previous = table.Column<decimal>(type: "numeric", nullable: true),
                    Rating = table.Column<decimal>(type: "numeric", nullable: true),
                    Available = table.Column<bool>(type: "boolean", nullable: false),
                    Source = table.Column<string>(type: "text", nullable: false),
                    AffiliateUrl = table.Column<string>(type: "text", nullable: true),
                    Template = table.Column<string>(type: "text", nullable: true),
                    State = table.Column<string>(type: "text", nullable: false),
                    Blocked = table.Column<bool>(type: "boolean", nullable: false),
                    ObservedAt = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<long>(type: "bigint", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Offers", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Offers_Categories_CategoryId",
                        column: x => x.CategoryId,
                        principalTable: "Categories",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "Prices",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    OfferId = table.Column<string>(type: "text", nullable: false),
                    Price = table.Column<decimal>(type: "numeric", nullable: false),
                    Previous = table.Column<decimal>(type: "numeric", nullable: true),
                    ObservedAt = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Prices", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Prices_Offers_OfferId",
                        column: x => x.OfferId,
                        principalTable: "Offers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "Publications",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    OfferId = table.Column<string>(type: "text", nullable: false),
                    DestinationId = table.Column<int>(type: "integer", nullable: false),
                    OfferRevision = table.Column<long>(type: "bigint", nullable: false),
                    ScheduledAt = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<long>(type: "bigint", nullable: false),
                    ReleasedAt = table.Column<long>(type: "bigint", nullable: true),
                    PublishedAt = table.Column<long>(type: "bigint", nullable: true),
                    State = table.Column<string>(type: "text", nullable: false),
                    Price = table.Column<decimal>(type: "numeric", nullable: false),
                    ProductKey = table.Column<string>(type: "text", nullable: false),
                    TitleKey = table.Column<string>(type: "text", nullable: false),
                    Template = table.Column<string>(type: "text", nullable: false),
                    Message = table.Column<string>(type: "text", nullable: true),
                    Image = table.Column<string>(type: "text", nullable: true),
                    DestinationUrl = table.Column<string>(type: "text", nullable: true),
                    Note = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Publications", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Publications_Destinations_DestinationId",
                        column: x => x.DestinationId,
                        principalTable: "Destinations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Publications_Offers_OfferId",
                        column: x => x.OfferId,
                        principalTable: "Offers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.InsertData(
                table: "Categories",
                columns: new[] { "Id", "Active", "Keywords", "Name", "SellerId" },
                values: new object[,]
                {
                    { 1, true, "whey, proteína do soro", "Whey protein", null },
                    { 2, true, "creatina", "Creatina", null },
                    { 3, true, "pré-treino, pré treino", "Pré-treinos", null },
                    { 4, true, "suplemento, caseína, glutamina", "Suplementos alimentares", null },
                    { 5, true, "tênis corrida, tênis running", "Tênis de corrida", null },
                    { 6, true, "relógio esportivo, smartwatch, gps esportivo", "Relógios esportivos", null },
                    { 7, true, "academia, legging, camiseta treino", "Roupas de academia", null },
                    { 8, true, "musculação, banco supino, barra olímpica", "Equipamentos de musculação", null },
                    { 9, true, "halter, anilha, dumbbell", "Halteres e anilhas", null },
                    { 10, true, "corrida, porta celular corrida, pochete corrida", "Acessórios de corrida", null },
                    { 11, true, "coqueteleira, shaker, garrafa esportiva", "Garrafas e coqueteleiras", null },
                    { 12, true, "mochila esportiva, mochila academia", "Mochilas esportivas", null },
                    { 13, true, "treino em casa, elástico, colchonete", "Equipamentos para treinar em casa", null },
                    { 14, true, "fone esportivo, fone corrida", "Fones de ouvido esportivos", null }
                });

            migrationBuilder.InsertData(
                table: "Settings",
                columns: new[] { "Id", "AllowedBrands", "BlockedBrands", "BlockedSellers", "Days", "DiscountWeight", "EndHour", "ForbiddenWords", "HistoryWeight", "IntervalMinutes", "LastSearchAt", "ManualMaxMinutes", "MaxPrice", "MinDiscount", "MinPrice", "MinRating", "MinScore", "Mode", "Paused", "PerDay", "PerHour", "RatingWeight", "RelevanceWeight", "RepeatDrop", "RepeatHours", "RequiredWords", "SearchMinutes", "StartHour", "Template", "Version", "WriteSequence", "Zone" },
                values: new object[] { 1, "", "", "", "0123456", 50, 22, "", 25, 15, 0L, 30, 100000m, 0, 0m, 0m, 0, "semi", true, 15, 4, 10, 15, 10, 24, "", 120, 8, "🔥 *{titulo}*\n\n{anterior}\n🏷️ *Por {preco}*\n{desconto}\n\n🛒 {link}", 0, 0L, "America/Sao_Paulo" });

            migrationBuilder.CreateIndex(
                name: "IX_Destinations_CategoryId",
                table: "Destinations",
                column: "CategoryId");

            migrationBuilder.CreateIndex(
                name: "IX_Destinations_Url",
                table: "Destinations",
                column: "Url",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Offers_CategoryId",
                table: "Offers",
                column: "CategoryId");

            migrationBuilder.CreateIndex(
                name: "IX_Prices_OfferId_ObservedAt",
                table: "Prices",
                columns: new[] { "OfferId", "ObservedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_Publications_DestinationId_ProductKey_ReleasedAt",
                table: "Publications",
                columns: new[] { "DestinationId", "ProductKey", "ReleasedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_Publications_OfferId",
                table: "Publications",
                column: "OfferId");

            migrationBuilder.CreateIndex(
                name: "IX_Publications_State_ScheduledAt",
                table: "Publications",
                columns: new[] { "State", "ScheduledAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Audits");

            migrationBuilder.DropTable(
                name: "Prices");

            migrationBuilder.DropTable(
                name: "Publications");

            migrationBuilder.DropTable(
                name: "Settings");

            migrationBuilder.DropTable(
                name: "Destinations");

            migrationBuilder.DropTable(
                name: "Offers");

            migrationBuilder.DropTable(
                name: "Categories");
        }
    }
}
