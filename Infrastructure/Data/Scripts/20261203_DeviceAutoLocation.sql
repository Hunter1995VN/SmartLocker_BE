-- Automatic Wi-Fi based location: where the coordinates came from and how accurate they are.
-- Apply after 20261202_DeviceRouterLocation.sql. Safe to re-run.
SET XACT_ABORT ON;
SET LOCK_TIMEOUT 10000;
BEGIN TRY
    BEGIN TRANSACTION;

    IF COL_LENGTH(N'dbo.IoTDevices', N'LocationSource') IS NULL ALTER TABLE dbo.IoTDevices ADD LocationSource nvarchar(10) NULL;
    IF COL_LENGTH(N'dbo.IoTDevices', N'LocationAccuracyMeters') IS NULL ALTER TABLE dbo.IoTDevices ADD LocationAccuracyMeters int NULL;

    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;
