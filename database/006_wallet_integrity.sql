ALTER TABLE dbo.Bookings ADD CONSTRAINT UQ_Bookings_Owner UNIQUE(Id,UserId);
ALTER TABLE dbo.ParkingSessions ADD CONSTRAINT UQ_Sessions_Owner UNIQUE(Id,UserId);
ALTER TABLE dbo.BookingFees ADD CONSTRAINT UQ_Fees_Owner UNIQUE(Id,UserId);
ALTER TABLE dbo.BookingFees ADD CONSTRAINT FK_Fees_BookingOwner FOREIGN KEY(BookingId,UserId) REFERENCES dbo.Bookings(Id,UserId);
ALTER TABLE dbo.WalletEntries ADD CONSTRAINT FK_Wallet_SessionOwner FOREIGN KEY(SessionId,UserId) REFERENCES dbo.ParkingSessions(Id,UserId);
ALTER TABLE dbo.WalletEntries ADD CONSTRAINT FK_Wallet_LeaseOwner FOREIGN KEY(LeaseId,UserId) REFERENCES dbo.Leases(Id,UserId);
ALTER TABLE dbo.WalletEntries ADD CONSTRAINT FK_Wallet_FeeOwner FOREIGN KEY(FeeId,UserId) REFERENCES dbo.BookingFees(Id,UserId);
ALTER TABLE dbo.WalletHolds ADD CONSTRAINT FK_Holds_BookingOwner FOREIGN KEY(BookingId,UserId) REFERENCES dbo.Bookings(Id,UserId);
ALTER TABLE dbo.WalletHolds ADD CONSTRAINT FK_Holds_SessionOwner FOREIGN KEY(SessionId,UserId) REFERENCES dbo.ParkingSessions(Id,UserId);
ALTER TABLE dbo.Bookings ADD CONSTRAINT CK_Bookings_FeeRate CHECK(FinancialVersion=0 OR NoShowFee=ReservedRate);
GO
CREATE TRIGGER dbo.TR_Fees_Integrity ON dbo.BookingFees AFTER INSERT,UPDATE AS
BEGIN
 SET NOCOUNT ON;
 IF EXISTS(SELECT 1 FROM inserted i JOIN dbo.Bookings b ON b.Id=i.BookingId WHERE b.Status<>'Expired' OR b.ServiceIssue=1 OR i.Amount<>b.NoShowFee)
 THROW 51029,N'Штраф має відповідати завершеній неявці та погодженій сумі.',1;
END;
GO
CREATE TRIGGER dbo.TR_Wallet_Coverage ON dbo.WalletEntries AFTER INSERT AS
BEGIN
 SET NOCOUNT ON;
 IF EXISTS(SELECT 1 FROM dbo.WalletHolds h WHERE h.Status='Active' AND h.UserId IN(SELECT UserId FROM inserted)
 GROUP BY h.UserId HAVING SUM(h.Amount)>(SELECT COALESCE(SUM(w.Amount),0) FROM dbo.WalletEntries w WHERE w.UserId=h.UserId))
 THROW 51030,N'Кошти вже забезпечують інші замовлення.',1;
 IF EXISTS(SELECT 1 FROM inserted i JOIN dbo.Leases l ON l.Id=i.LeaseId WHERE i.Kind='LeaseDebit' AND -i.Amount<>l.Price)
 THROW 51031,N'Сума покупки має відповідати договору.',1;
 IF EXISTS(SELECT 1 FROM inserted i JOIN dbo.LeasePayments p ON p.LeaseId=i.LeaseId LEFT JOIN dbo.LeaseRefunds r ON r.PaymentId=p.Id
 WHERE i.Kind='LeaseRefund' AND (r.Id IS NULL OR r.Amount<>i.Amount)) THROW 51032,N'Повернення повинне відповідати запису повернення.',1;
 IF EXISTS(SELECT 1 FROM dbo.WalletEntries w JOIN dbo.BookingFees f ON f.Id=w.FeeId WHERE f.Id IN(SELECT FeeId FROM inserted)
 GROUP BY f.Id,f.Amount HAVING -SUM(w.Amount)>f.Amount) THROW 51033,N'Повторне списання штрафу заборонене.',1;
END;
GO
