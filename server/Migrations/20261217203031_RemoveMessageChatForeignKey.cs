using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Eren.Server.Migrations
{
    /// <inheritdoc />
    public partial class RemoveMessageChatForeignKey : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_messages_chats_ChatId",
                table: "messages");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddForeignKey(
                name: "FK_messages_chats_ChatId",
                table: "messages",
                column: "ChatId",
                principalTable: "chats",
                principalColumn: "ChatId",
                onDelete: ReferentialAction.Restrict);
        }
    }
}
