CREATE UNIQUE INDEX UX_Sessions_OpenVehicle ON dbo.ParkingSessions(VehicleId) WHERE ExitAt IS NULL AND VehicleId IS NOT NULL AND BillingWaived=0;
GO
CREATE OR ALTER VIEW dbo.vw_Receipts AS
SELECT ps.Id SessionId,ps.SpotId,ps.UserId,b.Reference BookingReference,v.Plate,z.Name ZoneName,z.CityId,c.Name CityName,
 z.Address,s.Number SpotNumber,ps.LeaseId,ps.CoveredSeconds,ps.IdentityState,ps.BillingWaived,ps.ReplacesSessionId,
 ps.NeedsReview,ps.ReviewReason,ps.EntryAt,ps.ExitAt,ps.HourlyRate,ps.BillableMinutes,ps.TotalCost,p.PaidAt,p.Reference PaymentReference,
 COALESCE(r.Amount,0) RefundedAmount,r.Reason RefundReason,
 CASE WHEN ps.BillingWaived=1 AND COALESCE(r.Amount,0)>0 THEN 'Refunded' WHEN ps.BillingWaived=1 THEN 'Waived'
 WHEN ps.IdentityState IN('Pending','Disputed') THEN 'Review' WHEN p.Id IS NULL THEN 'Unpaid' ELSE 'Paid' END PaymentStatus
FROM dbo.ParkingSessions ps JOIN dbo.Spots s ON s.Id=ps.SpotId JOIN dbo.Zones z ON z.Id=s.ZoneId
JOIN dbo.Cities c ON c.Id=z.CityId LEFT JOIN dbo.Bookings b ON b.Id=ps.BookingId LEFT JOIN dbo.Vehicles v ON v.Id=ps.VehicleId
LEFT JOIN dbo.Payments p ON p.SessionId=ps.Id LEFT JOIN dbo.SessionRefunds r ON r.SessionId=ps.Id WHERE ps.ExitAt IS NOT NULL;
GO
CREATE OR ALTER TRIGGER dbo.TR_Bookings_Schedule ON dbo.Bookings AFTER INSERT,UPDATE AS
BEGIN
 SET NOCOUNT ON;DECLARE @spot int;
 SELECT @spot=s.Id FROM dbo.Spots s WITH(UPDLOCK,HOLDLOCK) JOIN inserted i ON i.SpotId=s.Id ORDER BY s.Id;
 IF EXISTS(SELECT 1 FROM inserted i JOIN dbo.Bookings b WITH(UPDLOCK,HOLDLOCK) ON b.Id<>i.Id WHERE i.Status='Active' AND b.Status='Active'
 AND (i.SpotId=b.SpotId OR i.UserId=b.UserId OR i.VehicleId=b.VehicleId) AND i.ScheduledAt<b.ExpiresAt AND b.ScheduledAt<i.ExpiresAt)
 THROW 51025,N'Вікна прибуття місця, користувача або автомобіля перетинаються.',1;
 IF EXISTS(SELECT 1 FROM inserted i JOIN dbo.Leases l ON l.SpotId=i.SpotId WHERE i.Status='Active' AND l.Status='Active'
 AND i.ScheduledAt<l.EffectiveEndAt AND l.StartAt<i.ExpiresAt) THROW 51026,N'Місце орендоване на цей час.',1;
END;
GO
CREATE TRIGGER dbo.TR_Interruptions_Immutable ON dbo.ServiceInterruptions INSTEAD OF UPDATE,DELETE AS
BEGIN THROW 51048,N'Історія недоступності сервісу незмінна.',1; END;
GO
CREATE TRIGGER dbo.TR_Prechecks_Immutable ON dbo.BookingAvailabilityChecks INSTEAD OF UPDATE,DELETE AS
BEGIN THROW 51049,N'Історія перевірок доступності незмінна.',1; END;
GO
CREATE TRIGGER dbo.TR_VehicleAccess_History ON dbo.VehicleAccess INSTEAD OF DELETE AS
BEGIN THROW 51050,N'Доступ архівується без видалення історії.',1; END;
GO

