using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TaTaTask.Migrations
{
    /// <inheritdoc />
    public partial class AddStepLinkedTodoItem : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "LinkedTodoItemId",
                table: "TodoSteps",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_TodoSteps_LinkedTodoItemId",
                table: "TodoSteps",
                column: "LinkedTodoItemId");

            migrationBuilder.AddForeignKey(
                name: "FK_TodoSteps_TodoItems_LinkedTodoItemId",
                table: "TodoSteps",
                column: "LinkedTodoItemId",
                principalTable: "TodoItems",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_TodoSteps_TodoItems_LinkedTodoItemId",
                table: "TodoSteps");

            migrationBuilder.DropIndex(
                name: "IX_TodoSteps_LinkedTodoItemId",
                table: "TodoSteps");

            migrationBuilder.DropColumn(
                name: "LinkedTodoItemId",
                table: "TodoSteps");
        }
    }
}
