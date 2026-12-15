-- Additive migration: preserve original bookings, fines and ledger entries.
ALTER TABLE dbo.Users ADD SecurityVersion int NOT NULL CONSTRAINT DF_Users_SecurityVersion DEFAULT 0;
CREATE TABLE dbo.PasswordResetTokens(
 Id bigint IDENTITY PRIMARY KEY,UserId int NOT NULL REFERENCES dbo.Users(Id),
 TokenHash char(64) NOT NULL UNIQUE,CreatedAt datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME(),
 ExpiresAt datetime2(3) NOT NULL,UsedAt datetime2(3) NULL,
 CONSTRAINT CK_Reset_Expiry CHECK(ExpiresAt>CreatedAt));
CREATE INDEX IX_Reset_User ON dbo.PasswordResetTokens(UserId,CreatedAt);
CREATE TABLE dbo.SupportTickets(
 Id int IDENTITY PRIMARY KEY,UserId int NOT NULL REFERENCES dbo.Users(Id),
 Kind varchar(20) NOT NULL CHECK(Kind IN('General','FineAppeal')),FeeId int NULL,
 Subject nvarchar(150) NOT NULL CHECK(LEN(LTRIM(RTRIM(Subject)))>=3),
 Status varchar(20) NOT NULL DEFAULT 'Open' CHECK(Status IN('Open','InProgress','AwaitingApproval','Closed')),
 CreatedAt datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME(),UpdatedAt datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME(),
 CONSTRAINT CK_Ticket_Kind CHECK((Kind='General' AND FeeId IS NULL) OR (Kind='FineAppeal' AND FeeId IS NOT NULL)),
 CONSTRAINT FK_Ticket_FeeOwner FOREIGN KEY(FeeId,UserId) REFERENCES dbo.BookingFees(Id,UserId),
 CONSTRAINT UQ_Ticket_FeeOwner UNIQUE(Id,FeeId,UserId));
CREATE UNIQUE INDEX UX_Ticket_Fee ON dbo.SupportTickets(FeeId) WHERE FeeId IS NOT NULL;
CREATE INDEX IX_Ticket_Owner ON dbo.SupportTickets(UserId,UpdatedAt);
CREATE TABLE dbo.SupportMessages(
 Id bigint IDENTITY PRIMARY KEY,TicketId int NOT NULL REFERENCES dbo.SupportTickets(Id),
 AuthorId int NOT NULL REFERENCES dbo.Users(Id),Body nvarchar(2000) NOT NULL CHECK(LEN(LTRIM(RTRIM(Body))) BETWEEN 3 AND 2000),
 CreatedAt datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME());
CREATE INDEX IX_Message_Ticket ON dbo.SupportMessages(TicketId,Id);
CREATE TABLE dbo.FeeRefunds(
 Id int IDENTITY PRIMARY KEY,FeeId int NOT NULL UNIQUE,UserId int NOT NULL REFERENCES dbo.Users(Id),
 TicketId int NOT NULL UNIQUE,Amount decimal(12,2) NOT NULL CHECK(Amount>=0),
 Reason nvarchar(500) NOT NULL CHECK(LEN(LTRIM(RTRIM(Reason)))>=5),
 ApprovedBy int NOT NULL REFERENCES dbo.Users(Id),CreatedAt datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME(),
 CONSTRAINT FK_Refund_FeeOwner FOREIGN KEY(FeeId,UserId) REFERENCES dbo.BookingFees(Id,UserId),
 CONSTRAINT FK_Refund_TicketOwner FOREIGN KEY(TicketId,FeeId,UserId) REFERENCES dbo.SupportTickets(Id,FeeId,UserId));
CREATE TABLE dbo.BookingChanges(
 Id bigint IDENTITY PRIMARY KEY,BookingId int NOT NULL,UserId int NOT NULL REFERENCES dbo.Users(Id),
 RequestKey uniqueidentifier NOT NULL,OldScheduledAt datetime2(3) NOT NULL,NewScheduledAt datetime2(3) NOT NULL,
 OldRate decimal(9,2) NOT NULL,NewRate decimal(9,2) NOT NULL,CreatedAt datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME(),
 CONSTRAINT UQ_Change_Request UNIQUE(UserId,RequestKey),
 CONSTRAINT FK_Change_Owner FOREIGN KEY(BookingId,UserId) REFERENCES dbo.Bookings(Id,UserId));
ALTER TABLE dbo.WalletEntries DROP CONSTRAINT CK_Wallet_Sign,CK_Wallet_Reference;
ALTER TABLE dbo.WalletEntries ADD CONSTRAINT CK_Wallet_Sign CHECK(
 (Kind IN('TopUp','LeaseRefund','NoShowRefund') AND Amount>0) OR (Kind IN('SessionDebit','LeaseDebit','NoShowDebit') AND Amount<0)),
 CONSTRAINT CK_Wallet_Reference CHECK(
 (Kind='TopUp' AND SessionId IS NULL AND LeaseId IS NULL AND FeeId IS NULL) OR
 (Kind='SessionDebit' AND SessionId IS NOT NULL AND LeaseId IS NULL AND FeeId IS NULL) OR
 (Kind IN('LeaseDebit','LeaseRefund') AND LeaseId IS NOT NULL AND SessionId IS NULL AND FeeId IS NULL) OR
 (Kind IN('NoShowDebit','NoShowRefund') AND FeeId IS NOT NULL AND SessionId IS NULL AND LeaseId IS NULL));
CREATE UNIQUE INDEX UX_Wallet_FeeRefund ON dbo.WalletEntries(FeeId) WHERE Kind='NoShowRefund';
GO
CREATE TRIGGER dbo.TR_Refund_Integrity ON dbo.FeeRefunds AFTER INSERT AS
BEGIN
 SET NOCOUNT ON;DECLARE @user int;
 SELECT @user=u.Id FROM dbo.Users u WITH(UPDLOCK,HOLDLOCK) JOIN inserted i ON i.UserId=u.Id ORDER BY u.Id;
 IF EXISTS(SELECT 1 FROM inserted i JOIN dbo.SupportTickets t ON t.Id=i.TicketId
 WHERE t.Status<>'AwaitingApproval' OR NOT EXISTS(SELECT 1 FROM dbo.UserRoles ur WHERE ur.UserId=i.ApprovedBy AND ur.RoleCode='Administrator')
 OR i.Amount<>(SELECT COALESCE(-SUM(w.Amount),0) FROM dbo.WalletEntries w WHERE w.FeeId=i.FeeId AND w.Kind='NoShowDebit'))
 THROW 51034,N'Повернення підтверджує адміністратор після розгляду; сума дорівнює фактично сплаченій.',1;
END;
GO
CREATE TRIGGER dbo.TR_Wallet_FeeRefund ON dbo.WalletEntries AFTER INSERT AS
BEGIN
 SET NOCOUNT ON;
 IF EXISTS(SELECT 1 FROM inserted i LEFT JOIN dbo.FeeRefunds r ON r.FeeId=i.FeeId AND r.UserId=i.UserId
 WHERE i.Kind='NoShowRefund' AND (r.Id IS NULL OR r.Amount<>i.Amount))
 THROW 51035,N'Повернення штрафу потребує підтвердженого рішення.',1;
 IF EXISTS(SELECT 1 FROM inserted i JOIN dbo.FeeRefunds r ON r.FeeId=i.FeeId WHERE i.Kind='NoShowDebit')
 THROW 51036,N'Скасований штраф повторно не стягується.',1;
END;
GO
CREATE TRIGGER dbo.TR_Refund_Immutable ON dbo.FeeRefunds INSTEAD OF UPDATE,DELETE AS
BEGIN THROW 51037,N'Рішення про повернення зберігається в історії.',1; END;
GO
CREATE TRIGGER dbo.TR_Messages_Immutable ON dbo.SupportMessages INSTEAD OF UPDATE,DELETE AS
BEGIN THROW 51038,N'Повідомлення зберігаються в історії.',1; END;
GO
CREATE TRIGGER dbo.TR_Changes_Immutable ON dbo.BookingChanges INSTEAD OF UPDATE,DELETE AS
BEGIN THROW 51039,N'Історія перенесень незмінна.',1; END;
GO
CREATE TRIGGER dbo.TR_Message_Author ON dbo.SupportMessages AFTER INSERT AS
BEGIN
 IF EXISTS(SELECT 1 FROM inserted i JOIN dbo.SupportTickets t ON t.Id=i.TicketId WHERE i.AuthorId<>t.UserId
 AND NOT EXISTS(SELECT 1 FROM dbo.UserRoles r WHERE r.UserId=i.AuthorId AND r.RoleCode IN('Operator','Administrator')))
 THROW 51040,N'Листування доступне власнику звернення та працівнику сервісу.',1;
END;
GO
