-- Mobile stations: the station's coordinates follow the current location of its IoT device.
-- Apply after 20261203_DeviceAutoLocation.sql. Safe to re-run.
SET XACT_ABORT ON;
SET LOCK_TIMEOUT 10000;
BEGIN TRY
    BEGIN TRANSACTION;

    IF COL_LENGTH(N'dbo.Stations', N'IsMobile') IS NULL
        ALTER TABLE dbo.Stations ADD IsMobile bit NOT NULL CONSTRAINT DF_Stations_IsMobile DEFAULT (0);

    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;
