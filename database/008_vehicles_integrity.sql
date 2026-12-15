-- Physical vehicle identity is distinct from a user's permission to use it.
ALTER TABLE dbo.Vehicles ADD CountryCode char(2) NOT NULL CONSTRAINT DF_Vehicle_Country DEFAULT 'UA',CanonicalPlate nvarchar(20) NULL;
GO
UPDATE dbo.Vehicles SET CanonicalPlate=TRANSLATE(UPPER(REPLACE(REPLACE(LTRIM(RTRIM(Plate)),N' ',N''),N'-',N'')),N'АВЕКМНОРСТХІ',N'ABEKMHOPCTXI');
CREATE TABLE dbo.VehicleAccess(
 VehicleId int NOT NULL REFERENCES dbo.Vehicles(Id),UserId int NOT NULL REFERENCES dbo.Users(Id),
 Label nvarchar(80) NOT NULL,IsActive bit NOT NULL DEFAULT 1,AccessRole varchar(12) NOT NULL CHECK(AccessRole IN('Owner','Member')),
 CreatedAt datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME(),RevokedAt datetime2(3) NULL,CHECK(RevokedAt IS NULL OR IsActive=0),PRIMARY KEY(VehicleId,UserId));
SELECT v.Id OldId,MIN(v.Id) OVER(PARTITION BY CountryCode,CanonicalPlate) NewId INTO #VehicleMap FROM dbo.Vehicles v;
INSERT dbo.VehicleAccess(VehicleId,UserId,Label,IsActive,AccessRole)
 SELECT m.NewId,v.UserId,MIN(v.Label),CONVERT(bit,MAX(CONVERT(int,v.IsActive))),CASE WHEN MIN(v.Id)=m.NewId THEN 'Owner' ELSE 'Member' END
 FROM dbo.Vehicles v JOIN #VehicleMap m ON m.OldId=v.Id GROUP BY m.NewId,v.UserId;
-- Preserve legacy references while equivalent identities are merged.
ALTER TABLE dbo.ParkingSessions DROP CONSTRAINT FK_Sessions_BookingIdentity;
ALTER TABLE dbo.Bookings DROP CONSTRAINT FK_Bookings_VehicleOwner;
ALTER TABLE dbo.ParkingSessions DROP CONSTRAINT FK_Sessions_VehicleOwner;
ALTER TABLE dbo.Leases DROP CONSTRAINT FK_Leases_VehicleOwner;
ALTER TABLE dbo.Users DROP CONSTRAINT FK_Users_DefaultVehicle;
UPDATE b SET VehicleId=m.NewId FROM dbo.Bookings b JOIN #VehicleMap m ON m.OldId=b.VehicleId WHERE m.OldId<>m.NewId;
UPDATE s SET VehicleId=m.NewId FROM dbo.ParkingSessions s JOIN #VehicleMap m ON m.OldId=s.VehicleId WHERE m.OldId<>m.NewId;
-- Lease historical identity trigger allows no vehicle changes; mappings are applied before new guards.
DISABLE TRIGGER dbo.TR_Leases_Consistency ON dbo.Leases;
UPDATE l SET VehicleId=m.NewId FROM dbo.Leases l JOIN #VehicleMap m ON m.OldId=l.VehicleId WHERE m.OldId<>m.NewId;
ENABLE TRIGGER dbo.TR_Leases_Consistency ON dbo.Leases;
UPDATE u SET DefaultVehicleId=m.NewId FROM dbo.Users u JOIN #VehicleMap m ON m.OldId=u.DefaultVehicleId WHERE m.OldId<>m.NewId;
DELETE v FROM dbo.Vehicles v JOIN #VehicleMap m ON m.OldId=v.Id WHERE m.OldId<>m.NewId;
DROP TABLE #VehicleMap;
ALTER TABLE dbo.Vehicles DROP CONSTRAINT UQ_Vehicles_Id_User,UQ_Vehicles_Owner_Plate;
DECLARE @constraint sysname;
SELECT @constraint=f.name FROM sys.foreign_keys f WHERE f.parent_object_id=OBJECT_ID('dbo.Vehicles') AND f.referenced_object_id=OBJECT_ID('dbo.Users');
IF @constraint IS NOT NULL BEGIN DECLARE @ddl1 nvarchar(1000)=N'ALTER TABLE dbo.Vehicles DROP CONSTRAINT '+QUOTENAME(@constraint);EXEC(@ddl1);END
SELECT @constraint=d.name FROM sys.default_constraints d JOIN sys.columns c ON c.object_id=d.parent_object_id AND c.column_id=d.parent_column_id WHERE d.parent_object_id=OBJECT_ID('dbo.Vehicles') AND c.name='IsActive';
IF @constraint IS NOT NULL BEGIN DECLARE @ddl2 nvarchar(1000)=N'ALTER TABLE dbo.Vehicles DROP CONSTRAINT '+QUOTENAME(@constraint);EXEC(@ddl2);END
ALTER TABLE dbo.Vehicles DROP COLUMN UserId,Label,IsActive;
ALTER TABLE dbo.Vehicles ALTER COLUMN CanonicalPlate nvarchar(20) NOT NULL;
ALTER TABLE dbo.Vehicles ADD CONSTRAINT UQ_Vehicle_Identity UNIQUE(CountryCode,CanonicalPlate),CONSTRAINT CK_Vehicle_Canonical CHECK(LEN(CanonicalPlate) BETWEEN 3 AND 20 AND CanonicalPlate NOT LIKE N'%[^A-Z0-9]%' COLLATE Latin1_General_100_BIN2);
UPDATE dbo.Vehicles SET Plate=CanonicalPlate;
ALTER TABLE dbo.Bookings WITH CHECK ADD CONSTRAINT FK_Bookings_VehicleAccess FOREIGN KEY(VehicleId,UserId) REFERENCES dbo.VehicleAccess(VehicleId,UserId);
ALTER TABLE dbo.ParkingSessions WITH CHECK ADD CONSTRAINT FK_Sessions_VehicleAccess FOREIGN KEY(VehicleId,UserId) REFERENCES dbo.VehicleAccess(VehicleId,UserId);
ALTER TABLE dbo.Leases WITH CHECK ADD CONSTRAINT FK_Leases_VehicleAccess FOREIGN KEY(VehicleId,UserId) REFERENCES dbo.VehicleAccess(VehicleId,UserId);
ALTER TABLE dbo.Users WITH CHECK ADD CONSTRAINT FK_Users_DefaultVehicle FOREIGN KEY(DefaultVehicleId,Id) REFERENCES dbo.VehicleAccess(VehicleId,UserId);
ALTER TABLE dbo.ParkingSessions WITH CHECK ADD CONSTRAINT FK_Sessions_BookingIdentity FOREIGN KEY(BookingId,SpotId,UserId,VehicleId) REFERENCES dbo.Bookings(Id,SpotId,UserId,VehicleId);
CREATE INDEX IX_VehicleAccess_User ON dbo.VehicleAccess(UserId,IsActive);
CREATE TABLE dbo.VehicleInvitations(
 Id int IDENTITY PRIMARY KEY,VehicleId int NOT NULL REFERENCES dbo.Vehicles(Id),InviterId int NOT NULL REFERENCES dbo.Users(Id),RecipientId int NOT NULL REFERENCES dbo.Users(Id),
 Status varchar(12) NOT NULL DEFAULT 'Pending' CHECK(Status IN('Pending','Accepted','Declined','Revoked','Expired')),
 CreatedAt datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME(),ExpiresAt datetime2(3) NOT NULL DEFAULT DATEADD(DAY,1,SYSUTCDATETIME()),RespondedAt datetime2(3) NULL,
 CHECK(InviterId<>RecipientId),CHECK(ExpiresAt>CreatedAt));
CREATE UNIQUE INDEX UX_VehicleInvite_Pending ON dbo.VehicleInvitations(VehicleId,RecipientId) WHERE Status='Pending';
GO
CREATE TRIGGER dbo.TR_Vehicle_Identity ON dbo.Vehicles AFTER UPDATE AS
BEGIN
 IF EXISTS(SELECT 1 FROM inserted i JOIN deleted d ON d.Id=i.Id WHERE i.CountryCode<>d.CountryCode OR i.CanonicalPlate<>d.CanonicalPlate OR i.Plate<>d.Plate)
 THROW 51042,N'Ідентичність зареєстрованого автомобіля незмінна.',1;
END;
GO
CREATE TRIGGER dbo.TR_Audit_Immutable ON dbo.AuditLog INSTEAD OF UPDATE,DELETE AS
BEGIN THROW 51041,N'Журнал дій допускає лише додавання.',1; END;
GO
