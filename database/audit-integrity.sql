-- Read-only integrity audit. This file is not a numbered migration.
SET NOCOUNT ON;
SELECT Version,AppliedAt FROM dbo.SchemaMigrations ORDER BY Version;
SELECT name,is_disabled,is_not_trusted FROM sys.foreign_keys;
SELECT name,is_disabled,is_not_trusted FROM sys.check_constraints;
DBCC CHECKCONSTRAINTS WITH ALL_CONSTRAINTS;

-- All following result sets should be empty.
SELECT b.Id AS InvalidBooking
FROM dbo.Bookings b LEFT JOIN dbo.VehicleAccess a ON a.VehicleId=b.VehicleId AND a.UserId=b.UserId WHERE b.VehicleId IS NOT NULL AND a.UserId IS NULL;

SELECT ps.Id AS InvalidSession
FROM dbo.ParkingSessions ps
JOIN dbo.Spots s ON s.Id=ps.SpotId JOIN dbo.Tariffs t ON t.Id=ps.TariffId
LEFT JOIN dbo.Bookings b ON b.Id=ps.BookingId
LEFT JOIN dbo.Leases l ON l.Id=ps.LeaseId
WHERE s.ZoneId<>t.ZoneId OR(ps.HourlyRate<>t.HourlyRate AND NOT(b.TariffId=ps.TariffId AND b.ReservedRate=ps.HourlyRate))
 OR (ps.BookingId IS NOT NULL AND
  (ps.SpotId<>b.SpotId OR ps.UserId<>b.UserId OR ISNULL(ps.VehicleId,-1)<>ISNULL(b.VehicleId,-1)))
 OR (ps.LeaseId IS NOT NULL AND
  (ps.UserId<>l.UserId))
 OR (ps.BookingId IS NOT NULL AND ps.LeaseId IS NOT NULL)
 OR (ps.ExitAt IS NOT NULL AND (ps.TotalCost IS NULL OR ps.BillableMinutes IS NULL));

SELECT p.Id AS InvalidPayment FROM dbo.SessionReceipts p JOIN dbo.ParkingSessions s ON s.Id=p.SessionId
WHERE s.ExitAt IS NULL OR s.UserId IS NULL OR s.TotalCost IS NULL OR p.Amount<>s.TotalCost;

SELECT l.Id AS InvalidLeaseOwner FROM dbo.Leases l
LEFT JOIN dbo.VehicleAccess a ON a.VehicleId=l.VehicleId AND a.UserId=l.UserId WHERE l.VehicleId IS NOT NULL AND a.UserId IS NULL;

SELECT a.Id AS FirstLease,b.Id AS OverlappingLease
FROM dbo.Leases a JOIN dbo.Leases b ON b.SpotId=a.SpotId AND b.Id>a.Id
WHERE a.Status='Active' AND b.Status='Active'
 AND a.StartAt<b.EffectiveEndAt AND b.StartAt<a.EffectiveEndAt;

SELECT l.Id AS LeaseId,b.Id AS BookingId
FROM dbo.Leases l JOIN dbo.Bookings b ON b.SpotId=l.SpotId
WHERE l.Status='Active' AND b.Status='Active'
 AND l.StartAt<COALESCE(b.EndsAt,CASE WHEN b.IsOpenEnded=1 THEN CONVERT(datetime2,'9999-12-30') ELSE b.ExpiresAt END) AND b.ScheduledAt<l.EffectiveEndAt;

SELECT l.Id AS UnpaidActiveLease FROM dbo.Leases l
LEFT JOIN dbo.LeaseReceipts p ON p.LeaseId=l.Id WHERE l.Status='Active' AND p.Id IS NULL;

SELECT p.Id AS InvalidLeasePayment FROM dbo.LeaseReceipts p
JOIN dbo.Leases l ON l.Id=p.LeaseId WHERE p.Amount<>l.Price;

SELECT r.Id AS InvalidRefund FROM dbo.LeaseRefunds r
JOIN dbo.LeaseReceipts p ON p.Id=r.ReceiptId JOIN dbo.Leases l ON l.Id=p.LeaseId
WHERE r.Amount>p.Amount OR l.Status<>'Cancelled';

SELECT l.Id AS InvalidCalendarMonth FROM dbo.Leases l
WHERE l.EndDate<>DATEADD(MONTH,1,l.StartDate) OR l.EndAt<=l.StartAt
 OR l.EffectiveEndAt<l.StartAt OR l.EffectiveEndAt>l.EndAt;

SELECT ps.Id AS MissingCoveredReceipt FROM dbo.ParkingSessions ps
LEFT JOIN dbo.SessionReceipts p ON p.SessionId=ps.Id
WHERE ps.LeaseId IS NOT NULL AND ps.ExitAt IS NOT NULL AND ps.TotalCost=0 AND ps.NeedsReview=0 AND ps.BillingWaived=0 AND ps.IdentityState='Confirmed' AND p.Id IS NULL;

SELECT w.UserId AS NegativeWallet FROM dbo.WalletEntries w GROUP BY w.UserId HAVING SUM(w.Amount)<0;
SELECT h.UserId AS OverReserved FROM dbo.WalletHolds h WHERE h.Status='Active' GROUP BY h.UserId
HAVING SUM(h.Amount)>(SELECT COALESCE(SUM(w.Amount),0) FROM dbo.WalletEntries w WHERE w.UserId=h.UserId);
SELECT h.Id AS OrphanHold FROM dbo.WalletHolds h LEFT JOIN dbo.Bookings b ON b.Id=h.BookingId LEFT JOIN dbo.ParkingSessions s ON s.Id=h.SessionId
WHERE h.Status='Active' AND ((h.SessionId IS NULL AND b.Status<>'Active') OR (h.SessionId IS NOT NULL AND s.ExitAt IS NOT NULL AND s.NeedsReview=0 AND s.IdentityState='Confirmed' AND s.BillingWaived=0));
SELECT a.Id AS FirstBooking,b.Id AS ConflictingBooking FROM dbo.Bookings a JOIN dbo.Bookings b ON b.Id>a.Id
WHERE a.Status='Active' AND b.Status='Active' AND (a.SpotId=b.SpotId OR a.UserId=b.UserId OR a.VehicleId=b.VehicleId) AND a.ScheduledAt<COALESCE(b.EndsAt,CASE WHEN b.IsOpenEnded=1 THEN CONVERT(datetime2,'9999-12-30') ELSE b.ExpiresAt END) AND b.ScheduledAt<COALESCE(a.EndsAt,CASE WHEN a.IsOpenEnded=1 THEN CONVERT(datetime2,'9999-12-30') ELSE a.ExpiresAt END);
SELECT f.Id AS InvalidNoShowFee FROM dbo.BookingFees f JOIN dbo.Bookings b ON b.Id=f.BookingId WHERE f.UserId<>b.UserId OR f.Amount<>b.NoShowFee OR b.ServiceIssue=1;

SELECT r.Id InvalidFineRefund FROM dbo.FeeRefunds r
LEFT JOIN dbo.WalletEntries w ON w.FeeId=r.FeeId AND w.Kind='NoShowRefund'
WHERE (r.Amount>0 AND (w.Id IS NULL OR w.Amount<>r.Amount)) OR (r.Amount=0 AND w.Id IS NOT NULL);
SELECT w.Id RecollectedWaivedFine FROM dbo.WalletEntries w JOIN dbo.FeeRefunds r ON r.FeeId=w.FeeId
WHERE w.Kind='NoShowDebit' AND w.CreatedAt>r.CreatedAt;
SELECT t.Id InvalidAppealOwner FROM dbo.SupportTickets t JOIN dbo.BookingFees f ON f.Id=t.FeeId WHERE t.UserId<>f.UserId;

SELECT v.Id InvalidVehicleIdentity FROM dbo.Vehicles v WHERE v.Plate<>TRANSLATE(UPPER(REPLACE(REPLACE(LTRIM(RTRIM(v.Plate)),N' ',N''),N'-',N'')),N'АВЕКМНОРСТХІ',N'ABEKMHOPCTXI');
SELECT r.Id InvalidSessionRefund FROM dbo.SessionRefunds r LEFT JOIN dbo.WalletEntries w ON w.SessionId=r.SessionId AND w.Kind='SessionRefund' WHERE (r.Amount>0 AND (w.Id IS NULL OR w.Amount<>r.Amount)) OR (r.Amount=0 AND w.Id IS NOT NULL);
SELECT s.Id ChargedUnconfirmedAttribution FROM dbo.ParkingSessions s JOIN dbo.WalletEntries w ON w.SessionId=s.Id AND w.Kind='SessionDebit' WHERE s.IdentityState='Pending';
SELECT v.VehicleId SimultaneousPhysicalVehicle FROM dbo.ParkingSessions v WHERE v.ExitAt IS NULL AND v.VehicleId IS NOT NULL AND v.BillingWaived=0 GROUP BY v.VehicleId HAVING COUNT(*)>1;

SELECT Id InvalidPersonName FROM dbo.Users WHERE (LegacyDisplayName IS NOT NULL AND (FirstName IS NOT NULL OR LastName IS NOT NULL OR Patronymic IS NOT NULL)) OR (LegacyDisplayName IS NULL AND (FirstName IS NULL OR LastName IS NULL OR LEN(LTRIM(RTRIM(FirstName)))=0 OR LEN(LTRIM(RTRIM(LastName)))=0));
SELECT Id InvalidAttributionState FROM dbo.ParkingSessions WHERE (UserId IS NULL AND IdentityState<>'Unidentified') OR (BillingWaived=1 AND IdentityState<>'Unidentified') OR (UserId IS NOT NULL AND BillingWaived=0 AND IdentityState='Unidentified') OR (IdentityState='Pending' AND ManualIdentified=0);

SELECT Id InvalidChargeParts FROM dbo.ParkingSessions WHERE BillingVersion>=1 AND ExitAt IS NOT NULL
 AND(TotalCost<>RegularCost+OvertimeCost OR BillableMinutes<>RegularMinutes+OvertimeMinutes OR OvertimeCost<>ROUND(OvertimeMinutes*HourlyRate*4/60,2));
SELECT s.Id InvalidAccessReference FROM dbo.ParkingSessions s JOIN dbo.BarrierCommands c ON c.Id=s.AccessCommandId JOIN dbo.ParkingBarriers p ON p.Id=c.BarrierId
 WHERE c.Status<>'Executed' OR c.Target<>'Lowered' OR c.UserId<>s.UserId OR p.SpotId<>s.SpotId;
SELECT p.Id MissingBarrier FROM dbo.Spots p LEFT JOIN dbo.ParkingBarriers b ON b.SpotId=p.Id WHERE b.Id IS NULL;
SELECT c.EventId InvalidCameraReference FROM dbo.CameraEvents c JOIN dbo.BarrierCommands a ON a.Id=c.CommandId WHERE c.Accepted=1 AND c.BookingId<>a.BookingId;

SELECT s.Id InvalidCurrentSensorSession FROM dbo.Sensors s JOIN dbo.DeviceSessions d ON d.Id=s.DeviceSessionId WHERE d.ClosedAt IS NOT NULL OR d.SensorId<>s.Id;
SELECT b.Id InvalidCurrentBarrierSession FROM dbo.ParkingBarriers b JOIN dbo.DeviceSessions d ON d.Id=b.DeviceSessionId WHERE d.ClosedAt IS NOT NULL OR d.BarrierId<>b.Id;
SELECT e.Id InvalidBarrierCommandDevice FROM dbo.BarrierEvents e JOIN dbo.BarrierCommands c ON c.Id=e.CommandId WHERE e.BarrierId<>c.BarrierId;
SELECT e.EventId InvalidCameraOrderContext FROM dbo.CameraEvents e JOIN dbo.BarrierCommands c ON c.Id=e.CommandId JOIN dbo.ParkingBarriers p ON p.Id=c.BarrierId JOIN dbo.Spots s ON s.Id=p.SpotId
 WHERE ISNULL(e.BookingId,-1)<>ISNULL(c.BookingId,-1) OR ISNULL(e.LeaseId,-1)<>ISNULL(c.LeaseId,-1) OR ISNULL(e.UserId,-1)<>ISNULL(c.UserId,-1) OR e.ZoneId<>s.ZoneId;
SELECT ps.Id InvalidContinuousMinuteCount FROM dbo.ParkingSessions ps WHERE ps.BillingVersion=2 AND ps.LeaseId IS NULL AND ps.ExitAt IS NOT NULL
 AND ps.BillableMinutes<>CASE WHEN ps.ExitAt=ps.EntryAt THEN 1 ELSE (DATEDIFF_BIG(MILLISECOND,ps.EntryAt,ps.ExitAt)+59999)/60000 END;
