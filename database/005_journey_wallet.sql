-- Arrival windows and an auditable demonstration wallet. Historical payments remain intact.
ALTER TABLE dbo.Users ADD DefaultVehicleId int NULL;
ALTER TABLE dbo.Users ADD CONSTRAINT FK_Users_DefaultVehicle FOREIGN KEY(DefaultVehicleId,Id) REFERENCES dbo.Vehicles(Id,UserId);
ALTER TABLE dbo.Bookings ADD ScheduledAt datetime2(3) NULL,TariffId int NULL REFERENCES dbo.Tariffs(Id),
 ReservedRate decimal(9,2) NOT NULL DEFAULT 0,NoShowFee decimal(10,2) NOT NULL DEFAULT 0,
 FinancialVersion bit NOT NULL DEFAULT 0,ServiceIssue bit NOT NULL DEFAULT 0,RequestKey uniqueidentifier NULL;
GO
UPDATE b SET ScheduledAt=b.CreatedAt,TariffId=t.Id,ReservedRate=t.HourlyRate
 FROM dbo.Bookings b JOIN dbo.Spots s ON s.Id=b.SpotId JOIN dbo.Tariffs t ON t.ZoneId=s.ZoneId AND t.ValidTo IS NULL;
ALTER TABLE dbo.Bookings ALTER COLUMN ScheduledAt datetime2(3) NOT NULL;
ALTER TABLE dbo.Bookings ADD CONSTRAINT CK_Bookings_Arrival CHECK(ExpiresAt>ScheduledAt AND NoShowFee>=0 AND ReservedRate>=0);
DROP INDEX UX_Bookings_ActiveSpot ON dbo.Bookings;
DROP INDEX UX_Bookings_ActiveUser ON dbo.Bookings;
CREATE INDEX IX_Bookings_Schedule ON dbo.Bookings(SpotId,ScheduledAt) INCLUDE(ExpiresAt,Status,UserId);
CREATE UNIQUE INDEX UX_Bookings_Request ON dbo.Bookings(UserId,RequestKey) WHERE RequestKey IS NOT NULL;
ALTER TABLE dbo.ParkingSessions ADD NeedsReview bit NOT NULL DEFAULT 0,ReviewReason nvarchar(300) NULL,
 ReviewedAt datetime2(3) NULL,ReviewedBy int NULL REFERENCES dbo.Users(Id);
ALTER TABLE dbo.Leases ADD CONSTRAINT UQ_Leases_User UNIQUE(Id,UserId);
ALTER TABLE dbo.ParkingSessions DROP CONSTRAINT FK_Sessions_LeaseIdentity;
ALTER TABLE dbo.ParkingSessions ADD CONSTRAINT FK_Sessions_LeaseOwner FOREIGN KEY(LeaseId,UserId) REFERENCES dbo.Leases(Id,UserId);
ALTER TABLE dbo.ParkingSessions ADD CONSTRAINT FK_Sessions_VehicleOwner FOREIGN KEY(VehicleId,UserId) REFERENCES dbo.Vehicles(Id,UserId);
CREATE TABLE dbo.BookingFees(
 Id int IDENTITY PRIMARY KEY,BookingId int NOT NULL UNIQUE REFERENCES dbo.Bookings(Id),UserId int NOT NULL REFERENCES dbo.Users(Id),
 Amount decimal(10,2) NOT NULL CHECK(Amount>=0),CreatedAt datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME());
CREATE TABLE dbo.WalletEntries(
 Id bigint IDENTITY PRIMARY KEY,UserId int NOT NULL REFERENCES dbo.Users(Id),Kind varchar(20) NOT NULL,
 Amount decimal(12,2) NOT NULL CHECK(Amount<>0),OperationKey varchar(100) NOT NULL,
 SessionId int NULL REFERENCES dbo.ParkingSessions(Id),LeaseId int NULL REFERENCES dbo.Leases(Id),FeeId int NULL REFERENCES dbo.BookingFees(Id),
 CreatedAt datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME(),CONSTRAINT UQ_Wallet_Operation UNIQUE(UserId,OperationKey),
 CONSTRAINT CK_Wallet_Sign CHECK((Kind IN('TopUp','LeaseRefund') AND Amount>0) OR (Kind IN('SessionDebit','LeaseDebit','NoShowDebit') AND Amount<0)),
 CONSTRAINT CK_Wallet_Reference CHECK(
 (Kind='TopUp' AND SessionId IS NULL AND LeaseId IS NULL AND FeeId IS NULL) OR
 (Kind='SessionDebit' AND SessionId IS NOT NULL AND LeaseId IS NULL AND FeeId IS NULL) OR
 (Kind IN('LeaseDebit','LeaseRefund') AND LeaseId IS NOT NULL AND SessionId IS NULL AND FeeId IS NULL) OR
 (Kind='NoShowDebit' AND FeeId IS NOT NULL AND SessionId IS NULL AND LeaseId IS NULL)));
CREATE INDEX IX_Wallet_User ON dbo.WalletEntries(UserId,Id);
CREATE UNIQUE INDEX UX_Wallet_LeaseDebit ON dbo.WalletEntries(LeaseId) WHERE Kind='LeaseDebit';
CREATE UNIQUE INDEX UX_Wallet_LeaseRefund ON dbo.WalletEntries(LeaseId) WHERE Kind='LeaseRefund';
CREATE TABLE dbo.WalletHolds(
 Id int IDENTITY PRIMARY KEY,UserId int NOT NULL REFERENCES dbo.Users(Id),BookingId int NULL REFERENCES dbo.Bookings(Id),
 SessionId int NULL REFERENCES dbo.ParkingSessions(Id),Amount decimal(12,2) NOT NULL CHECK(Amount>=0),
 Status varchar(12) NOT NULL DEFAULT 'Active' CHECK(Status IN('Active','Released','Settled')),
 CreatedAt datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME(),ReleasedAt datetime2(3) NULL,
 CONSTRAINT CK_Holds_Reference CHECK(BookingId IS NOT NULL OR SessionId IS NOT NULL),
 CONSTRAINT CK_Holds_Closed CHECK((Status='Active' AND ReleasedAt IS NULL) OR (Status<>'Active' AND ReleasedAt IS NOT NULL)));
CREATE UNIQUE INDEX UX_Holds_Booking ON dbo.WalletHolds(BookingId) WHERE BookingId IS NOT NULL;
CREATE UNIQUE INDEX UX_Holds_Session ON dbo.WalletHolds(SessionId) WHERE SessionId IS NOT NULL;
CREATE INDEX IX_Holds_User ON dbo.WalletHolds(UserId,Status) INCLUDE(Amount);
CREATE TABLE dbo.Notifications(
 Id bigint IDENTITY PRIMARY KEY,UserId int NOT NULL REFERENCES dbo.Users(Id),EventKey varchar(100) NOT NULL,
 Message nvarchar(500) NOT NULL,Link varchar(30) NOT NULL CHECK(Link IN('#trips','#leases','#profile','#wallet')),
 CreatedAt datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME(),ReadAt datetime2(3) NULL,CONSTRAINT UQ_Notifications_Event UNIQUE(UserId,EventKey));
CREATE TABLE dbo.MaintenanceWindows(
 Id int IDENTITY PRIMARY KEY,ZoneId int NOT NULL REFERENCES dbo.Zones(Id),StartsAt datetime2(3) NOT NULL,EndsAt datetime2(3) NOT NULL,
 Reason nvarchar(300) NOT NULL,CreatedBy int NOT NULL REFERENCES dbo.Users(Id),CreatedAt datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME(),CancelledAt datetime2(3) NULL,
 CONSTRAINT CK_Maintenance_Period CHECK(EndsAt>StartsAt AND LEN(LTRIM(RTRIM(Reason)))>=5));
CREATE INDEX IX_Maintenance_Zone ON dbo.MaintenanceWindows(ZoneId,StartsAt) INCLUDE(EndsAt,CancelledAt);
CREATE TABLE dbo.ServiceReplacements(
 Id int IDENTITY PRIMARY KEY,UserId int NOT NULL REFERENCES dbo.Users(Id),BookingId int NULL REFERENCES dbo.Bookings(Id),LeaseId int NULL REFERENCES dbo.Leases(Id),
 OldSpotId int NOT NULL REFERENCES dbo.Spots(Id),NewSpotId int NOT NULL REFERENCES dbo.Spots(Id),OfferedBy int NOT NULL REFERENCES dbo.Users(Id),
 Reason nvarchar(300) NOT NULL,Status varchar(12) NOT NULL DEFAULT 'Offered' CHECK(Status IN('Offered','Accepted','Declined')),
 CreatedAt datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME(),RespondedAt datetime2(3) NULL,
 CONSTRAINT CK_Replacements_Reference CHECK((BookingId IS NULL AND LeaseId IS NOT NULL) OR (BookingId IS NOT NULL AND LeaseId IS NULL)),
 CONSTRAINT CK_Replacements_Different CHECK(OldSpotId<>NewSpotId));
GO
CREATE TRIGGER dbo.TR_Wallet_Immutable ON dbo.WalletEntries INSTEAD OF UPDATE,DELETE AS
BEGIN THROW 51019,N'Історія балансу незмінна.',1; END;
GO
CREATE TRIGGER dbo.TR_Wallet_Integrity ON dbo.WalletEntries AFTER INSERT AS
BEGIN
 SET NOCOUNT ON;DECLARE @user int;
 SELECT @user=u.Id FROM dbo.Users u WITH(UPDLOCK,HOLDLOCK) JOIN inserted i ON i.UserId=u.Id ORDER BY u.Id;
 IF EXISTS(SELECT 1 FROM dbo.WalletEntries w WHERE w.UserId IN(SELECT UserId FROM inserted) GROUP BY w.UserId HAVING SUM(w.Amount)<0)
  THROW 51020,N'Недостатньо коштів.',1;
 IF EXISTS(SELECT 1 FROM inserted i LEFT JOIN dbo.ParkingSessions s ON s.Id=i.SessionId LEFT JOIN dbo.Leases l ON l.Id=i.LeaseId LEFT JOIN dbo.BookingFees f ON f.Id=i.FeeId
  WHERE (i.SessionId IS NOT NULL AND s.UserId<>i.UserId) OR (i.LeaseId IS NOT NULL AND l.UserId<>i.UserId) OR (i.FeeId IS NOT NULL AND f.UserId<>i.UserId))
  THROW 51021,N'Операція належить іншому користувачу.',1;
 IF EXISTS(SELECT 1 FROM dbo.WalletEntries w JOIN dbo.ParkingSessions s ON s.Id=w.SessionId WHERE w.Kind='SessionDebit' AND s.Id IN(SELECT SessionId FROM inserted)
  GROUP BY s.Id,s.TotalCost HAVING -SUM(w.Amount)>s.TotalCost) THROW 51022,N'Списання перевищує суму стоянки.',1;
END;
GO
CREATE TRIGGER dbo.TR_Holds_Integrity ON dbo.WalletHolds AFTER INSERT,UPDATE AS
BEGIN
 SET NOCOUNT ON;DECLARE @user int;
 SELECT @user=u.Id FROM dbo.Users u WITH(UPDLOCK,HOLDLOCK) JOIN inserted i ON i.UserId=u.Id ORDER BY u.Id;
 IF EXISTS(SELECT 1 FROM dbo.WalletHolds h WHERE h.Status='Active' AND h.UserId IN(SELECT UserId FROM inserted) GROUP BY h.UserId
 HAVING SUM(h.Amount)>(SELECT COALESCE(SUM(w.Amount),0) FROM dbo.WalletEntries w WHERE w.UserId=h.UserId))
  THROW 51023,N'Недостатньо доступних коштів для резерву.',1;
 IF EXISTS(SELECT 1 FROM inserted i LEFT JOIN dbo.Bookings b ON b.Id=i.BookingId LEFT JOIN dbo.ParkingSessions s ON s.Id=i.SessionId
 WHERE (i.BookingId IS NOT NULL AND b.UserId<>i.UserId) OR (i.SessionId IS NOT NULL AND s.UserId<>i.UserId)
 OR (i.BookingId IS NOT NULL AND i.SessionId IS NOT NULL AND s.BookingId<>i.BookingId)) THROW 51024,N'Резерв не відповідає замовленню.',1;
END;
GO
CREATE TRIGGER dbo.TR_Bookings_Schedule ON dbo.Bookings AFTER INSERT,UPDATE AS
BEGIN
 SET NOCOUNT ON;DECLARE @spot int;
 SELECT @spot=s.Id FROM dbo.Spots s WITH(UPDLOCK,HOLDLOCK) JOIN inserted i ON i.SpotId=s.Id ORDER BY s.Id;
 IF EXISTS(SELECT 1 FROM inserted i JOIN dbo.Bookings b WITH(UPDLOCK,HOLDLOCK) ON b.Id<>i.Id WHERE i.Status='Active' AND b.Status='Active'
 AND (i.SpotId=b.SpotId OR i.UserId=b.UserId) AND i.ScheduledAt<b.ExpiresAt AND b.ScheduledAt<i.ExpiresAt)
 THROW 51025,N'Вікна прибуття перетинаються.',1;
 IF EXISTS(SELECT 1 FROM inserted i JOIN dbo.Leases l ON l.SpotId=i.SpotId WHERE i.Status='Active' AND l.Status='Active'
 AND i.ScheduledAt<l.EffectiveEndAt AND l.StartAt<i.ExpiresAt) THROW 51026,N'Місце орендоване на цей час.',1;
END;
GO
-- Generated lease rules
CREATE OR ALTER TRIGGER dbo.TR_Leases_Consistency ON dbo.Leases AFTER INSERT,UPDATE AS
BEGIN
 SET NOCOUNT ON;
 DECLARE @spot int;
 SELECT @spot=s.Id FROM dbo.Spots s WITH(UPDLOCK,HOLDLOCK)
 JOIN (SELECT DISTINCT SpotId FROM inserted) i ON i.SpotId=s.Id ORDER BY s.Id;
 IF EXISTS(SELECT 1 FROM inserted i JOIN deleted d ON d.Id=i.Id
  WHERE i.UserId<>d.UserId
   OR i.StartAt<>d.StartAt OR i.EndAt<>d.EndAt OR i.StartDate<>d.StartDate OR i.EndDate<>d.EndDate OR i.Price<>d.Price)
  THROW 51008,N'Умови придбаної оренди незмінні; продовження оформлюється окремо.',1;
 IF EXISTS(SELECT 1 FROM inserted i JOIN deleted d ON d.Id=i.Id WHERE i.SpotId<>d.SpotId
  AND NOT EXISTS(SELECT 1 FROM dbo.ServiceReplacements r WHERE r.LeaseId=i.Id AND r.OldSpotId=d.SpotId AND r.NewSpotId=i.SpotId AND r.Status='Accepted'))
  THROW 51027,N'Заміна місця потребує прийнятої пропозиції.',1;
 IF EXISTS(SELECT 1 FROM inserted i JOIN deleted d ON d.Id=i.Id JOIN dbo.ParkingSessions s ON s.LeaseId=i.Id AND s.ExitAt IS NULL
  WHERE i.SpotId<>d.SpotId OR i.VehicleId<>d.VehicleId) THROW 51028,N'Спочатку завершіть стоянку.',1;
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
  WHERE i.Status='Active' AND b.Status='Active' AND b.ExpiresAt>i.StartAt AND b.ScheduledAt<i.EffectiveEndAt)
  THROW 51010,N'Оренда перетинається з чинною короткою бронею.',1;
 IF EXISTS(SELECT 1 FROM inserted i JOIN dbo.ParkingSessions s ON s.SpotId=i.SpotId
  WHERE NOT EXISTS(SELECT 1 FROM deleted d WHERE d.Id=i.Id AND d.Status='Active') AND i.StartAt<=SYSUTCDATETIME()
   AND s.ExitAt IS NULL)
  THROW 51011,N'Зараз на місці триває стоянка. Оберіть інше місце або майбутній початок.',1;
END;
GO
CREATE OR ALTER VIEW dbo.vw_SpotAvailability AS
SELECT s.Id,s.ZoneId,s.Number,s.TypeCode,s.IsBlocked,s.BlockReason,se.Id SensorId,se.SerialNumber,se.LastSeenAt,se.BatteryPercent,
 se.StableOccupied,se.RawOccupied,se.IsEnabled,
 CASE WHEN s.IsBlocked=1 OR EXISTS(SELECT 1 FROM dbo.MaintenanceWindows m WHERE m.ZoneId=s.ZoneId AND m.CancelledAt IS NULL AND m.StartsAt<=SYSUTCDATETIME() AND m.EndsAt>SYSUTCDATETIME()) THEN 'Blocked'
 WHEN se.Id IS NULL OR se.IsEnabled=0 OR se.StableOccupied IS NULL OR se.LastSeenAt IS NULL
  OR se.LastSeenAt<DATEADD(SECOND,-90,SYSUTCDATETIME()) THEN 'Unknown'
 WHEN se.StableOccupied=1 THEN 'Occupied'
 WHEN EXISTS(SELECT 1 FROM dbo.Leases l WHERE l.SpotId=s.Id AND l.Status='Active'
  AND l.StartAt<=SYSUTCDATETIME() AND l.EffectiveEndAt>SYSUTCDATETIME()) THEN 'Leased'
 WHEN EXISTS(SELECT 1 FROM dbo.Bookings b WHERE b.SpotId=s.Id AND b.Status='Active' AND b.ScheduledAt<=SYSUTCDATETIME() AND b.ExpiresAt>SYSUTCDATETIME()) THEN 'Reserved'
 ELSE 'Free' END Status
FROM dbo.Spots s LEFT JOIN dbo.Sensors se ON se.SpotId=s.Id WHERE s.IsActive=1;
GO
CREATE OR ALTER VIEW dbo.vw_ZoneAvailability AS
SELECT z.Id,z.Name,z.Address,z.District,z.Description,z.IsCovered,z.CityId,c.Name CityName,c.Code CityCode,z.MonthlyRate,
 (SELECT TOP(1) m.StartsAt FROM dbo.MaintenanceWindows m WHERE m.ZoneId=z.Id AND m.CancelledAt IS NULL AND m.EndsAt>SYSUTCDATETIME() ORDER BY m.StartsAt) MaintenanceStartsAt,
 (SELECT TOP(1) m.EndsAt FROM dbo.MaintenanceWindows m WHERE m.ZoneId=z.Id AND m.CancelledAt IS NULL AND m.EndsAt>SYSUTCDATETIME() ORDER BY m.StartsAt) MaintenanceEndsAt,
 (SELECT TOP(1) m.Reason FROM dbo.MaintenanceWindows m WHERE m.ZoneId=z.Id AND m.CancelledAt IS NULL AND m.EndsAt>SYSUTCDATETIME() ORDER BY m.StartsAt) MaintenanceReason,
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
 ps.NeedsReview,ps.ReviewReason,ps.EntryAt,ps.ExitAt,ps.HourlyRate,ps.BillableMinutes,ps.TotalCost,p.PaidAt,p.Reference PaymentReference,
 CASE WHEN p.Id IS NULL THEN 'Unpaid' ELSE 'Paid' END PaymentStatus
FROM dbo.ParkingSessions ps JOIN dbo.Spots s ON s.Id=ps.SpotId JOIN dbo.Zones z ON z.Id=s.ZoneId
JOIN dbo.Cities c ON c.Id=z.CityId
LEFT JOIN dbo.Bookings b ON b.Id=ps.BookingId LEFT JOIN dbo.Vehicles v ON v.Id=ps.VehicleId
LEFT JOIN dbo.Payments p ON p.SessionId=ps.Id WHERE ps.ExitAt IS NOT NULL;
GO
