-- Locate lockers by the Wi-Fi router their ESP32 is connected to.
-- Apply before deploying the heartbeat BSSID handling. Safe to re-run.
SET XACT_ABORT ON;
SET LOCK_TIMEOUT 10000;
BEGIN TRY
    BEGIN TRANSACTION;

    IF OBJECT_ID(N'dbo.WifiAccessPoints', N'U') IS NULL
    BEGIN
        CREATE TABLE dbo.WifiAccessPoints (
            Id uniqueidentifier NOT NULL PRIMARY KEY,
            Bssid nvarchar(17) NOT NULL,
            Name nvarchar(200) NOT NULL,
            Latitude decimal(9,6) NOT NULL,
            Longitude decimal(9,6) NOT NULL,
            StationId uniqueidentifier NULL,
            CreatedAt datetime2 NOT NULL
        );
        CREATE UNIQUE INDEX IX_WifiAccessPoints_Bssid ON dbo.WifiAccessPoints(Bssid);
    END;

    IF COL_LENGTH(N'dbo.IoTDevices', N'LastBssid') IS NULL ALTER TABLE dbo.IoTDevices ADD LastBssid nvarchar(17) NULL;
    IF COL_LENGTH(N'dbo.IoTDevices', N'LastSsid') IS NULL ALTER TABLE dbo.IoTDevices ADD LastSsid nvarchar(64) NULL;
    IF COL_LENGTH(N'dbo.IoTDevices', N'LocationName') IS NULL ALTER TABLE dbo.IoTDevices ADD LocationName nvarchar(200) NULL;
    IF COL_LENGTH(N'dbo.IoTDevices', N'LocationLatitude') IS NULL ALTER TABLE dbo.IoTDevices ADD LocationLatitude decimal(9,6) NULL;
    IF COL_LENGTH(N'dbo.IoTDevices', N'LocationLongitude') IS NULL ALTER TABLE dbo.IoTDevices ADD LocationLongitude decimal(9,6) NULL;
    IF COL_LENGTH(N'dbo.IoTDevices', N'LocationUpdatedAt') IS NULL ALTER TABLE dbo.IoTDevices ADD LocationUpdatedAt datetime2 NULL;
    IF COL_LENGTH(N'dbo.IoTDevices', N'LocationChangedWhileOffline') IS NULL
        ALTER TABLE dbo.IoTDevices ADD LocationChangedWhileOffline bit NOT NULL
            CONSTRAINT DF_IoTDevices_LocationChangedWhileOffline DEFAULT (0);

    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;
