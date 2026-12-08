using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OCPP.Core.Database.Migrations
{
    /// <inheritdoc />
    public partial class AddRemoteStartRetryState : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "AwaitingReplugAtUtc",
                table: "ChargePaymentReservation",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LastConnectorFault",
                table: "ChargePaymentReservation",
                type: "nvarchar(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "RemoteStartRetryCount",
                table: "ChargePaymentReservation",
                type: "int",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AwaitingReplugAtUtc",
                table: "ChargePaymentReservation");

            migrationBuilder.DropColumn(
                name: "LastConnectorFault",
                table: "ChargePaymentReservation");

            migrationBuilder.DropColumn(
                name: "RemoteStartRetryCount",
                table: "ChargePaymentReservation");
        }
    }
}
