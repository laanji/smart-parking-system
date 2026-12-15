CREATE TABLE dbo.ServiceRuns(
 Id uniqueidentifier PRIMARY KEY,StartedAt datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME(),LastHeartbeatAt datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME(),StoppedAt datetime2(3) NULL);
CREATE TABLE dbo.ServiceInterruptions(
 Id int IDENTITY PRIMARY KEY,StartedAt datetime2(3) NOT NULL,EndedAt datetime2(3) NOT NULL,DetectedBy uniqueidentifier NOT NULL REFERENCES dbo.ServiceRuns(Id),Reason nvarchar(300) NOT NULL,CHECK(EndedAt>=StartedAt));
CREATE INDEX IX_ServiceInterruptions_Period ON dbo.ServiceInterruptions(StartedAt,EndedAt);
ALTER TABLE dbo.ParkingSessions ADD IdentityState varchar(16) NOT NULL CONSTRAINT DF_Session_IdentityState DEFAULT 'Confirmed',BillingWaived bit NOT NULL CONSTRAINT DF_Session_BillingWaived DEFAULT 0,
 ManualIdentified bit NOT NULL CONSTRAINT DF_Session_Manual DEFAULT 0,ReplacesSessionId int NULL REFERENCES dbo.ParkingSessions(Id),RecordedAt datetime2(3) NOT NULL CONSTRAINT DF_Session_Recorded DEFAULT SYSUTCDATETIME();
GO
ALTER TABLE dbo.ParkingSessions ADD CONSTRAINT CK_Session_IdentityState CHECK(IdentityState IN('Confirmed','Disputed','Pending','Unidentified'));
CREATE UNIQUE INDEX UX_Session_Replaces ON dbo.ParkingSessions(ReplacesSessionId) WHERE ReplacesSessionId IS NOT NULL;
ALTER TABLE dbo.ParkingSessions DROP CONSTRAINT CK_Sessions_Identity;
ALTER TABLE dbo.ParkingSessions ADD CONSTRAINT CK_Sessions_Identity CHECK(
 (BookingId IS NULL AND LeaseId IS NULL AND UserId IS NULL AND VehicleId IS NULL AND ManualIdentified=0) OR
 (UserId IS NOT NULL AND VehicleId IS NOT NULL AND ((BookingId IS NOT NULL AND LeaseId IS NULL AND ManualIdentified=0) OR (BookingId IS NULL AND LeaseId IS NOT NULL AND ManualIdentified=0) OR (BookingId IS NULL AND LeaseId IS NULL AND ManualIdentified=1))));
CREATE TABLE dbo.SessionDisputes(
 Id int IDENTITY PRIMARY KEY,UserId int NOT NULL REFERENCES dbo.Users(Id),BookingId int NULL REFERENCES dbo.Bookings(Id),SessionId int NULL REFERENCES dbo.ParkingSessions(Id),
 Reason nvarchar(500) NOT NULL CHECK(LEN(LTRIM(RTRIM(Reason)))>=5),Status varchar(12) NOT NULL DEFAULT 'Open' CHECK(Status IN('Open','Confirmed','Released','Reassigned')),
 CreatedAt datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME(),ResolvedAt datetime2(3) NULL,ResolvedBy int NULL REFERENCES dbo.Users(Id),Resolution nvarchar(500) NULL,
 NewUserId int NULL REFERENCES dbo.Users(Id),NewVehicleId int NULL,ResolutionSessionId int NULL REFERENCES dbo.ParkingSessions(Id),
 CHECK(BookingId IS NOT NULL OR SessionId IS NOT NULL),FOREIGN KEY(NewVehicleId,NewUserId) REFERENCES dbo.VehicleAccess(VehicleId,UserId),
 CHECK((Status='Open' AND ResolvedAt IS NULL AND ResolvedBy IS NULL AND Resolution IS NULL) OR (Status<>'Open' AND ResolvedAt IS NOT NULL AND ResolvedBy IS NOT NULL AND LEN(LTRIM(RTRIM(Resolution)))>=5)));
CREATE UNIQUE INDEX UX_Dispute_BookingOpen ON dbo.SessionDisputes(BookingId) WHERE BookingId IS NOT NULL AND Status='Open';
CREATE UNIQUE INDEX UX_Dispute_SessionOpen ON dbo.SessionDisputes(SessionId) WHERE SessionId IS NOT NULL AND Status='Open';
CREATE TABLE dbo.SessionRefunds(
 Id int IDENTITY PRIMARY KEY,SessionId int NOT NULL UNIQUE,UserId int NOT NULL,DisputeId int NOT NULL UNIQUE REFERENCES dbo.SessionDisputes(Id),
 Amount decimal(12,2) NOT NULL CHECK(Amount>=0),ApprovedBy int NOT NULL REFERENCES dbo.Users(Id),Reason nvarchar(500) NOT NULL,
 CreatedAt datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME(),FOREIGN KEY(SessionId,UserId) REFERENCES dbo.ParkingSessions(Id,UserId));
CREATE TABLE dbo.BookingAvailabilityChecks(
 Id int IDENTITY PRIMARY KEY,BookingId int NOT NULL REFERENCES dbo.Bookings(Id),ScheduledAt datetime2(3) NOT NULL,
 CheckedAt datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME(),Result varchar(12) NOT NULL CHECK(Result IN('Available','Risk','Unavailable')),Reason nvarchar(300) NOT NULL,
 UNIQUE(BookingId,ScheduledAt));
ALTER TABLE dbo.WalletEntries DROP CONSTRAINT CK_Wallet_Sign,CK_Wallet_Reference;
ALTER TABLE dbo.WalletEntries ADD CONSTRAINT CK_Wallet_Sign CHECK(
 (Kind IN('TopUp','LeaseRefund','NoShowRefund','SessionRefund') AND Amount>0) OR (Kind IN('SessionDebit','LeaseDebit','NoShowDebit') AND Amount<0)),
 CONSTRAINT CK_Wallet_Reference CHECK(
 (Kind='TopUp' AND SessionId IS NULL AND LeaseId IS NULL AND FeeId IS NULL) OR
 (Kind IN('SessionDebit','SessionRefund') AND SessionId IS NOT NULL AND LeaseId IS NULL AND FeeId IS NULL) OR
 (Kind IN('LeaseDebit','LeaseRefund') AND LeaseId IS NOT NULL AND SessionId IS NULL AND FeeId IS NULL) OR
 (Kind IN('NoShowDebit','NoShowRefund') AND FeeId IS NOT NULL AND SessionId IS NULL AND LeaseId IS NULL));
CREATE UNIQUE INDEX UX_Wallet_SessionRefund ON dbo.WalletEntries(SessionId) WHERE Kind='SessionRefund';
DECLARE @ck sysname;SELECT @ck=cc.name FROM sys.check_constraints cc WHERE cc.parent_object_id=OBJECT_ID('dbo.Notifications') AND cc.definition LIKE '%Link%';
IF @ck IS NOT NULL BEGIN DECLARE @ddl1 nvarchar(1000)=N'ALTER TABLE dbo.Notifications DROP CONSTRAINT '+QUOTENAME(@ck);EXEC(@ddl1);END
ALTER TABLE dbo.Notifications ADD CONSTRAINT CK_Notifications_Link CHECK(Link IN('#trips','#leases','#profile','#wallet','#service','#support'));
GO
CREATE TRIGGER dbo.TR_SessionRefund_Integrity ON dbo.SessionRefunds AFTER INSERT AS
BEGIN
 IF EXISTS(SELECT 1 FROM inserted i JOIN dbo.SessionDisputes d ON d.Id=i.DisputeId JOIN dbo.ParkingSessions s ON s.Id=i.SessionId
 WHERE d.Status<>'Open' OR d.UserId<>i.UserId OR d.SessionId<>i.SessionId OR s.BillingWaived<>1
 OR i.Amount<>(SELECT COALESCE(-SUM(w.Amount),0) FROM dbo.WalletEntries w WHERE w.SessionId=i.SessionId AND w.Kind='SessionDebit')
 OR (i.Amount>0 AND NOT EXISTS(SELECT 1 FROM dbo.UserRoles ur WHERE ur.UserId=i.ApprovedBy AND ur.RoleCode='Administrator')))
 THROW 51043,N'Повернення повинне відповідати сплаченій сумі та рішенню уповноваженого працівника.',1;
END;
GO
CREATE TRIGGER dbo.TR_SessionRefund_Immutable ON dbo.SessionRefunds INSTEAD OF UPDATE,DELETE AS
BEGIN THROW 51044,N'Історія повернень незмінна.',1; END;
GO
CREATE TRIGGER dbo.TR_Wallet_SessionRefund ON dbo.WalletEntries AFTER INSERT AS
BEGIN
 IF EXISTS(SELECT 1 FROM inserted i LEFT JOIN dbo.SessionRefunds r ON r.SessionId=i.SessionId AND r.UserId=i.UserId
 WHERE i.Kind='SessionRefund' AND (r.Id IS NULL OR r.Amount<>i.Amount)) THROW 51045,N'Потрібне підтверджене повернення за сесію.',1;
 IF EXISTS(SELECT 1 FROM inserted i JOIN dbo.ParkingSessions s ON s.Id=i.SessionId WHERE i.Kind='SessionDebit' AND (s.BillingWaived=1 OR s.IdentityState<>'Confirmed'))
 THROW 51046,N'Списання призупинено до встановлення відповідального водія.',1;
END;
GO
CREATE TRIGGER dbo.TR_Dispute_History ON dbo.SessionDisputes AFTER UPDATE,DELETE AS
BEGIN
 IF EXISTS(SELECT 1 FROM deleted d LEFT JOIN inserted i ON i.Id=d.Id WHERE i.Id IS NULL OR d.UserId<>i.UserId OR d.Reason<>i.Reason OR d.CreatedAt<>i.CreatedAt OR d.Status<>'Open')
 THROW 51047,N'Історію розгляду не можна переписувати.',1;
END;
GO
