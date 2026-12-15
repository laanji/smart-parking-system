-- SmartParking: initial schema. Applied exactly once by DatabaseBootstrapper.
-- UTC datetime2; decimal money; geography coordinates (SRID 4326).
CREATE TABLE dbo.SchemaMigrations(Version int NOT NULL PRIMARY KEY, AppliedAt datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME());
CREATE TABLE dbo.Users(
 Id int IDENTITY PRIMARY KEY, FullName nvarchar(150) NOT NULL,
 Email nvarchar(254) NOT NULL, PasswordHash nvarchar(500) NOT NULL,
 IsBlocked bit NOT NULL DEFAULT 0, CreatedAt datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME(),
 CONSTRAINT UQ_Users_Email UNIQUE(Email));
CREATE TABLE dbo.Roles(Code varchar(24) NOT NULL PRIMARY KEY, Name nvarchar(80) NOT NULL);
CREATE TABLE dbo.UserRoles(UserId int NOT NULL REFERENCES dbo.Users(Id), RoleCode varchar(24) NOT NULL REFERENCES dbo.Roles(Code), PRIMARY KEY(UserId,RoleCode));
CREATE TABLE dbo.Vehicles(
 Id int IDENTITY PRIMARY KEY, UserId int NOT NULL REFERENCES dbo.Users(Id), Plate nvarchar(20) NOT NULL,
 Label nvarchar(80) NOT NULL, IsActive bit NOT NULL DEFAULT 1,
 CONSTRAINT UQ_Vehicles_Owner_Plate UNIQUE(UserId,Plate));
CREATE TABLE dbo.Zones(
 Id int IDENTITY PRIMARY KEY, Name nvarchar(120) NOT NULL, Address nvarchar(200) NOT NULL,
 District nvarchar(80) NOT NULL, Description nvarchar(300) NOT NULL,
 Location geography NOT NULL, IsCovered bit NOT NULL DEFAULT 0, IsActive bit NOT NULL DEFAULT 1,
 CONSTRAINT CK_Zones_Point CHECK(Location.STSrid=4326 AND Location.STGeometryType()='Point'));
CREATE TABLE dbo.Tariffs(
 Id int IDENTITY PRIMARY KEY, ZoneId int NOT NULL REFERENCES dbo.Zones(Id), HourlyRate decimal(9,2) NOT NULL,
 ValidFrom datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME(), ValidTo datetime2(3) NULL,
 CONSTRAINT CK_Tariffs_Rate CHECK(HourlyRate>=0 AND HourlyRate<=10000),
 CONSTRAINT CK_Tariffs_Period CHECK(ValidTo IS NULL OR ValidTo>ValidFrom));
CREATE UNIQUE INDEX UX_Tariffs_Current ON dbo.Tariffs(ZoneId) WHERE ValidTo IS NULL;
CREATE TABLE dbo.SpotTypes(Code varchar(16) NOT NULL PRIMARY KEY, Name nvarchar(80) NOT NULL);
CREATE TABLE dbo.Spots(
 Id int IDENTITY PRIMARY KEY, ZoneId int NOT NULL REFERENCES dbo.Zones(Id), Number varchar(10) NOT NULL,
 TypeCode varchar(16) NOT NULL REFERENCES dbo.SpotTypes(Code), IsBlocked bit NOT NULL DEFAULT 0,
 BlockReason nvarchar(300) NULL, IsActive bit NOT NULL DEFAULT 1,
 CONSTRAINT UQ_Spots_Zone_Number UNIQUE(ZoneId,Number),
 CONSTRAINT CK_Spots_Block CHECK(IsBlocked=0 OR NULLIF(LTRIM(RTRIM(BlockReason)),N'') IS NOT NULL));
CREATE TABLE dbo.Sensors(
 Id int IDENTITY PRIMARY KEY, SpotId int NOT NULL UNIQUE REFERENCES dbo.Spots(Id), SerialNumber varchar(40) NOT NULL UNIQUE,
 IsSimulated bit NOT NULL DEFAULT 1, IsEnabled bit NOT NULL DEFAULT 1,
 RawOccupied bit NOT NULL DEFAULT 0, StableOccupied bit NULL DEFAULT 0,
 PendingSince datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME(), LastSeenAt datetime2(3) NULL,
 LastSequence bigint NOT NULL DEFAULT 0, BatteryPercent int NOT NULL DEFAULT 100,
 CONSTRAINT CK_Sensors_Battery CHECK(BatteryPercent BETWEEN 0 AND 100));
CREATE TABLE dbo.SensorEvents(
 Id bigint IDENTITY PRIMARY KEY, EventId uniqueidentifier NOT NULL UNIQUE,
 SensorId int NOT NULL REFERENCES dbo.Sensors(Id), Sequence bigint NOT NULL,
 Occupied bit NOT NULL, ReceivedAt datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME(), Accepted bit NOT NULL,
 CONSTRAINT UQ_SensorEvents_Sequence UNIQUE(SensorId,Sequence));
CREATE TABLE dbo.Bookings(
 Id int IDENTITY PRIMARY KEY, UserId int NOT NULL REFERENCES dbo.Users(Id), SpotId int NOT NULL REFERENCES dbo.Spots(Id),
 VehicleId int NOT NULL REFERENCES dbo.Vehicles(Id), Status varchar(12) NOT NULL DEFAULT 'Active',
 CreatedAt datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME(), ExpiresAt datetime2(3) NOT NULL,
 ArrivalConfirmedAt datetime2(3) NULL, ClosedAt datetime2(3) NULL, Reference varchar(12) NOT NULL UNIQUE,
 CONSTRAINT CK_Bookings_Status CHECK(Status IN('Active','Fulfilled','Cancelled','Expired')),
 CONSTRAINT CK_Bookings_Period CHECK(ExpiresAt>CreatedAt),
 CONSTRAINT CK_Bookings_Closed CHECK((Status='Active' AND ClosedAt IS NULL) OR (Status<>'Active' AND ClosedAt IS NOT NULL)));
CREATE UNIQUE INDEX UX_Bookings_ActiveSpot ON dbo.Bookings(SpotId) WHERE Status='Active';
CREATE UNIQUE INDEX UX_Bookings_ActiveUser ON dbo.Bookings(UserId) WHERE Status='Active';
CREATE INDEX IX_Bookings_Expiry ON dbo.Bookings(ExpiresAt) INCLUDE(SpotId,UserId) WHERE Status='Active';
CREATE TABLE dbo.ParkingSessions(
 Id int IDENTITY PRIMARY KEY, SpotId int NOT NULL REFERENCES dbo.Spots(Id), BookingId int NULL REFERENCES dbo.Bookings(Id),
 UserId int NULL REFERENCES dbo.Users(Id), VehicleId int NULL REFERENCES dbo.Vehicles(Id),
 TariffId int NOT NULL REFERENCES dbo.Tariffs(Id), HourlyRate decimal(9,2) NOT NULL,
 EntryAt datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME(), ExitAt datetime2(3) NULL,
 BillableMinutes int NULL, TotalCost decimal(10,2) NULL,
 CONSTRAINT CK_Sessions_Period CHECK(ExitAt IS NULL OR ExitAt>=EntryAt),
 CONSTRAINT CK_Sessions_Rate CHECK(HourlyRate>=0),
 CONSTRAINT CK_Sessions_Identity CHECK((BookingId IS NULL AND UserId IS NULL AND VehicleId IS NULL) OR (BookingId IS NOT NULL AND UserId IS NOT NULL AND VehicleId IS NOT NULL)),
 CONSTRAINT CK_Sessions_Closed CHECK((ExitAt IS NULL AND BillableMinutes IS NULL AND TotalCost IS NULL) OR (ExitAt IS NOT NULL AND BillableMinutes>=1 AND TotalCost>=0)));
CREATE UNIQUE INDEX UX_Sessions_OpenSpot ON dbo.ParkingSessions(SpotId) WHERE ExitAt IS NULL;
CREATE UNIQUE INDEX UX_Sessions_OpenUser ON dbo.ParkingSessions(UserId) WHERE ExitAt IS NULL AND UserId IS NOT NULL;
CREATE UNIQUE INDEX UX_Sessions_Booking ON dbo.ParkingSessions(BookingId) WHERE BookingId IS NOT NULL;
CREATE INDEX IX_Sessions_Period ON dbo.ParkingSessions(EntryAt) INCLUDE(ExitAt,SpotId,TotalCost);
CREATE TABLE dbo.Payments(
 Id int IDENTITY PRIMARY KEY, SessionId int NOT NULL UNIQUE REFERENCES dbo.ParkingSessions(Id),
 Amount decimal(10,2) NOT NULL CHECK(Amount>=0), Method varchar(12) NOT NULL DEFAULT 'Demo' CHECK(Method='Demo'),
 PaidAt datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME(), Reference varchar(30) NOT NULL UNIQUE);
CREATE TABLE dbo.Incidents(
 Id int IDENTITY PRIMARY KEY, SpotId int NOT NULL REFERENCES dbo.Spots(Id), BookingId int NULL REFERENCES dbo.Bookings(Id),
 Type varchar(32) NOT NULL CHECK(Type IN('UnauthorizedParking','NoShow','SensorOffline')),
 CreatedAt datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME(), ResolvedAt datetime2(3) NULL,
 ResolvedBy int NULL REFERENCES dbo.Users(Id), Resolution nvarchar(500) NULL,
 CONSTRAINT CK_Incidents_Resolution CHECK((ResolvedAt IS NULL AND ResolvedBy IS NULL) OR (ResolvedAt IS NOT NULL AND ResolvedBy IS NOT NULL AND NULLIF(LTRIM(RTRIM(Resolution)),N'') IS NOT NULL)));
CREATE UNIQUE INDEX UX_Incidents_OpenType ON dbo.Incidents(SpotId,Type) WHERE ResolvedAt IS NULL;
CREATE TABLE dbo.AuditLog(
 Id bigint IDENTITY PRIMARY KEY, UserId int NULL REFERENCES dbo.Users(Id), Action varchar(50) NOT NULL,
 EntityType varchar(30) NOT NULL, EntityId int NULL, Detail nvarchar(500) NOT NULL,
 CreatedAt datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME());
CREATE INDEX IX_SensorEvents_Received ON dbo.SensorEvents(ReceivedAt DESC);
CREATE INDEX IX_AuditLog_Created ON dbo.AuditLog(CreatedAt DESC);
CREATE SPATIAL INDEX SIX_Zones_Location ON dbo.Zones(Location) USING GEOGRAPHY_AUTO_GRID;
GO
CREATE VIEW dbo.vw_SpotAvailability AS
SELECT s.Id,s.ZoneId,s.Number,s.TypeCode,s.IsBlocked,s.BlockReason,se.Id SensorId,se.SerialNumber,se.LastSeenAt,se.BatteryPercent,
 se.StableOccupied,se.RawOccupied,se.IsEnabled,
 CASE WHEN s.IsBlocked=1 THEN 'Blocked'
 WHEN se.Id IS NULL OR se.IsEnabled=0 OR se.StableOccupied IS NULL OR se.LastSeenAt IS NULL OR se.LastSeenAt<DATEADD(SECOND,-90,SYSUTCDATETIME()) THEN 'Unknown'
 WHEN se.StableOccupied=1 THEN 'Occupied'
 WHEN EXISTS(SELECT 1 FROM dbo.Bookings b WHERE b.SpotId=s.Id AND b.Status='Active' AND b.ExpiresAt>SYSUTCDATETIME()) THEN 'Reserved'
 ELSE 'Free' END Status
FROM dbo.Spots s LEFT JOIN dbo.Sensors se ON se.SpotId=s.Id WHERE s.IsActive=1;
GO
CREATE VIEW dbo.vw_ZoneAvailability AS
SELECT z.Id,z.Name,z.Address,z.District,z.Description,z.IsCovered,z.Location.Lat Latitude,z.Location.Long Longitude,
 t.HourlyRate,COUNT(a.Id) TotalSpots,
 SUM(CASE WHEN a.Status='Free' THEN 1 ELSE 0 END) FreeSpots,
 SUM(CASE WHEN a.Status='Occupied' THEN 1 ELSE 0 END) OccupiedSpots,
 SUM(CASE WHEN a.Status='Reserved' THEN 1 ELSE 0 END) ReservedSpots,
 SUM(CASE WHEN a.Status IN('Unknown','Blocked') THEN 1 ELSE 0 END) UnavailableSpots
FROM dbo.Zones z JOIN dbo.Tariffs t ON t.ZoneId=z.Id AND t.ValidTo IS NULL
LEFT JOIN dbo.vw_SpotAvailability a ON a.ZoneId=z.Id
WHERE z.IsActive=1 GROUP BY z.Id,z.Name,z.Address,z.District,z.Description,z.IsCovered,z.Location.Lat,z.Location.Long,t.HourlyRate;
GO
CREATE VIEW dbo.vw_Receipts AS
SELECT ps.Id SessionId,ps.UserId,b.Reference BookingReference,v.Plate,z.Name ZoneName,z.Address,s.Number SpotNumber,
 ps.EntryAt,ps.ExitAt,ps.HourlyRate,ps.BillableMinutes,ps.TotalCost,p.PaidAt,p.Reference PaymentReference,
 CASE WHEN p.Id IS NULL THEN 'Unpaid' ELSE 'Paid' END PaymentStatus
FROM dbo.ParkingSessions ps JOIN dbo.Spots s ON s.Id=ps.SpotId JOIN dbo.Zones z ON z.Id=s.ZoneId
LEFT JOIN dbo.Bookings b ON b.Id=ps.BookingId LEFT JOIN dbo.Vehicles v ON v.Id=ps.VehicleId
LEFT JOIN dbo.Payments p ON p.SessionId=ps.Id WHERE ps.ExitAt IS NOT NULL;
GO
INSERT dbo.Roles VALUES('Driver',N'Водій'),('Operator',N'Оператор'),('Administrator',N'Адміністратор');
INSERT dbo.SpotTypes VALUES('Standard',N'Звичайне'),('Charging',N'Зарядка для електроавто'),('Accessible',N'Доступне місце');
INSERT dbo.SchemaMigrations(Version) VALUES(1);
