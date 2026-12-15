using Domain;

namespace Infrastructure;

public sealed partial class SqlStore
{
    public async Task<object> Reports(ReportPeriod period, int? cityId = null)
    {
        await using var db = await Open();
        var parameters = new { from = period.StartUtc, to = period.EndUtc, cityId };
        var zones = await db.Query("""
            WITH Arrivals AS(
                SELECT s.ZoneId,COUNT(*) Sessions,SUM(CASE WHEN ps.UserId IS NULL THEN 1 ELSE 0 END) Unidentified
                FROM dbo.ParkingSessions ps JOIN dbo.Spots s ON s.Id=ps.SpotId
                WHERE ps.EntryAt>=@from AND ps.EntryAt<@to AND NOT EXISTS(SELECT 1 FROM dbo.ParkingSessions n WHERE n.ReplacesSessionId=ps.Id) GROUP BY s.ZoneId
            ), Charges AS(
                SELECT s.ZoneId,SUM(ps.TotalCost) Assessed FROM dbo.ParkingSessions ps JOIN dbo.Spots s ON s.Id=ps.SpotId
                WHERE ps.UserId IS NOT NULL AND ps.NeedsReview=0 AND ps.BillingWaived=0 AND ps.IdentityState='Confirmed' AND ps.ExitAt>=@from AND ps.ExitAt<@to GROUP BY s.ZoneId
            ), Receipts AS(
                SELECT s.ZoneId,SUM(p.Amount) Received FROM(
                SELECT w.SessionId,-w.Amount Amount,w.CreatedAt IssuedAt FROM dbo.WalletEntries w WHERE w.Kind='SessionDebit'
                UNION ALL SELECT p.SessionId,p.Amount,p.IssuedAt FROM dbo.SessionReceipts p WHERE NOT EXISTS(SELECT 1 FROM dbo.WalletEntries w WHERE w.SessionId=p.SessionId)
                ) p JOIN dbo.ParkingSessions ps ON ps.Id=p.SessionId JOIN dbo.Spots s ON s.Id=ps.SpotId
                WHERE p.IssuedAt>=@from AND p.IssuedAt<@to GROUP BY s.ZoneId
            ), Fines AS(
                SELECT s.ZoneId,SUM(-w.Amount) FineReceived FROM dbo.WalletEntries w JOIN dbo.BookingFees f ON f.Id=w.FeeId
                JOIN dbo.Bookings b ON b.Id=f.BookingId JOIN dbo.Spots s ON s.Id=b.SpotId
                WHERE w.Kind='NoShowDebit' AND w.CreatedAt>=@from AND w.CreatedAt<@to GROUP BY s.ZoneId
            ), Monthly AS(
                SELECT s.ZoneId,SUM(p.Amount) LeaseReceived FROM dbo.LeaseReceipts p
                JOIN dbo.Leases l ON l.Id=p.LeaseId JOIN dbo.Spots s ON s.Id=l.SpotId
                WHERE p.IssuedAt>=@from AND p.IssuedAt<@to GROUP BY s.ZoneId
            ), Refunds AS(
                SELECT s.ZoneId,SUM(r.Amount) Refunded FROM dbo.LeaseRefunds r
                JOIN dbo.LeaseReceipts p ON p.Id=r.ReceiptId JOIN dbo.Leases l ON l.Id=p.LeaseId
                JOIN dbo.Spots s ON s.Id=l.SpotId WHERE r.RefundedAt>=@from AND r.RefundedAt<@to GROUP BY s.ZoneId
            )
            SELECT z.Id,z.Name,z.IsActive,c.Name CityName,COALESCE(a.Sessions,0) Sessions,
                COALESCE(a.Unidentified,0) Unidentified,COALESCE(ch.Assessed,0) Assessed,
                COALESCE(m.LeaseReceived,0) LeaseReceived,
                COALESCE(fi.FineReceived,0) FineReceived,COALESCE(r.Received,0)+COALESCE(m.LeaseReceived,0)+COALESCE(fi.FineReceived,0) Received,COALESCE(f.Refunded,0)+COALESCE(fr.FineRefunded,0)+COALESCE(sr.SessionRefunded,0) Refunded
            FROM dbo.Zones z JOIN dbo.Cities c ON c.Id=z.CityId
            LEFT JOIN Arrivals a ON a.ZoneId=z.Id LEFT JOIN Charges ch ON ch.ZoneId=z.Id
            LEFT JOIN Receipts r ON r.ZoneId=z.Id LEFT JOIN Monthly m ON m.ZoneId=z.Id
            LEFT JOIN (SELECT s.ZoneId,SUM(r.Amount) FineRefunded FROM dbo.FeeRefunds r JOIN dbo.BookingFees bf ON bf.Id=r.FeeId JOIN dbo.Bookings b ON b.Id=bf.BookingId JOIN dbo.Spots s ON s.Id=b.SpotId WHERE r.CreatedAt>=@from AND r.CreatedAt<@to GROUP BY s.ZoneId) fr ON fr.ZoneId=z.Id
            LEFT JOIN (SELECT s.ZoneId,SUM(r.Amount) SessionRefunded FROM dbo.SessionRefunds r JOIN dbo.ParkingSessions ps ON ps.Id=r.SessionId JOIN dbo.Spots s ON s.Id=ps.SpotId WHERE r.CreatedAt>=@from AND r.CreatedAt<@to GROUP BY s.ZoneId)sr ON sr.ZoneId=z.Id
            LEFT JOIN Refunds f ON f.ZoneId=z.Id LEFT JOIN Fines fi ON fi.ZoneId=z.Id WHERE @cityId IS NULL OR z.CityId=@cityId
            ORDER BY c.Name,z.Name
            """, parameters);
        var hours = await db.Query("""
            WITH Hours AS(SELECT 0 H UNION ALL SELECT H+1 FROM Hours WHERE H<23),
            Visits AS(SELECT ps.Id,ps.EntryAt FROM dbo.ParkingSessions ps JOIN dbo.Spots s ON s.Id=ps.SpotId
                JOIN dbo.Zones z ON z.Id=s.ZoneId WHERE (@cityId IS NULL OR z.CityId=@cityId) AND NOT EXISTS(SELECT 1 FROM dbo.ParkingSessions n WHERE n.ReplacesSessionId=ps.Id))
            SELECT h.H Hour,COUNT(ps.Id) Arrivals FROM Hours h LEFT JOIN Visits ps
            ON DATEPART(HOUR,ps.EntryAt AT TIME ZONE 'UTC' AT TIME ZONE 'FLE Standard Time')=h.H
            AND ps.EntryAt>=@from AND ps.EntryAt<@to GROUP BY h.H ORDER BY h.H
            """, parameters);
        var totals = (await db.Query("""
            SELECT
             (SELECT COUNT(*) FROM dbo.Bookings b JOIN dbo.Spots s ON s.Id=b.SpotId JOIN dbo.Zones z ON z.Id=s.ZoneId
                WHERE b.CreatedAt>=@from AND b.CreatedAt<@to AND (@cityId IS NULL OR z.CityId=@cityId)) Bookings,
             (SELECT COUNT(*) FROM dbo.Incidents i JOIN dbo.Spots s ON s.Id=i.SpotId JOIN dbo.Zones z ON z.Id=s.ZoneId
                WHERE i.CreatedAt>=@from AND i.CreatedAt<@to AND (@cityId IS NULL OR z.CityId=@cityId)) Incidents,
             (SELECT COUNT(*) FROM dbo.Incidents i JOIN dbo.Spots s ON s.Id=i.SpotId JOIN dbo.Zones z ON z.Id=s.ZoneId
                WHERE i.ResolvedAt IS NULL AND (@cityId IS NULL OR z.CityId=@cityId)) OpenIncidents
            """, parameters))[0];
        return new
        {
            zones,
            hours,
            totals,
            from = period.From,
            to = period.To,
            startUtc = period.StartUtc,
            endUtc = period.EndUtc,
            timeZone = "Europe/Kyiv"
        };
    }

    public async Task<List<Dictionary<string, object?>>> ReportEvents(ReportPeriod period, int? cityId = null)
    {
        await using var db = await Open();
        return await db.Query("""
            WITH Events AS(
                SELECT SpotId,Id SessionId,LeaseId,'Entry' EventType,EntryAt EventAt,
                    CAST(NULL AS decimal(10,2)) Amount FROM dbo.ParkingSessions source WHERE NOT EXISTS(SELECT 1 FROM dbo.ParkingSessions correction WHERE correction.ReplacesSessionId=source.Id)
                UNION ALL
                SELECT SpotId,Id,LeaseId,'Charge',ExitAt,TotalCost FROM dbo.ParkingSessions
                    WHERE ExitAt IS NOT NULL AND UserId IS NOT NULL AND NeedsReview=0 AND BillingWaived=0 AND IdentityState='Confirmed'
                UNION ALL
                SELECT s.SpotId,s.Id,s.LeaseId,'Payment',p.IssuedAt,p.Amount FROM dbo.SessionReceipts p
                    JOIN dbo.ParkingSessions s ON s.Id=p.SessionId WHERE NOT EXISTS(SELECT 1 FROM dbo.WalletEntries w WHERE w.SessionId=p.SessionId)
                UNION ALL SELECT s.SpotId,s.Id,s.LeaseId,'Payment',w.CreatedAt,-w.Amount FROM dbo.WalletEntries w JOIN dbo.ParkingSessions s ON s.Id=w.SessionId WHERE w.Kind='SessionDebit'
                UNION ALL SELECT ps.SpotId,ps.Id,ps.LeaseId,'SessionRefund',w.CreatedAt,-w.Amount FROM dbo.WalletEntries w JOIN dbo.ParkingSessions ps ON ps.Id=w.SessionId WHERE w.Kind='SessionRefund'
                UNION ALL SELECT b.SpotId,NULL,NULL,'NoShowRefund',w.CreatedAt,-w.Amount FROM dbo.WalletEntries w JOIN dbo.BookingFees f ON f.Id=w.FeeId JOIN dbo.Bookings b ON b.Id=f.BookingId WHERE w.Kind='NoShowRefund'
                UNION ALL SELECT b.SpotId,NULL,NULL,'NoShowFee',w.CreatedAt,-w.Amount FROM dbo.WalletEntries w JOIN dbo.BookingFees f ON f.Id=w.FeeId JOIN dbo.Bookings b ON b.Id=f.BookingId WHERE w.Kind='NoShowDebit'
                UNION ALL
                SELECT l.SpotId,NULL,l.Id,'LeasePayment',p.IssuedAt,p.Amount FROM dbo.LeaseReceipts p
                    JOIN dbo.Leases l ON l.Id=p.LeaseId
                UNION ALL
                SELECT l.SpotId,NULL,l.Id,'LeaseRefund',r.RefundedAt,-r.Amount FROM dbo.LeaseRefunds r
                    JOIN dbo.LeaseReceipts p ON p.Id=r.ReceiptId JOIN dbo.Leases l ON l.Id=p.LeaseId
            )
            SELECT e.EventType,e.EventAt,c.Name CityName,z.Name ZoneName,s.Number SpotNumber,
                e.SessionId,e.LeaseId,ps.EntryAt,ps.ExitAt,ps.HourlyRate,ps.BillableMinutes,e.Amount
            FROM Events e JOIN dbo.Spots s ON s.Id=e.SpotId JOIN dbo.Zones z ON z.Id=s.ZoneId
            JOIN dbo.Cities c ON c.Id=z.CityId LEFT JOIN dbo.ParkingSessions ps ON ps.Id=e.SessionId
            WHERE e.EventAt>=@from AND e.EventAt<@to AND (@cityId IS NULL OR z.CityId=@cityId)
            ORDER BY e.EventAt,e.SpotId,e.EventType
            """, new { from = period.StartUtc, to = period.EndUtc, cityId });
    }
}
