-- A never-seen sensor cannot be offered as free.
CREATE OR ALTER VIEW dbo.vw_SpotAvailability AS
SELECT s.Id,s.ZoneId,s.Number,s.TypeCode,s.IsBlocked,s.BlockReason,se.Id SensorId,se.SerialNumber,se.LastSeenAt,se.BatteryPercent,
 se.StableOccupied,se.RawOccupied,se.IsEnabled,
 CASE WHEN s.IsBlocked=1 THEN 'Blocked'
 WHEN se.Id IS NULL OR se.IsEnabled=0 OR se.StableOccupied IS NULL OR se.LastSeenAt IS NULL OR se.LastSeenAt<DATEADD(SECOND,-90,SYSUTCDATETIME()) THEN 'Unknown'
 WHEN se.StableOccupied=1 THEN 'Occupied'
 WHEN EXISTS(SELECT 1 FROM dbo.Bookings b WHERE b.SpotId=s.Id AND b.Status='Active' AND b.ExpiresAt>SYSUTCDATETIME()) THEN 'Reserved'
 ELSE 'Free' END Status
FROM dbo.Spots s LEFT JOIN dbo.Sensors se ON se.SpotId=s.Id WHERE s.IsActive=1;
GO
