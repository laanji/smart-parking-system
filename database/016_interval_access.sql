-- New contracts use interval billing. Historical sessions/receipts retain policy 0.
ALTER TABLE dbo.Users ADD EmailVerifiedAt datetime2(3) NULL;
ALTER TABLE dbo.Zones ADD HasEntryCamera bit NOT NULL CONSTRAINT DF_Zones_Camera DEFAULT 0,
 HasArrivalPocket bit NOT NULL CONSTRAINT DF_Zones_Pocket DEFAULT 1;
ALTER TABLE dbo.Bookings ALTER COLUMN VehicleId int NULL;
ALTER TABLE dbo.Leases ALTER COLUMN VehicleId int NULL;
ALTER TABLE dbo.VehicleAccess ALTER COLUMN Label nvarchar(80) NULL;
ALTER TABLE dbo.Bookings ADD EndsAt datetime2(3) NULL, BillingVersion tinyint NOT NULL CONSTRAINT DF_Bookings_Billing DEFAULT 0,
 IsOpenEnded bit NOT NULL CONSTRAINT DF_Bookings_OpenEnded DEFAULT 0;
ALTER TABLE dbo.ParkingSessions ADD PlannedEndAt datetime2(3) NULL,
 BillingVersion tinyint NOT NULL CONSTRAINT DF_Sessions_Billing DEFAULT 0,
 RegularMinutes int NULL, OvertimeMinutes int NULL, RegularCost decimal(10,2) NULL, OvertimeCost decimal(10,2) NULL,
 AccessCommandId uniqueidentifier NULL;
GO
ALTER TABLE dbo.ParkingSessions DROP CONSTRAINT CK_Sessions_Identity;
ALTER TABLE dbo.ParkingSessions ADD CONSTRAINT CK_Sessions_Identity CHECK(
 (UserId IS NULL AND VehicleId IS NULL AND BookingId IS NULL AND LeaseId IS NULL AND ManualIdentified=0) OR
 (UserId IS NOT NULL AND((BookingId IS NOT NULL AND LeaseId IS NULL AND ManualIdentified=0)
 OR(BookingId IS NULL AND LeaseId IS NOT NULL AND ManualIdentified=0)
 OR(BookingId IS NULL AND LeaseId IS NULL AND ManualIdentified=1))));
ALTER TABLE dbo.Bookings ADD CONSTRAINT CK_Bookings_Interval CHECK(BillingVersion IN(0,1) AND
 (BillingVersion=0 OR (IsOpenEnded=0 AND EndsAt IS NOT NULL AND EndsAt>ScheduledAt AND ExpiresAt<=EndsAt)
 OR (IsOpenEnded=1 AND EndsAt IS NULL)));
ALTER TABLE dbo.Bookings DROP CONSTRAINT CK_Bookings_FeeRate;
ALTER TABLE dbo.Bookings ADD CONSTRAINT CK_Bookings_FeeRate CHECK(FinancialVersion=0 OR NoShowFee=ReservedRate OR(ServiceIssue=1 AND NoShowFee=0));
ALTER TABLE dbo.ParkingSessions ADD CONSTRAINT CK_Sessions_ChargeParts CHECK(BillingVersion IN(0,1) AND
 (BillingVersion=0 OR (ExitAt IS NULL AND RegularMinutes IS NULL AND OvertimeMinutes IS NULL AND RegularCost IS NULL AND OvertimeCost IS NULL)
 OR (ExitAt IS NOT NULL AND RegularMinutes IS NOT NULL AND OvertimeMinutes IS NOT NULL AND RegularCost IS NOT NULL AND OvertimeCost IS NOT NULL
 AND RegularMinutes>=0 AND OvertimeMinutes>=0 AND RegularCost>=0 AND OvertimeCost>=0
 AND BillableMinutes=RegularMinutes+OvertimeMinutes AND TotalCost=RegularCost+OvertimeCost)));
CREATE TABLE dbo.EmailVerificationTokens(
 Id bigint IDENTITY PRIMARY KEY,UserId int NOT NULL REFERENCES dbo.Users(Id),TokenHash char(64) NOT NULL UNIQUE,
 CreatedAt datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME(),ExpiresAt datetime2(3) NOT NULL,UsedAt datetime2(3) NULL,
 CONSTRAINT CK_EmailToken_Period CHECK(ExpiresAt>CreatedAt));
CREATE TABLE dbo.PaymentMethods(
 Id int IDENTITY PRIMARY KEY,UserId int NOT NULL REFERENCES dbo.Users(Id),ProviderToken varchar(80) NOT NULL UNIQUE,
 Brand varchar(16) NOT NULL,Last4 char(4) NOT NULL,
 Status varchar(12) NOT NULL CHECK(Status IN('Verified','Removed')),
 CreatedAt datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME(),VerifiedAt datetime2(3) NOT NULL,
 CONSTRAINT UQ_PaymentMethods_User UNIQUE(Id,UserId),
 CONSTRAINT CK_PaymentMethods_Digits CHECK(Last4 NOT LIKE '%[^0-9]%' COLLATE Latin1_General_100_BIN2));
CREATE UNIQUE INDEX UX_PaymentMethods_ActiveUser ON dbo.PaymentMethods(UserId) WHERE Status='Verified';
CREATE TABLE dbo.CardVerifications(
 Id bigint IDENTITY PRIMARY KEY,UserId int NOT NULL REFERENCES dbo.Users(Id),RequestKey uniqueidentifier NOT NULL,
 PaymentMethodId int NULL,Scenario varchar(16) NOT NULL CHECK(Scenario IN('Success','Declined')),
 Amount decimal(9,2) NOT NULL DEFAULT 1,ReturnedAmount decimal(9,2) NOT NULL,
 CreatedAt datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME(),
 CONSTRAINT UQ_CardVerification_Request UNIQUE(UserId,RequestKey),
 CONSTRAINT FK_CardVerification_Method FOREIGN KEY(PaymentMethodId,UserId) REFERENCES dbo.PaymentMethods(Id,UserId),
 CONSTRAINT CK_CardVerification_Result CHECK((Scenario='Success' AND PaymentMethodId IS NOT NULL AND Amount=1 AND ReturnedAmount=1)
 OR (Scenario='Declined' AND PaymentMethodId IS NULL AND Amount=0 AND ReturnedAmount=0)));
CREATE TABLE dbo.ParkingBarriers(
 Id int IDENTITY PRIMARY KEY,SpotId int NOT NULL UNIQUE REFERENCES dbo.Spots(Id),SerialNumber varchar(40) NOT NULL UNIQUE,
 IsSimulated bit NOT NULL DEFAULT 1,IsEnabled bit NOT NULL DEFAULT 1,
 State varchar(12) NOT NULL DEFAULT 'Raised' CHECK(State IN('Raised','Lowered','Unknown','Fault')),
 LastSeenAt datetime2(3) NULL,LastSequence bigint NOT NULL DEFAULT 0,BatteryPercent int NOT NULL DEFAULT 100 CHECK(BatteryPercent BETWEEN 0 AND 100));
CREATE TABLE dbo.BarrierCommands(
 Id uniqueidentifier NOT NULL PRIMARY KEY,BarrierId int NOT NULL REFERENCES dbo.ParkingBarriers(Id),
 UserId int NULL REFERENCES dbo.Users(Id),BookingId int NULL REFERENCES dbo.Bookings(Id),LeaseId int NULL REFERENCES dbo.Leases(Id),
 RequestKey uniqueidentifier NOT NULL UNIQUE,Target varchar(8) NOT NULL CHECK(Target IN('Raised','Lowered')),
 Status varchar(12) NOT NULL DEFAULT 'Pending' CHECK(Status IN('Pending','Executed','Failed','TimedOut')),
 CreatedAt datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME(),ExpiresAt datetime2(3) NOT NULL,
 CompletedAt datetime2(3) NULL,ValidUntil datetime2(3) NULL,ConsumedAt datetime2(3) NULL,Error nvarchar(300) NULL,
 CONSTRAINT CK_BarrierCommand_Order CHECK((Target='Raised' AND UserId IS NULL AND BookingId IS NULL AND LeaseId IS NULL)
 OR(Target='Lowered' AND UserId IS NOT NULL AND ((BookingId IS NOT NULL AND LeaseId IS NULL) OR(LeaseId IS NOT NULL AND BookingId IS NULL)))),
 CONSTRAINT CK_BarrierCommand_Times CHECK(ExpiresAt>CreatedAt AND ((Status='Pending' AND CompletedAt IS NULL) OR(Status<>'Pending' AND CompletedAt IS NOT NULL))),
 CONSTRAINT CK_BarrierCommand_Consumed CHECK(ConsumedAt IS NULL OR(Status='Executed' AND Target='Lowered')));
CREATE UNIQUE INDEX UX_BarrierCommand_Pending ON dbo.BarrierCommands(BarrierId) WHERE Status='Pending';
CREATE TABLE dbo.BarrierEvents(
 Id bigint IDENTITY PRIMARY KEY,EventId uniqueidentifier NOT NULL UNIQUE,BarrierId int NOT NULL REFERENCES dbo.ParkingBarriers(Id),
 Sequence bigint NOT NULL,CommandId uniqueidentifier NULL REFERENCES dbo.BarrierCommands(Id),
 State varchar(12) NOT NULL CHECK(State IN('Raised','Lowered','Unknown','Fault')),Accepted bit NOT NULL,
 ReceivedAt datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME(),
 CONSTRAINT UQ_BarrierEvent_Sequence UNIQUE(BarrierId,Sequence));
ALTER TABLE dbo.ParkingSessions ADD CONSTRAINT FK_Session_AccessCommand FOREIGN KEY(AccessCommandId) REFERENCES dbo.BarrierCommands(Id);
ALTER TABLE dbo.ParkingSessions ADD CONSTRAINT CK_Session_ConfirmedAccess CHECK(BillingVersion=0 OR(UserId IS NOT NULL AND AccessCommandId IS NOT NULL AND ManualIdentified=0));
ALTER TABLE dbo.ParkingSessions ADD CONSTRAINT CK_Session_ChargeFormula CHECK(BillingVersion=0 OR ExitAt IS NULL OR
 (RegularCost=ROUND(RegularMinutes*HourlyRate/60,2) AND OvertimeCost=ROUND(OvertimeMinutes*HourlyRate*4/60,2)));
CREATE UNIQUE INDEX UX_Session_AccessCommand ON dbo.ParkingSessions(AccessCommandId) WHERE AccessCommandId IS NOT NULL;
DROP INDEX IX_Bookings_Schedule ON dbo.Bookings;
CREATE INDEX IX_Bookings_Schedule ON dbo.Bookings(SpotId,ScheduledAt) INCLUDE(EndsAt,ExpiresAt,Status,UserId,VehicleId,IsOpenEnded);
CREATE INDEX IX_BarrierCommands_User ON dbo.BarrierCommands(UserId,CreatedAt DESC) INCLUDE(Status,BookingId,LeaseId,Target,BarrierId);
CREATE INDEX IX_BarrierCommands_Access ON dbo.BarrierCommands(BarrierId,Status,ValidUntil) INCLUDE(ConsumedAt,Target);
CREATE INDEX IX_EmailTokens_User ON dbo.EmailVerificationTokens(UserId,CreatedAt DESC);
CREATE TABLE dbo.CameraEvents(
 EventId uniqueidentifier NOT NULL PRIMARY KEY,ZoneId int NOT NULL REFERENCES dbo.Zones(Id),BookingId int NOT NULL REFERENCES dbo.Bookings(Id),
 Plate nvarchar(20) NOT NULL,Accepted bit NOT NULL,CommandId uniqueidentifier NULL REFERENCES dbo.BarrierCommands(Id),
 Reason nvarchar(300) NOT NULL,ReceivedAt datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME(),
 CONSTRAINT CK_CameraEvent_Result CHECK((Accepted=1 AND CommandId IS NOT NULL) OR(Accepted=0 AND CommandId IS NULL)));
ALTER TABLE dbo.ServiceReplacements ADD OfferedRate decimal(9,2) NULL,OfferExpiresAt datetime2(3) NULL,
 IsAutomatic bit NOT NULL CONSTRAINT DF_Replacement_Auto DEFAULT 0,
 DistanceMeters int NULL,
 CONSTRAINT CK_Replacement_Price CHECK(OfferedRate IS NULL OR OfferedRate>=0),
 CONSTRAINT CK_Replacement_Distance CHECK(DistanceMeters IS NULL OR DistanceMeters>=0);
ALTER TABLE dbo.ServiceReplacements ALTER COLUMN OfferedBy int NULL;
GO
UPDATE dbo.Zones SET HasEntryCamera=1 WHERE IsCovered=1;
INSERT dbo.ParkingBarriers(SpotId,SerialNumber,State,LastSeenAt)
 SELECT s.Id,CONCAT('BL-',s.Id),CASE WHEN se.RawOccupied=1 OR se.StableOccupied=1 THEN 'Lowered' ELSE 'Raised' END,SYSUTCDATETIME()
 FROM dbo.Spots s LEFT JOIN dbo.Sensors se ON se.SpotId=s.Id;
GO
CREATE OR ALTER TRIGGER dbo.TR_Bookings_Schedule ON dbo.Bookings AFTER INSERT,UPDATE AS
BEGIN
 SET NOCOUNT ON;DECLARE @spot int;
 SELECT @spot=s.Id FROM dbo.Spots s WITH(UPDLOCK,HOLDLOCK) JOIN inserted i ON i.SpotId=s.Id ORDER BY s.Id;
 IF EXISTS(SELECT 1 FROM inserted i JOIN dbo.Bookings b WITH(UPDLOCK,HOLDLOCK) ON b.Id<>i.Id
 WHERE i.Status IN('Active','Fulfilled') AND b.Status IN('Active','Fulfilled')
 AND (i.SpotId=b.SpotId OR i.UserId=b.UserId OR (i.VehicleId IS NOT NULL AND i.VehicleId=b.VehicleId))
 AND i.ScheduledAt<COALESCE(b.EndsAt,CASE WHEN b.IsOpenEnded=1 THEN CONVERT(datetime2,'9999-12-31') ELSE b.ExpiresAt END)
 AND b.ScheduledAt<COALESCE(i.EndsAt,CASE WHEN i.IsOpenEnded=1 THEN CONVERT(datetime2,'9999-12-31') ELSE i.ExpiresAt END)
 AND (b.Status='Active' OR EXISTS(SELECT 1 FROM dbo.ParkingSessions ps WHERE ps.BookingId=b.Id AND ps.ExitAt IS NULL))
 AND (i.Status='Active' OR EXISTS(SELECT 1 FROM dbo.ParkingSessions ps WHERE ps.BookingId=i.Id AND ps.ExitAt IS NULL)))
 THROW 51025,N'Інтервали місця, користувача або автомобіля перетинаються.',1;
 IF EXISTS(SELECT 1 FROM inserted i JOIN dbo.Leases l ON l.SpotId=i.SpotId WHERE i.Status='Active' AND l.Status='Active'
 AND i.ScheduledAt<l.EffectiveEndAt AND l.StartAt<COALESCE(i.EndsAt,CASE WHEN i.IsOpenEnded=1 THEN CONVERT(datetime2,'9999-12-31') ELSE i.ExpiresAt END))
 THROW 51026,N'Місце орендоване на цей час.',1;
END;
GO
CREATE OR ALTER TRIGGER dbo.TR_Sessions_Consistency ON dbo.ParkingSessions AFTER INSERT,UPDATE AS
BEGIN
 SET NOCOUNT ON;
 IF EXISTS(SELECT 1 FROM inserted i JOIN dbo.Spots s ON s.Id=i.SpotId JOIN dbo.Tariffs t ON t.Id=i.TariffId
 WHERE t.ZoneId<>s.ZoneId OR (i.HourlyRate<>t.HourlyRate AND NOT EXISTS(
 SELECT 1 FROM dbo.Bookings b WHERE b.Id=i.BookingId AND b.TariffId=i.TariffId AND b.ReservedRate=i.HourlyRate)))
 THROW 51001,N'Тариф сесії не відповідає парковці або погодженій ціні бронювання.',1;
 IF EXISTS(SELECT 1 FROM inserted i JOIN dbo.SessionReceipts p ON p.SessionId=i.Id WHERE i.ExitAt IS NULL OR i.TotalCost IS NULL OR i.TotalCost<>p.Amount)
 THROW 51002,N'Суму виданої квитанції змінювати не можна.',1;
 IF EXISTS(SELECT 1 FROM inserted i LEFT JOIN dbo.Bookings b ON b.Id=i.BookingId LEFT JOIN dbo.Leases l ON l.Id=i.LeaseId
 WHERE(i.BookingId IS NOT NULL AND (b.UserId<>i.UserId OR b.SpotId<>i.SpotId OR ISNULL(b.VehicleId,-1)<>ISNULL(i.VehicleId,-1)))
 OR(i.LeaseId IS NOT NULL AND (NOT EXISTS(SELECT 1 FROM deleted d WHERE d.Id=i.Id) OR EXISTS(SELECT 1 FROM deleted d WHERE d.Id=i.Id AND d.ExitAt IS NULL)) AND (l.UserId<>i.UserId OR l.SpotId<>i.SpotId OR ISNULL(l.VehicleId,-1)<>ISNULL(i.VehicleId,-1))))
 THROW 51065,N'Сесія повинна відповідати платнику та місцю замовлення.',1;
 IF EXISTS(SELECT 1 FROM inserted i LEFT JOIN dbo.BarrierCommands c ON c.Id=i.AccessCommandId LEFT JOIN dbo.ParkingBarriers p ON p.Id=c.BarrierId
 WHERE i.AccessCommandId IS NOT NULL AND (c.UserId<>i.UserId OR p.SpotId<>i.SpotId OR c.Status<>'Executed' OR c.Target<>'Lowered'))
 THROW 51066,N'Сесію не підтверджено виконаною командою доступу.',1;
END;
GO
CREATE TRIGGER dbo.TR_BarrierCommands_Identity ON dbo.BarrierCommands AFTER INSERT,UPDATE AS
BEGIN
 IF EXISTS(SELECT 1 FROM inserted i LEFT JOIN dbo.Bookings b ON b.Id=i.BookingId LEFT JOIN dbo.Leases l ON l.Id=i.LeaseId
 JOIN dbo.ParkingBarriers p ON p.Id=i.BarrierId WHERE i.Target='Lowered' AND (i.Status='Pending' OR(i.Status='Executed' AND i.ConsumedAt IS NULL AND i.ValidUntil>SYSUTCDATETIME())) AND
 ((i.BookingId IS NOT NULL AND (b.UserId<>i.UserId OR b.SpotId<>p.SpotId)) OR(i.LeaseId IS NOT NULL AND(l.UserId<>i.UserId OR l.SpotId<>p.SpotId))))
 THROW 51067,N'Команда доступу не відповідає власнику та місцю замовлення.',1;
END;
GO
CREATE OR ALTER VIEW dbo.vw_SpotAvailability AS
SELECT s.Id,s.ZoneId,s.Number,s.TypeCode,s.IsBlocked,s.BlockReason,se.Id SensorId,se.SerialNumber,se.LastSeenAt,se.BatteryPercent,
 se.StableOccupied,se.RawOccupied,se.IsEnabled,p.Id BarrierId,p.State BarrierState,p.IsEnabled BarrierEnabled,p.LastSeenAt BarrierLastSeenAt,
 CASE WHEN s.IsBlocked=1 OR EXISTS(SELECT 1 FROM dbo.MaintenanceWindows m WHERE m.ZoneId=s.ZoneId AND m.CancelledAt IS NULL AND m.StartsAt<=SYSUTCDATETIME() AND m.EndsAt>SYSUTCDATETIME()) THEN 'Blocked'
 WHEN se.Id IS NULL OR se.IsEnabled=0 OR se.StableOccupied IS NULL OR se.LastSeenAt IS NULL OR se.LastSeenAt<DATEADD(SECOND,-90,SYSUTCDATETIME()) THEN 'Unknown'
 WHEN se.StableOccupied=1 THEN 'Occupied'
 WHEN p.Id IS NULL OR p.IsEnabled=0 OR p.State IN('Fault','Unknown') OR p.LastSeenAt IS NULL OR p.LastSeenAt<DATEADD(SECOND,-90,SYSUTCDATETIME()) THEN 'Unknown'
 WHEN EXISTS(SELECT 1 FROM dbo.Leases l WHERE l.SpotId=s.Id AND l.Status='Active' AND l.StartAt<=SYSUTCDATETIME() AND l.EffectiveEndAt>SYSUTCDATETIME()) THEN 'Leased'
 WHEN EXISTS(SELECT 1 FROM dbo.Bookings b WHERE b.SpotId=s.Id AND b.Status='Active' AND b.ScheduledAt<=SYSUTCDATETIME() AND b.ExpiresAt>SYSUTCDATETIME()) THEN 'Reserved'
 WHEN p.State<>'Raised' THEN 'Unknown' ELSE 'Free' END Status
FROM dbo.Spots s LEFT JOIN dbo.Sensors se ON se.SpotId=s.Id LEFT JOIN dbo.ParkingBarriers p ON p.SpotId=s.Id WHERE s.IsActive=1;
GO
-- Refresh and enrich the current receipt view without renaming its public columns.
DECLARE @view nvarchar(max)=OBJECT_DEFINITION(OBJECT_ID('dbo.vw_Receipts'));
SET @view=N'ALTER '+SUBSTRING(@view,CHARINDEX('VIEW',UPPER(@view)),LEN(@view));
SET @view=REPLACE(@view,'ps.BillableMinutes,ps.TotalCost','ps.BillableMinutes,ps.TotalCost,ps.PlannedEndAt,ps.BillingVersion,ps.RegularMinutes,ps.OvertimeMinutes,ps.RegularCost,ps.OvertimeCost');
EXEC(@view);
GO
-- The lease trigger uses the entire reservation interval, not only its arrival window.
DECLARE @trigger nvarchar(max)=OBJECT_DEFINITION(OBJECT_ID('dbo.TR_Leases_Consistency'));
SET @trigger=N'ALTER '+SUBSTRING(@trigger,CHARINDEX('TRIGGER',UPPER(@trigger)),LEN(@trigger));
SET @trigger=REPLACE(@trigger,'b.ExpiresAt>i.StartAt','COALESCE(b.EndsAt,CASE WHEN b.IsOpenEnded=1 THEN CONVERT(datetime2,''9999-12-31'') ELSE b.ExpiresAt END)>i.StartAt');
EXEC(@trigger);
GO
CREATE TRIGGER dbo.TR_CardVerifications_Immutable ON dbo.CardVerifications INSTEAD OF UPDATE,DELETE AS
BEGIN THROW 51068,N'Історія перевірок карток незмінна.',1; END;
GO
CREATE TRIGGER dbo.TR_Spots_AccessHardware ON dbo.Spots AFTER INSERT AS
BEGIN
 INSERT dbo.ParkingBarriers(SpotId,SerialNumber,LastSeenAt) SELECT Id,CONCAT('BL-',Id),SYSUTCDATETIME() FROM inserted;
END;
GO
CREATE TRIGGER dbo.TR_Barrier_SafeRaise ON dbo.ParkingBarriers AFTER UPDATE AS
BEGIN
 IF EXISTS(SELECT 1 FROM inserted i JOIN deleted d ON d.Id=i.Id
 WHERE i.State='Raised' AND d.State<>'Raised' AND NOT EXISTS(
 SELECT 1 FROM dbo.Sensors se WHERE se.SpotId=i.SpotId AND se.IsEnabled=1 AND se.RawOccupied=0 AND se.StableOccupied=0
 AND se.LastSeenAt>=DATEADD(SECOND,-90,SYSUTCDATETIME())))
 THROW 51069,N'Блокіратор не можна піднімати без підтвердження відсутності авто.',1;
END;
GO
CREATE TRIGGER dbo.TR_CameraEvents_Immutable ON dbo.CameraEvents INSTEAD OF UPDATE,DELETE AS
BEGIN THROW 51070,N'Історія перевірки номерів незмінна.',1; END;
GO
CREATE TRIGGER dbo.TR_Session_BillingHistory ON dbo.ParkingSessions AFTER UPDATE AS
BEGIN
 IF EXISTS(SELECT 1 FROM inserted i JOIN deleted d ON d.Id=i.Id JOIN dbo.SessionReceipts r ON r.SessionId=i.Id
 WHERE i.HourlyRate<>d.HourlyRate OR i.EntryAt<>d.EntryAt OR ISNULL(i.ExitAt,'19000101')<>ISNULL(d.ExitAt,'19000101')
 OR ISNULL(i.PlannedEndAt,'19000101')<>ISNULL(d.PlannedEndAt,'19000101') OR i.BillingVersion<>d.BillingVersion
 OR ISNULL(i.RegularMinutes,-1)<>ISNULL(d.RegularMinutes,-1) OR ISNULL(i.OvertimeMinutes,-1)<>ISNULL(d.OvertimeMinutes,-1)
 OR ISNULL(i.RegularCost,-1)<>ISNULL(d.RegularCost,-1) OR ISNULL(i.OvertimeCost,-1)<>ISNULL(d.OvertimeCost,-1))
 THROW 51071,N'Умови та частини виданої квитанції незмінні; виправлення оформлюється окремо.',1;
END;
GO
