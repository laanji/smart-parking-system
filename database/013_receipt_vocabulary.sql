-- WalletEntries records money movement. These two documents confirm full settlement.
EXEC sys.sp_rename N'dbo.Payments',N'SessionReceipts';
EXEC sys.sp_rename N'dbo.LeasePayments',N'LeaseReceipts';
EXEC sys.sp_rename N'dbo.SessionReceipts.PaidAt',N'IssuedAt',N'COLUMN';
EXEC sys.sp_rename N'dbo.LeaseReceipts.PaidAt',N'IssuedAt',N'COLUMN';
DECLARE @dropChecks nvarchar(max)=N'';
SELECT @dropChecks=@dropChecks+N'ALTER TABLE '+QUOTENAME(OBJECT_SCHEMA_NAME(parent_object_id))+N'.'+QUOTENAME(OBJECT_NAME(parent_object_id))+N' DROP CONSTRAINT '+QUOTENAME(name)+N';'
 FROM sys.check_constraints WHERE parent_object_id IN(OBJECT_ID('dbo.SessionReceipts'),OBJECT_ID('dbo.LeaseReceipts')) AND definition LIKE '%Method%';
IF @dropChecks<>N'' EXEC sys.sp_executesql @dropChecks;
EXEC sys.sp_rename N'dbo.SessionReceipts.Method',N'SettlementMethod',N'COLUMN';
EXEC sys.sp_rename N'dbo.LeaseReceipts.Method',N'SettlementMethod',N'COLUMN';
EXEC sys.sp_rename N'dbo.LeaseRefunds.PaymentId',N'ReceiptId',N'COLUMN';
GO
ALTER TABLE dbo.SessionReceipts ADD CONSTRAINT CK_SessionReceipts_Method CHECK(SettlementMethod='Demo');
ALTER TABLE dbo.LeaseReceipts ADD CONSTRAINT CK_LeaseReceipts_Method CHECK(SettlementMethod='Demo');
EXEC sys.sp_rename N'dbo.TR_Payments_Consistency',N'TR_SessionReceipts_Consistency';
EXEC sys.sp_rename N'dbo.TR_LeasePayments_NoDelete',N'TR_LeaseReceipts_NoDelete';
EXEC sys.sp_rename N'dbo.TR_LeasePayments_Amount',N'TR_LeaseReceipts_Amount';
GO
-- sp_rename preserves object IDs/FKs/data but not module source text. Rebind every affected module.
DECLARE @definition nvarchar(max),@changed nvarchar(max),@moduleType char(2),@keyword nvarchar(10);
DECLARE modules CURSOR LOCAL FAST_FORWARD FOR
 SELECT m.definition,o.type FROM sys.sql_modules m JOIN sys.objects o ON o.object_id=m.object_id
 WHERE o.type IN('V','TR') AND (m.definition LIKE '%dbo.Payments%' OR m.definition LIKE '%dbo.LeasePayments%' OR m.definition LIKE '%PaymentId%');
OPEN modules;FETCH NEXT FROM modules INTO @definition,@moduleType;
WHILE @@FETCH_STATUS=0
BEGIN
 SET @changed=REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(@definition,
 N'dbo.LeasePayments',N'dbo.LeaseReceipts'),N'dbo.Payments',N'dbo.SessionReceipts'),N'PaidAt',N'IssuedAt'),N'PaymentId',N'ReceiptId'),N'PaymentReference',N'ReceiptReference'),N'Method',N'SettlementMethod');
 SET @changed=REPLACE(REPLACE(@changed,N'TR_LeasePayments_',N'TR_LeaseReceipts_'),N'TR_Payments_',N'TR_SessionReceipts_');
 SET @keyword=CASE WHEN @moduleType='V' THEN N'VIEW' ELSE N'TRIGGER' END;
 SET @changed=N'CREATE OR ALTER '+SUBSTRING(@changed,CHARINDEX(@keyword,UPPER(@changed)),LEN(@changed));
 EXEC sys.sp_executesql @changed;
 FETCH NEXT FROM modules INTO @definition,@moduleType;
END;
CLOSE modules;DEALLOCATE modules;
GO
