using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Chitalium.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddAttachmentText : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ContentText",
                table: "Attachments",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ContentText",
                table: "Attachments");
        }
    }
}
