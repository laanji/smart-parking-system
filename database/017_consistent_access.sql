-- Policy 2 uses one minute grid. Existing contracts and issued documents retain their policy.
ALTER TABLE dbo.Bookings DROP CONSTRAINT CK_Bookings_Interval;
ALTER TABLE dbo.Bookings ADD CONSTRAINT CK_Bookings_Interval CHECK(BillingVersion IN(0,1,2) AND
 (BillingVersion=0 OR(IsOpenEnded=0 AND EndsAt IS NOT NULL AND EndsAt>ScheduledAt AND ExpiresAt<=EndsAt)
 OR(IsOpenEnded=1 AND EndsAt IS NULL)));
ALTER TABLE dbo.ParkingSessions DROP CONSTRAINT CK_Sessions_ChargeParts;
ALTER TABLE dbo.ParkingSessions ADD CONSTRAINT CK_Sessions_ChargeParts CHECK(BillingVersion IN(0,1,2) AND
 (BillingVersion=0 OR(ExitAt IS NULL AND RegularMinutes IS NULL AND OvertimeMinutes IS NULL AND RegularCost IS NULL AND OvertimeCost IS NULL)
 OR(ExitAt IS NOT NULL AND RegularMinutes IS NOT NULL AND OvertimeMinutes IS NOT NULL AND RegularCost IS NOT NULL AND OvertimeCost IS NOT NULL
 AND RegularMinutes>=0 AND OvertimeMinutes>=0 AND RegularCost>=0 AND OvertimeCost>=0
 AND BillableMinutes=RegularMinutes+OvertimeMinutes AND TotalCost=RegularCost+OvertimeCost)));
ALTER TABLE dbo.BookingChanges ADD ChangeKind varchar(12) NOT NULL CONSTRAINT DF_BookingChange_Kind DEFAULT 'Reschedule',
 OldEndsAt datetime2(3) NULL,NewEndsAt datetime2(3) NULL;
GO
ALTER TABLE dbo.BookingChanges ADD CONSTRAINT CK_BookingChange_Kind CHECK(ChangeKind IN('Reschedule','Extend')),
 CONSTRAINT CK_BookingChange_Extend CHECK(ChangeKind<>'Extend' OR(OldEndsAt IS NOT NULL AND NewEndsAt IS NOT NULL
 AND NewEndsAt>OldEndsAt AND OldScheduledAt=NewScheduledAt AND OldRate=NewRate));

DECLARE @dropBattery nvarchar(max)=N'';
SELECT @dropBattery+=N'ALTER TABLE dbo.ParkingBarriers DROP CONSTRAINT '+QUOTENAME(name)+N';'
 FROM sys.default_constraints WHERE parent_object_id=OBJECT_ID('dbo.ParkingBarriers') AND parent_column_id=COLUMNPROPERTY(OBJECT_ID('dbo.ParkingBarriers'),'BatteryPercent','ColumnId');
SELECT @dropBattery+=N'ALTER TABLE dbo.ParkingBarriers DROP CONSTRAINT '+QUOTENAME(name)+N';'
 FROM sys.check_constraints WHERE parent_object_id=OBJECT_ID('dbo.ParkingBarriers') AND definition LIKE '%BatteryPercent%';
EXEC sys.sp_executesql @dropBattery;
ALTER TABLE dbo.ParkingBarriers DROP COLUMN BatteryPercent;

CREATE TABLE dbo.DeviceSessions(
 Id uniqueidentifier NOT NULL PRIMARY KEY,SensorId int NULL REFERENCES dbo.Sensors(Id),BarrierId int NULL REFERENCES dbo.ParkingBarriers(Id),
 StartedAt datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME(),ClosedAt datetime2(3) NULL,
 CONSTRAINT CK_DeviceSession_Device CHECK((SensorId IS NOT NULL AND BarrierId IS NULL) OR(SensorId IS NULL AND BarrierId IS NOT NULL)),
 CONSTRAINT CK_DeviceSession_Time CHECK(ClosedAt IS NULL OR ClosedAt>=StartedAt),
 CONSTRAINT UQ_DeviceSession_Sensor UNIQUE(Id,SensorId),CONSTRAINT UQ_DeviceSession_Barrier UNIQUE(Id,BarrierId));
CREATE UNIQUE INDEX UX_DeviceSession_SensorActive ON dbo.DeviceSessions(SensorId) WHERE SensorId IS NOT NULL AND ClosedAt IS NULL;
CREATE UNIQUE INDEX UX_DeviceSession_BarrierActive ON dbo.DeviceSessions(BarrierId) WHERE BarrierId IS NOT NULL AND ClosedAt IS NULL;
ALTER TABLE dbo.Sensors ADD DeviceSessionId uniqueidentifier NULL;
ALTER TABLE dbo.ParkingBarriers ADD DeviceSessionId uniqueidentifier NULL;
ALTER TABLE dbo.SensorEvents ADD DeviceSessionId uniqueidentifier NULL;
ALTER TABLE dbo.BarrierEvents ADD DeviceSessionId uniqueidentifier NULL;
GO
ALTER TABLE dbo.Sensors ADD CONSTRAINT FK_Sensor_CurrentSession FOREIGN KEY(DeviceSessionId,Id) REFERENCES dbo.DeviceSessions(Id,SensorId);
ALTER TABLE dbo.ParkingBarriers ADD CONSTRAINT FK_Barrier_CurrentSession FOREIGN KEY(DeviceSessionId,Id) REFERENCES dbo.DeviceSessions(Id,BarrierId);
ALTER TABLE dbo.SensorEvents ADD CONSTRAINT FK_SensorEvent_Session FOREIGN KEY(DeviceSessionId,SensorId) REFERENCES dbo.DeviceSessions(Id,SensorId);
ALTER TABLE dbo.BarrierEvents ADD CONSTRAINT FK_BarrierEvent_Session FOREIGN KEY(DeviceSessionId,BarrierId) REFERENCES dbo.DeviceSessions(Id,BarrierId);
ALTER TABLE dbo.SensorEvents DROP CONSTRAINT UQ_SensorEvents_Sequence;
ALTER TABLE dbo.BarrierEvents DROP CONSTRAINT UQ_BarrierEvent_Sequence;
ALTER TABLE dbo.SensorEvents ADD CONSTRAINT UQ_SensorEvents_Sequence UNIQUE(SensorId,DeviceSessionId,Sequence);
ALTER TABLE dbo.BarrierEvents ADD CONSTRAINT UQ_BarrierEvent_Sequence UNIQUE(BarrierId,DeviceSessionId,Sequence);
ALTER TABLE dbo.BarrierCommands ADD CONSTRAINT UQ_BarrierCommand_Device UNIQUE(Id,BarrierId),
 CONSTRAINT UQ_BarrierCommand_Booking UNIQUE(Id,BookingId),CONSTRAINT UQ_BarrierCommand_Lease UNIQUE(Id,LeaseId),
 CONSTRAINT UQ_BarrierCommand_User UNIQUE(Id,UserId);
ALTER TABLE dbo.BarrierEvents ADD CONSTRAINT FK_BarrierEvent_CommandDevice FOREIGN KEY(CommandId,BarrierId) REFERENCES dbo.BarrierCommands(Id,BarrierId);

ALTER TABLE dbo.CameraEvents ALTER COLUMN BookingId int NULL;
ALTER TABLE dbo.CameraEvents ADD LeaseId int NULL REFERENCES dbo.Leases(Id),UserId int NULL REFERENCES dbo.Users(Id);
GO
-- Populate new metadata without rewriting the original camera facts.
DISABLE TRIGGER dbo.TR_CameraEvents_Immutable ON dbo.CameraEvents;
UPDATE e SET UserId=b.UserId FROM dbo.CameraEvents e JOIN dbo.Bookings b ON b.Id=e.BookingId;
ENABLE TRIGGER dbo.TR_CameraEvents_Immutable ON dbo.CameraEvents;
ALTER TABLE dbo.CameraEvents ADD CONSTRAINT CK_CameraEvent_Order CHECK(
 (BookingId IS NOT NULL AND LeaseId IS NULL) OR(BookingId IS NULL AND LeaseId IS NOT NULL)
 OR(Accepted=0 AND BookingId IS NULL AND LeaseId IS NULL)),
 CONSTRAINT CK_CameraEvent_User CHECK(Accepted=0 OR UserId IS NOT NULL),
 CONSTRAINT FK_CameraEvent_CommandBooking FOREIGN KEY(CommandId,BookingId) REFERENCES dbo.BarrierCommands(Id,BookingId),
 CONSTRAINT FK_CameraEvent_CommandLease FOREIGN KEY(CommandId,LeaseId) REFERENCES dbo.BarrierCommands(Id,LeaseId),
 CONSTRAINT FK_CameraEvent_CommandUser FOREIGN KEY(CommandId,UserId) REFERENCES dbo.BarrierCommands(Id,UserId);
GO
CREATE TRIGGER dbo.TR_CameraEvent_Context ON dbo.CameraEvents AFTER INSERT AS
BEGIN
 IF EXISTS(SELECT 1 FROM inserted i JOIN dbo.BarrierCommands c ON c.Id=i.CommandId JOIN dbo.ParkingBarriers p ON p.Id=c.BarrierId
 JOIN dbo.Spots s ON s.Id=p.SpotId WHERE c.Target<>'Lowered' OR s.ZoneId<>i.ZoneId OR
 ISNULL(c.BookingId,-1)<>ISNULL(i.BookingId,-1) OR ISNULL(c.LeaseId,-1)<>ISNULL(i.LeaseId,-1) OR ISNULL(c.UserId,-1)<>ISNULL(i.UserId,-1))
 THROW 51072,N'Подія камери не відповідає команді, платнику та парковці.',1;
END;
GO
CREATE TRIGGER dbo.TR_BarrierCommand_ContextImmutable ON dbo.BarrierCommands AFTER UPDATE AS
BEGIN
 IF EXISTS(SELECT 1 FROM inserted i JOIN deleted d ON d.Id=i.Id WHERE i.BarrierId<>d.BarrierId OR ISNULL(i.UserId,-1)<>ISNULL(d.UserId,-1)
 OR ISNULL(i.BookingId,-1)<>ISNULL(d.BookingId,-1) OR ISNULL(i.LeaseId,-1)<>ISNULL(d.LeaseId,-1) OR i.RequestKey<>d.RequestKey
 OR i.Target<>d.Target OR i.CreatedAt<>d.CreatedAt)
 THROW 51073,N'Власник, пристрій та замовлення команди доступу незмінні.',1;
END;
GO
CREATE TRIGGER dbo.TR_Barrier_ContextImmutable ON dbo.ParkingBarriers AFTER UPDATE AS
BEGIN
 IF EXISTS(SELECT 1 FROM inserted i JOIN deleted d ON d.Id=i.Id WHERE i.SpotId<>d.SpotId)
 THROW 51074,N'Прив’язка блокіратора до місця незмінна.',1;
END;
GO
CREATE TRIGGER dbo.TR_DeviceSession_History ON dbo.DeviceSessions AFTER UPDATE,DELETE AS
BEGIN
 IF EXISTS(SELECT 1 FROM deleted d LEFT JOIN inserted i ON i.Id=d.Id WHERE i.Id IS NULL OR
 ISNULL(i.SensorId,-1)<>ISNULL(d.SensorId,-1) OR ISNULL(i.BarrierId,-1)<>ISNULL(d.BarrierId,-1)
 OR i.StartedAt<>d.StartedAt OR(d.ClosedAt IS NOT NULL AND (i.ClosedAt IS NULL OR i.ClosedAt<>d.ClosedAt)))
 THROW 51075,N'Історія сеансів пристрою незмінна.',1;
END;
GO
