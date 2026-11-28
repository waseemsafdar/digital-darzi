using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class GarmentAttributeMultiType : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_GarmentAttributes_TenantId_BranchId_GarmentType_Name",
                table: "GarmentAttributes");

            migrationBuilder.AddColumn<string>(
                name: "GarmentTypesJson",
                table: "GarmentAttributes",
                type: "jsonb",
                nullable: true);

            // Existing single-type options become a one-item list; "any garment" rows stay null.
            migrationBuilder.Sql(
                """
                UPDATE "GarmentAttributes"
                SET "GarmentTypesJson" = jsonb_build_array("GarmentType")
                WHERE "GarmentType" IS NOT NULL AND "GarmentTypesJson" IS NULL;
                """);

            migrationBuilder.CreateIndex(
                name: "IX_GarmentAttributes_TenantId_BranchId_Name",
                table: "GarmentAttributes",
                columns: new[] { "TenantId", "BranchId", "Name" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Lossy: options covering several garment types (GarmentType is null for them) fall back to
            // "any garment"; if such an option is Required, old code then demands it on every garment.
            // Count them first: SELECT count(*) FROM "GarmentAttributes" WHERE jsonb_array_length("GarmentTypesJson") >= 2;
            // The unique index below cannot be rebuilt while duplicates exist on (TenantId, BranchId,
            // GarmentType, Name), including soft-deleted rows (delete-and-recreate and re-seeding are now
            // allowed). Check first:
            // SELECT "TenantId","BranchId","GarmentType","Name",count(*) FROM "GarmentAttributes" GROUP BY 1,2,3,4 HAVING count(*) > 1;
            migrationBuilder.DropIndex(
                name: "IX_GarmentAttributes_TenantId_BranchId_Name",
                table: "GarmentAttributes");

            migrationBuilder.DropColumn(
                name: "GarmentTypesJson",
                table: "GarmentAttributes");

            migrationBuilder.CreateIndex(
                name: "IX_GarmentAttributes_TenantId_BranchId_GarmentType_Name",
                table: "GarmentAttributes",
                columns: new[] { "TenantId", "BranchId", "GarmentType", "Name" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);
        }
    }
}
