using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NCBA.DCL.Migrations
{
    /// <inheritdoc />
    public partial class AddUploadedByIdToUploadsManual : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Add UploadedById column to Uploads table if it doesn't exist
            migrationBuilder.Sql(@"
                ALTER TABLE `Uploads` ADD COLUMN `UploadedById` CHAR(36) COLLATE ascii_general_ci NULL;
            ");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
                ALTER TABLE `Uploads` DROP COLUMN `UploadedById`;
            ");
        }
    }
}
