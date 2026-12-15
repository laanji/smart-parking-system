CREATE TABLE dbo.Cities(
 Id int IDENTITY PRIMARY KEY, Code varchar(16) NOT NULL UNIQUE, Name nvarchar(80) NOT NULL,
 Latitude float NOT NULL, Longitude float NOT NULL,
 CONSTRAINT CK_Cities_Coordinates CHECK(Latitude BETWEEN -90 AND 90 AND Longitude BETWEEN -180 AND 180));
INSERT dbo.Cities(Code,Name,Latitude,Longitude)
 VALUES('kyiv',N'Київ',50.4501,30.5234),('lviv',N'Львів',49.8419,24.0315);
ALTER TABLE dbo.Zones ADD CityId int NOT NULL CONSTRAINT DF_Zones_City DEFAULT 1
 REFERENCES dbo.Cities(Id), MonthlyRate decimal(10,2) NULL;
GO
ALTER TABLE dbo.Zones ADD CONSTRAINT CK_Zones_MonthlyRate CHECK(MonthlyRate IS NULL OR MonthlyRate BETWEEN 0 AND 100000);
CREATE TABLE dbo.Favorites(
 UserId int NOT NULL REFERENCES dbo.Users(Id), ZoneId int NOT NULL REFERENCES dbo.Zones(Id),
 CreatedAt datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME(), PRIMARY KEY(UserId,ZoneId));
CREATE TABLE dbo.DemoSeedHistory(Name varchar(60) NOT NULL PRIMARY KEY, AppliedAt datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME());
CREATE TABLE dbo.Leases(
 Id int IDENTITY PRIMARY KEY, UserId int NOT NULL REFERENCES dbo.Users(Id),
 VehicleId int NOT NULL, SpotId int NOT NULL REFERENCES dbo.Spots(Id),
 StartDate date NOT NULL, EndDate date NOT NULL,
 StartAt datetime2(3) NOT NULL, EndAt datetime2(3) NOT NULL, EffectiveEndAt datetime2(3) NOT NULL,
 Price decimal(10,2) NOT NULL, Status varchar(12) NOT NULL DEFAULT 'Active',
 CreatedAt datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME(), ArrivalConfirmedAt datetime2(3) NULL,
 CancelledAt datetime2(3) NULL, CancelReason nvarchar(300) NULL,
 CONSTRAINT FK_Leases_VehicleOwner FOREIGN KEY(VehicleId,UserId) REFERENCES dbo.Vehicles(Id,UserId),
 CONSTRAINT UQ_Leases_Identity UNIQUE(Id,SpotId,UserId,VehicleId),
 CONSTRAINT CK_Leases_Period CHECK(EndDate=DATEADD(MONTH,1,StartDate) AND EndAt>StartAt
  AND EffectiveEndAt>=StartAt AND EffectiveEndAt<=EndAt AND (Status='Cancelled' OR EffectiveEndAt=EndAt)),
 CONSTRAINT CK_Leases_Price CHECK(Price>=0),
 CONSTRAINT CK_Leases_Status CHECK(Status IN('Pending','Active','Cancelled','Expired')),
 CONSTRAINT CK_Leases_Cancellation CHECK(
  (Status='Cancelled' AND CancelledAt IS NOT NULL AND NULLIF(LTRIM(RTRIM(CancelReason)),N'') IS NOT NULL)
  OR (Status<>'Cancelled' AND CancelledAt IS NULL)));
CREATE INDEX IX_Leases_Spot_Period ON dbo.Leases(SpotId,StartAt) INCLUDE(EffectiveEndAt,Status);
CREATE INDEX IX_Leases_User ON dbo.Leases(UserId,Status);
CREATE TABLE dbo.LeasePayments(
 Id int IDENTITY PRIMARY KEY, LeaseId int NOT NULL UNIQUE REFERENCES dbo.Leases(Id),
 Amount decimal(10,2) NOT NULL CHECK(Amount>=0), Reference varchar(40) NOT NULL UNIQUE,
 PaidAt datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME(), Method varchar(12) NOT NULL DEFAULT 'Demo' CHECK(Method='Demo'));
CREATE TABLE dbo.LeaseRefunds(
 Id int IDENTITY PRIMARY KEY, PaymentId int NOT NULL UNIQUE REFERENCES dbo.LeasePayments(Id),
 Amount decimal(10,2) NOT NULL CHECK(Amount>=0), Reference varchar(40) NOT NULL UNIQUE,
 RefundedAt datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME());
ALTER TABLE dbo.ParkingSessions ADD LeaseId int NULL, CoveredSeconds int NOT NULL CONSTRAINT DF_Sessions_Covered DEFAULT 0;
GO
ALTER TABLE dbo.ParkingSessions ADD CONSTRAINT FK_Sessions_LeaseIdentity
 FOREIGN KEY(LeaseId,SpotId,UserId,VehicleId) REFERENCES dbo.Leases(Id,SpotId,UserId,VehicleId);
ALTER TABLE dbo.ParkingSessions DROP CONSTRAINT CK_Sessions_Identity,CK_Sessions_Closed;
ALTER TABLE dbo.ParkingSessions WITH CHECK ADD CONSTRAINT CK_Sessions_Identity CHECK(
 (BookingId IS NULL AND LeaseId IS NULL AND UserId IS NULL AND VehicleId IS NULL) OR
 (UserId IS NOT NULL AND VehicleId IS NOT NULL AND
  ((BookingId IS NOT NULL AND LeaseId IS NULL) OR (BookingId IS NULL AND LeaseId IS NOT NULL))));
ALTER TABLE dbo.ParkingSessions WITH CHECK ADD CONSTRAINT CK_Sessions_Closed CHECK(
 (ExitAt IS NULL AND BillableMinutes IS NULL AND TotalCost IS NULL) OR
 (ExitAt IS NOT NULL AND BillableMinutes IS NOT NULL AND TotalCost IS NOT NULL AND TotalCost>=0
  AND BillableMinutes>=CASE WHEN LeaseId IS NULL THEN 1 ELSE 0 END));
ALTER TABLE dbo.ParkingSessions ADD CONSTRAINT CK_Sessions_Covered CHECK(CoveredSeconds>=0 AND (LeaseId IS NOT NULL OR CoveredSeconds=0));
ALTER TABLE dbo.Bookings ADD CancelReason nvarchar(300) NULL;
ALTER TABLE dbo.Incidents ADD ReportedBy int NULL REFERENCES dbo.Users(Id), Description nvarchar(500) NULL,
 LeaseId int NULL REFERENCES dbo.Leases(Id);
DECLARE @old sysname;
SELECT @old=name FROM sys.check_constraints WHERE parent_object_id=OBJECT_ID('dbo.Incidents')
 AND definition LIKE '%UnauthorizedParking%';
IF @old IS NOT NULL
BEGIN
 DECLARE @dropSql nvarchar(500)=N'ALTER TABLE dbo.Incidents DROP CONSTRAINT '+QUOTENAME(@old);
 EXEC(@dropSql);
END;
ALTER TABLE dbo.Incidents WITH CHECK ADD CONSTRAINT CK_Incidents_Type
 CHECK(Type IN('UnauthorizedParking','NoShow','SensorOffline','UserReport'));
GO
CREATE TRIGGER dbo.TR_Leases_Consistency ON dbo.Leases AFTER INSERT,UPDATE AS
BEGIN
 SET NOCOUNT ON;
 DECLARE @spot int;
 SELECT @spot=s.Id FROM dbo.Spots s WITH(UPDLOCK,HOLDLOCK)
 JOIN (SELECT DISTINCT SpotId FROM inserted) i ON i.SpotId=s.Id ORDER BY s.Id;
 IF EXISTS(SELECT 1 FROM inserted i JOIN deleted d ON d.Id=i.Id
  WHERE i.SpotId<>d.SpotId OR i.UserId<>d.UserId OR i.VehicleId<>d.VehicleId
   OR i.StartAt<>d.StartAt OR i.EndAt<>d.EndAt OR i.StartDate<>d.StartDate OR i.EndDate<>d.EndDate OR i.Price<>d.Price)
  THROW 51008,N'Умови придбаної оренди незмінні; продовження оформлюється окремо.',1;
 IF EXISTS(SELECT 1 FROM inserted i WHERE i.Status='Active'
  AND NOT EXISTS(SELECT 1 FROM dbo.LeasePayments p WHERE p.LeaseId=i.Id))
  THROW 51014,N'Активувати оренду можна лише після оплати.',1;
 IF EXISTS(SELECT 1 FROM inserted i JOIN deleted d ON d.Id=i.Id
  WHERE d.Status IN('Cancelled','Expired') AND i.Status<>d.Status)
  THROW 51015,N'Завершений договір не можна повторно активувати.',1;
 IF EXISTS(SELECT 1 FROM inserted i JOIN dbo.Leases l WITH(UPDLOCK,HOLDLOCK)
  ON l.SpotId=i.SpotId AND l.Id<>i.Id
  WHERE i.Status='Active' AND l.Status='Active' AND i.StartAt<l.EffectiveEndAt AND l.StartAt<i.EffectiveEndAt)
  THROW 51009,N'Це місце вже орендоване на частину вибраного періоду.',1;
 IF EXISTS(SELECT 1 FROM inserted i JOIN dbo.Bookings b ON b.SpotId=i.SpotId
  WHERE i.Status='Active' AND b.Status='Active' AND b.ExpiresAt>i.StartAt AND b.CreatedAt<i.EffectiveEndAt)
  THROW 51010,N'Оренда перетинається з чинною короткою бронею.',1;
 IF EXISTS(SELECT 1 FROM inserted i JOIN dbo.ParkingSessions s ON s.SpotId=i.SpotId
  WHERE NOT EXISTS(SELECT 1 FROM deleted d WHERE d.Id=i.Id AND d.Status='Active') AND i.StartAt<=SYSUTCDATETIME()
   AND s.ExitAt IS NULL)
  THROW 51011,N'Зараз на місці триває стоянка. Оберіть інше місце або майбутній початок.',1;
END;
GO
CREATE TRIGGER dbo.TR_LeasePayments_Amount ON dbo.LeasePayments AFTER INSERT,UPDATE AS
BEGIN
 SET NOCOUNT ON;
 IF EXISTS(SELECT 1 FROM inserted i JOIN deleted d ON d.Id=i.Id
  WHERE i.LeaseId<>d.LeaseId OR i.Amount<>d.Amount OR i.Reference<>d.Reference OR i.PaidAt<>d.PaidAt)
  THROW 51016,N'Запис оплати незмінний; повернення є окремою операцією.',1;
 IF EXISTS(SELECT 1 FROM inserted i JOIN dbo.Leases l ON l.Id=i.LeaseId WHERE i.Amount<>l.Price)
  THROW 51012,N'Сума оплати має відповідати погодженій вартості оренди.',1;
END;
GO
CREATE TRIGGER dbo.TR_LeaseRefunds_Amount ON dbo.LeaseRefunds AFTER INSERT,UPDATE AS
BEGIN
 SET NOCOUNT ON;
 IF EXISTS(SELECT 1 FROM inserted i JOIN dbo.LeasePayments p ON p.Id=i.PaymentId
  JOIN dbo.Leases l ON l.Id=p.LeaseId WHERE i.Amount>p.Amount OR l.Status<>'Cancelled')
  THROW 51013,N'Повернення можливе після скасування й не перевищує оплаченої суми.',1;
END;
GO
CREATE TRIGGER dbo.TR_LeasePayments_NoDelete ON dbo.LeasePayments INSTEAD OF DELETE AS
BEGIN
 THROW 51017,N'Історію оплат абонементів видаляти не можна.',1;
END;
GO
CREATE TRIGGER dbo.TR_LeaseRefunds_NoChange ON dbo.LeaseRefunds INSTEAD OF UPDATE,DELETE AS
BEGIN
 THROW 51018,N'Історію повернень змінювати або видаляти не можна.',1;
END;
GO
CREATE OR ALTER VIEW dbo.vw_SpotAvailability AS
SELECT s.Id,s.ZoneId,s.Number,s.TypeCode,s.IsBlocked,s.BlockReason,se.Id SensorId,se.SerialNumber,se.LastSeenAt,se.BatteryPercent,
 se.StableOccupied,se.RawOccupied,se.IsEnabled,
 CASE WHEN s.IsBlocked=1 THEN 'Blocked'
 WHEN se.Id IS NULL OR se.IsEnabled=0 OR se.StableOccupied IS NULL OR se.LastSeenAt IS NULL
  OR se.LastSeenAt<DATEADD(SECOND,-90,SYSUTCDATETIME()) THEN 'Unknown'
 WHEN se.StableOccupied=1 THEN 'Occupied'
 WHEN EXISTS(SELECT 1 FROM dbo.Leases l WHERE l.SpotId=s.Id AND l.Status='Active'
  AND l.StartAt<=SYSUTCDATETIME() AND l.EffectiveEndAt>SYSUTCDATETIME()) THEN 'Leased'
 WHEN EXISTS(SELECT 1 FROM dbo.Bookings b WHERE b.SpotId=s.Id AND b.Status='Active' AND b.ExpiresAt>SYSUTCDATETIME()) THEN 'Reserved'
 ELSE 'Free' END Status
FROM dbo.Spots s LEFT JOIN dbo.Sensors se ON se.SpotId=s.Id WHERE s.IsActive=1;
GO
CREATE OR ALTER VIEW dbo.vw_ZoneAvailability AS
SELECT z.Id,z.Name,z.Address,z.District,z.Description,z.IsCovered,z.CityId,c.Name CityName,c.Code CityCode,z.MonthlyRate,
 z.Location.Lat Latitude,z.Location.Long Longitude,t.HourlyRate,COUNT(a.Id) TotalSpots,
 SUM(CASE WHEN a.Status='Free' THEN 1 ELSE 0 END) FreeSpots,
 SUM(CASE WHEN a.Status='Occupied' THEN 1 ELSE 0 END) OccupiedSpots,
 SUM(CASE WHEN a.Status='Reserved' THEN 1 ELSE 0 END) ReservedSpots,
 SUM(CASE WHEN a.Status='Leased' THEN 1 ELSE 0 END) LeasedSpots,
 SUM(CASE WHEN a.Status IN('Unknown','Blocked') THEN 1 ELSE 0 END) UnavailableSpots,
 SUM(CASE WHEN a.TypeCode='Charging' THEN 1 ELSE 0 END) ChargingSpots,
 SUM(CASE WHEN a.TypeCode='Accessible' THEN 1 ELSE 0 END) AccessibleSpots
FROM dbo.Zones z JOIN dbo.Cities c ON c.Id=z.CityId
JOIN dbo.Tariffs t ON t.ZoneId=z.Id AND t.ValidTo IS NULL
LEFT JOIN dbo.vw_SpotAvailability a ON a.ZoneId=z.Id WHERE z.IsActive=1
GROUP BY z.Id,z.Name,z.Address,z.District,z.Description,z.IsCovered,z.CityId,c.Name,c.Code,z.MonthlyRate,
 z.Location.Lat,z.Location.Long,t.HourlyRate;
GO
CREATE OR ALTER VIEW dbo.vw_Receipts AS
SELECT ps.Id SessionId,ps.SpotId,ps.UserId,b.Reference BookingReference,v.Plate,z.Name ZoneName,z.CityId,c.Name CityName,
 z.Address,s.Number SpotNumber,ps.LeaseId,ps.CoveredSeconds,
 ps.EntryAt,ps.ExitAt,ps.HourlyRate,ps.BillableMinutes,ps.TotalCost,p.PaidAt,p.Reference PaymentReference,
 CASE WHEN p.Id IS NULL THEN 'Unpaid' ELSE 'Paid' END PaymentStatus
FROM dbo.ParkingSessions ps JOIN dbo.Spots s ON s.Id=ps.SpotId JOIN dbo.Zones z ON z.Id=s.ZoneId
JOIN dbo.Cities c ON c.Id=z.CityId
LEFT JOIN dbo.Bookings b ON b.Id=ps.BookingId LEFT JOIN dbo.Vehicles v ON v.Id=ps.VehicleId
LEFT JOIN dbo.Payments p ON p.SessionId=ps.Id WHERE ps.ExitAt IS NOT NULL;
GO
