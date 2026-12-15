-- Structured names for new profiles. Imported labels remain exact until the user confirms them.
ALTER TABLE dbo.Users ADD FirstName nvarchar(80) NULL,LastName nvarchar(80) NULL,Patronymic nvarchar(80) NULL,LegacyDisplayName nvarchar(150) NULL;
GO
UPDATE dbo.Users SET LegacyDisplayName=FullName;
ALTER TABLE dbo.Users DROP COLUMN FullName;
GO
ALTER TABLE dbo.Users ADD FullName AS CONVERT(nvarchar(242),COALESCE(LegacyDisplayName,CONCAT(FirstName,N' ',LastName,CASE WHEN Patronymic IS NULL THEN N'' ELSE N' '+Patronymic END)));
ALTER TABLE dbo.Users ADD NameNeedsReview AS CONVERT(bit,CASE WHEN LegacyDisplayName IS NULL THEN 0 ELSE 1 END);
ALTER TABLE dbo.Users ADD CONSTRAINT CK_Users_PersonName CHECK(
 (LegacyDisplayName IS NOT NULL AND LEN(LTRIM(RTRIM(LegacyDisplayName)))>0 AND FirstName IS NULL AND LastName IS NULL AND Patronymic IS NULL)
 OR (LegacyDisplayName IS NULL AND FirstName IS NOT NULL AND LastName IS NOT NULL
 AND LEN(LTRIM(RTRIM(FirstName)))>0 AND LEN(LTRIM(RTRIM(LastName)))>0
 AND (Patronymic IS NULL OR LEN(LTRIM(RTRIM(Patronymic)))>0)));
-- One stored, normalized registration number; no identical canonical copy.
DROP TRIGGER dbo.TR_Vehicle_Identity;
ALTER TABLE dbo.Vehicles DROP CONSTRAINT UQ_Vehicle_Identity,CK_Vehicle_Canonical,CK_Vehicle_PlateNormalized;
ALTER TABLE dbo.Vehicles DROP COLUMN CanonicalPlate;
ALTER TABLE dbo.Vehicles ADD CONSTRAINT UQ_Vehicle_Identity UNIQUE(CountryCode,Plate),
 CONSTRAINT CK_Vehicle_Plate CHECK(LEN(Plate) BETWEEN 3 AND 20 AND Plate NOT LIKE N'%[^A-Z0-9]%' COLLATE Latin1_General_100_BIN2),
 CONSTRAINT CK_Vehicle_Country CHECK(CountryCode NOT LIKE '%[^A-Z]%' COLLATE Latin1_General_100_BIN2);
GO
CREATE TRIGGER dbo.TR_Vehicle_Identity ON dbo.Vehicles AFTER UPDATE AS
BEGIN
 IF EXISTS(SELECT 1 FROM inserted i JOIN deleted d ON d.Id=i.Id WHERE i.CountryCode<>d.CountryCode OR i.Plate<>d.Plate)
 THROW 51042,N'Ідентичність зареєстрованого автомобіля незмінна.',1;
END;
GO
CREATE TRIGGER dbo.TR_Users_NameMigration ON dbo.Users AFTER INSERT,UPDATE AS
BEGIN
 IF EXISTS(SELECT 1 FROM inserted i LEFT JOIN deleted d ON d.Id=i.Id WHERE i.LegacyDisplayName IS NOT NULL AND
 (d.Id IS NULL OR d.LegacyDisplayName IS NULL OR HASHBYTES('SHA2_256',i.LegacyDisplayName)<>HASHBYTES('SHA2_256',d.LegacyDisplayName)))
 THROW 51052,N'Нові й підтверджені профілі використовують окремі частини імені. Старий імпортований рядок можна лише підтвердити.',1;
END;
GO
