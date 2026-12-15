-- Preserve existing data; every constraint is checked against historical rows.
ALTER TABLE dbo.ParkingSessions DROP CONSTRAINT CK_Sessions_Closed;
ALTER TABLE dbo.ParkingSessions WITH CHECK ADD CONSTRAINT CK_Sessions_Closed CHECK(
 (ExitAt IS NULL AND BillableMinutes IS NULL AND TotalCost IS NULL) OR
 (ExitAt IS NOT NULL AND BillableMinutes IS NOT NULL AND TotalCost IS NOT NULL
  AND BillableMinutes>=1 AND TotalCost>=0));

ALTER TABLE dbo.Vehicles ADD CONSTRAINT UQ_Vehicles_Id_User UNIQUE(Id,UserId);
ALTER TABLE dbo.Bookings WITH CHECK ADD CONSTRAINT FK_Bookings_VehicleOwner
 FOREIGN KEY(VehicleId,UserId) REFERENCES dbo.Vehicles(Id,UserId);
ALTER TABLE dbo.Bookings ADD CONSTRAINT UQ_Bookings_SessionIdentity UNIQUE(Id,SpotId,UserId,VehicleId);
ALTER TABLE dbo.ParkingSessions WITH CHECK ADD CONSTRAINT FK_Sessions_BookingIdentity
 FOREIGN KEY(BookingId,SpotId,UserId,VehicleId) REFERENCES dbo.Bookings(Id,SpotId,UserId,VehicleId);
CREATE INDEX IX_Tariffs_Zone_Period ON dbo.Tariffs(ZoneId,ValidFrom) INCLUDE(ValidTo);
GO
CREATE TRIGGER dbo.TR_Sessions_Consistency ON dbo.ParkingSessions AFTER INSERT,UPDATE AS
BEGIN
 SET NOCOUNT ON;
 IF EXISTS(
  SELECT 1 FROM inserted i JOIN dbo.Spots s ON s.Id=i.SpotId
  JOIN dbo.Tariffs t ON t.Id=i.TariffId
  WHERE t.ZoneId<>s.ZoneId OR i.HourlyRate<>t.HourlyRate)
  THROW 51001,N'Тариф і ставка сесії повинні відповідати парковці.',1;
 IF EXISTS(
  SELECT 1 FROM inserted i JOIN dbo.Payments p ON p.SessionId=i.Id
  WHERE i.ExitAt IS NULL OR i.TotalCost IS NULL OR i.TotalCost<>p.Amount)
  THROW 51002,N'Оплачену суму сесії змінювати не можна.',1;
END;
GO
CREATE TRIGGER dbo.TR_Payments_Consistency ON dbo.Payments AFTER INSERT,UPDATE AS
BEGIN
 SET NOCOUNT ON;
 IF EXISTS(
  SELECT 1 FROM inserted i JOIN dbo.ParkingSessions s ON s.Id=i.SessionId
  WHERE s.ExitAt IS NULL OR s.UserId IS NULL OR s.TotalCost IS NULL OR i.Amount<>s.TotalCost)
  THROW 51003,N'Оплата можлива лише за завершену ідентифіковану сесію та її повну суму.',1;
END;
GO
CREATE TRIGGER dbo.TR_Tariffs_History ON dbo.Tariffs AFTER INSERT,UPDATE AS
BEGIN
 SET NOCOUNT ON;
 IF EXISTS(SELECT 1 FROM inserted i JOIN deleted d ON i.Id=d.Id
  WHERE i.ZoneId<>d.ZoneId OR i.HourlyRate<>d.HourlyRate OR i.ValidFrom<>d.ValidFrom
   OR (d.ValidTo IS NOT NULL AND (i.ValidTo IS NULL OR i.ValidTo<>d.ValidTo)))
  THROW 51004,N'Історичний тариф незмінний; створіть нову версію.',1;
 IF EXISTS(
  SELECT 1 FROM inserted i JOIN dbo.Tariffs t WITH(UPDLOCK,HOLDLOCK)
   ON t.ZoneId=i.ZoneId AND t.Id<>i.Id
  WHERE i.ValidFrom<COALESCE(t.ValidTo,CONVERT(datetime2,'9999-12-31'))
   AND t.ValidFrom<COALESCE(i.ValidTo,CONVERT(datetime2,'9999-12-31')))
  THROW 51005,N'Періоди тарифів однієї парковки не можуть перетинатися.',1;
END;
GO
CREATE TRIGGER dbo.TR_Spots_Identity ON dbo.Spots AFTER UPDATE AS
BEGIN
 SET NOCOUNT ON;
 IF EXISTS(SELECT 1 FROM inserted i JOIN deleted d ON i.Id=d.Id WHERE i.ZoneId<>d.ZoneId)
  THROW 51006,N'Перенесення місця до іншої парковки змінює історію і заборонене.',1;
END;
GO
CREATE TRIGGER dbo.TR_Sensors_Identity ON dbo.Sensors AFTER UPDATE AS
BEGIN
 SET NOCOUNT ON;
 IF EXISTS(SELECT 1 FROM inserted i JOIN deleted d ON i.Id=d.Id
  WHERE i.SpotId<>d.SpotId OR (i.SerialNumber<>d.SerialNumber
   AND EXISTS(SELECT 1 FROM dbo.SensorEvents e WHERE e.SensorId=i.Id)))
  THROW 51007,N'Прив’язування датчика та серійний номер після отримання подій незмінні.',1;
END;
GO
