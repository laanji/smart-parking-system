-- Final settlement documents are append-only. Corrections use explicit refund records.
CREATE TRIGGER dbo.TR_SessionReceipts_Immutable ON dbo.SessionReceipts INSTEAD OF UPDATE,DELETE AS
BEGIN THROW 51051,N'Сформовану квитанцію змінювати або видаляти не можна. Повернення оформлюється окремо.',1; END;
GO
CREATE OR ALTER TRIGGER dbo.TR_LeaseReceipts_NoDelete ON dbo.LeaseReceipts INSTEAD OF UPDATE,DELETE AS
BEGIN THROW 51051,N'Сформовану квитанцію абонемента змінювати або видаляти не можна. Повернення оформлюється окремо.',1; END;
GO
