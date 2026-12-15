-- Read-only demonstration. Open in SSMS before the defense.
-- Prepare one completed parking session through the application beforehand.
USE [SmartParkingCoursework];
SET NOCOUNT ON;

DECLARE @SessionId int = (
    SELECT TOP (1) Id
    FROM dbo.ParkingSessions
    WHERE ExitAt IS NOT NULL AND UserId IS NOT NULL
      AND IdentityState = 'Confirmed' AND BillingWaived = 0
    ORDER BY Id DESC
);

IF @SessionId IS NULL
BEGIN
    SELECT N'Спочатку завершіть коротку демонстраційну стоянку через застосунок.' AS DemoPreparation;
    RETURN;
END;

-- 1. Structured person fields and roles in separate related tables.
SELECT u.Id AS UserId, u.FirstName, u.LastName, u.Patronymic, ur.RoleCode
FROM dbo.Users AS u
JOIN dbo.UserRoles AS ur ON ur.UserId = u.Id
WHERE u.Id = (SELECT UserId FROM dbo.ParkingSessions WHERE Id = @SessionId);

-- 2. Reservation and physical session are different records.
SELECT b.Id AS BookingId, ps.Id AS SessionId, ps.UserId, ps.SpotId,
       b.Status AS BookingStatus, ps.EntryAt, ps.ExitAt,
       ps.RegularMinutes, ps.OvertimeMinutes, ps.TotalCost
FROM dbo.ParkingSessions AS ps
LEFT JOIN dbo.Bookings AS b ON b.Id = ps.BookingId
WHERE ps.Id = @SessionId;

-- 3. Actual money movements and the resulting receipt.
SELECT Id AS WalletEntryId, UserId, SessionId, Kind, Amount, CreatedAt
FROM dbo.WalletEntries
WHERE SessionId = @SessionId
ORDER BY Id;

SELECT SessionId, Reference, Amount, IssuedAt
FROM dbo.SessionReceipts
WHERE SessionId = @SessionId;
