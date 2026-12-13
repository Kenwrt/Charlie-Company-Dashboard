using CharleyCompany.Dashboard.Web.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace CharleyCompany.Dashboard.Web.Migrations;

[DbContext(typeof(ApplicationDbContext))]
[Migration("20261214000000_AddEstimateImageRemoval")]
public sealed class AddEstimateImageRemoval : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTimeOffset>("RemovedAt", "EstimateMediaItems", nullable: true);
        migrationBuilder.AddColumn<DateTimeOffset>("RemovedAt", "QuoteProjectTaskPhotos", nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn("RemovedAt", "EstimateMediaItems");
        migrationBuilder.DropColumn("RemovedAt", "QuoteProjectTaskPhotos");
    }
}
