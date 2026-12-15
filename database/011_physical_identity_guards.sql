ALTER TABLE dbo.Vehicles ADD CONSTRAINT CK_Vehicle_PlateNormalized CHECK(CanonicalPlate=TRANSLATE(UPPER(REPLACE(REPLACE(LTRIM(RTRIM(Plate)),N' ',N''),N'-',N'')),N'АВЕКМНОРСТХІ',N'ABEKMHOPCTXI'));
ALTER TABLE dbo.ServiceRuns ADD CONSTRAINT CK_ServiceRuns_Times CHECK(LastHeartbeatAt>=StartedAt AND (StoppedAt IS NULL OR StoppedAt>=LastHeartbeatAt));
GO
