using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Merchello.Core.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class AddLocalPickupAndOrderStatusSecret : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "AllowLocalPickup",
                table: "merchelloWarehouses",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "ExpectedReadyTimeLabel",
                table: "merchelloWarehouses",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PickupInstructions",
                table: "merchelloWarehouses",
                type: "nvarchar(2000)",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PickupOperatingHoursJson",
                table: "merchelloWarehouses",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "OrderStatusSigningSecret",
                table: "merchelloStores",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PickedUpBy",
                table: "merchelloShipments",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "PickedUpDate",
                table: "merchelloShipments",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PickupConfirmedByUser",
                table: "merchelloShipments",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ReadyForPickupDate",
                table: "merchelloShipments",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ShipmentType",
                table: "merchelloShipments",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "FulfillmentType",
                table: "merchelloOrders",
                type: "int",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AllowLocalPickup",
                table: "merchelloWarehouses");

            migrationBuilder.DropColumn(
                name: "ExpectedReadyTimeLabel",
                table: "merchelloWarehouses");

            migrationBuilder.DropColumn(
                name: "PickupInstructions",
                table: "merchelloWarehouses");

            migrationBuilder.DropColumn(
                name: "PickupOperatingHoursJson",
                table: "merchelloWarehouses");

            migrationBuilder.DropColumn(
                name: "OrderStatusSigningSecret",
                table: "merchelloStores");

            migrationBuilder.DropColumn(
                name: "PickedUpBy",
                table: "merchelloShipments");

            migrationBuilder.DropColumn(
                name: "PickedUpDate",
                table: "merchelloShipments");

            migrationBuilder.DropColumn(
                name: "PickupConfirmedByUser",
                table: "merchelloShipments");

            migrationBuilder.DropColumn(
                name: "ReadyForPickupDate",
                table: "merchelloShipments");

            migrationBuilder.DropColumn(
                name: "ShipmentType",
                table: "merchelloShipments");

            migrationBuilder.DropColumn(
                name: "FulfillmentType",
                table: "merchelloOrders");
        }
    }
}
