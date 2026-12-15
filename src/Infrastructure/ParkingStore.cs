namespace Infrastructure;

public sealed partial class SqlStore
{
    public async Task<object> Zones(string? q, string? type, decimal? maxRate, double? lat, double? lng,
        double radiusKm, int? cityId = null, bool onlyFree = false, bool? covered = null,
        string sort = "free", int? user = null, bool favorites = false)
    {
        await using var db = await Open();
        return await db.Query("""
            SELECT a.*,CASE WHEN @lat IS NULL THEN NULL ELSE
                z.Location.STDistance(geography::Point(COALESCE(@lat,0),COALESCE(@lng,0),4326))/1000 END DistanceKm,
                CAST(CASE WHEN EXISTS(SELECT 1 FROM dbo.Favorites f WHERE f.ZoneId=z.Id AND f.UserId=@user)
                    THEN 1 ELSE 0 END AS bit) IsFavorite
            FROM dbo.vw_ZoneAvailability a JOIN dbo.Zones z ON z.Id=a.Id
            WHERE (@cityId IS NULL OR a.CityId=@cityId)
            AND (@q='' OR a.Name LIKE @search OR a.Address LIKE @search OR a.District LIKE @search)
            AND (@maxRate IS NULL OR a.HourlyRate<=@maxRate)
            AND (@onlyFree=0 OR a.FreeSpots>0)
            AND (@covered IS NULL OR a.IsCovered=@covered)
            AND (@favorites=0 OR EXISTS(SELECT 1 FROM dbo.Favorites f WHERE f.ZoneId=z.Id AND f.UserId=@user))
            AND (@type='' OR EXISTS(SELECT 1 FROM dbo.vw_SpotAvailability s
                WHERE s.ZoneId=a.Id AND s.TypeCode=@type AND s.Status='Free'))
            AND (@lat IS NULL OR z.Location.STDistance(geography::Point(COALESCE(@lat,0),COALESCE(@lng,0),4326))<=@radius)
            ORDER BY CASE WHEN @sort='price' THEN a.HourlyRate END,
                CASE WHEN @sort='distance' AND @lat IS NOT NULL THEN
                    z.Location.STDistance(geography::Point(COALESCE(@lat,0),COALESCE(@lng,0),4326)) END,
                a.FreeSpots DESC,a.Id
            """, new
        {
            q = q ?? "",
            search = "%" + (q ?? "").Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]") + "%",
            type = type ?? "",
            maxRate,
            lat,
            lng,
            radius = radiusKm * 1000,
            cityId,
            onlyFree,
            covered,
            sort,
            user,
            favorites
        });
    }

    public async Task<object?> Zone(int id)
    {
        await using var db = await Open();
        var zones = await db.Query("SELECT a.*,z.HasEntryCamera,z.HasArrivalPocket FROM dbo.vw_ZoneAvailability a JOIN dbo.Zones z ON z.Id=a.Id WHERE a.Id=@id", new { id });
        if (zones.Count == 0) return null;
        var spots = await db.Query("""
            SELECT a.Id,a.Number,a.TypeCode,a.Status,a.IsBlocked,a.BlockReason,a.BarrierId,a.BarrierState,
                (SELECT MIN(l.StartAt) FROM dbo.Leases l WHERE l.SpotId=a.Id
                    AND l.Status='Active' AND l.StartAt>SYSUTCDATETIME()) NextLeaseAt,
                (SELECT MIN(b.ScheduledAt) FROM dbo.Bookings b WHERE b.SpotId=a.Id AND b.Status='Active' AND b.ScheduledAt>SYSUTCDATETIME()) NextBookingAt
            FROM dbo.vw_SpotAvailability a WHERE a.ZoneId=@id ORDER BY a.Number
            """, new { id });
        return new { zone = zones[0], spots };
    }

    public async Task<object> Activity(int user)
    {
        await using var db = await Open();
        var booking = (await db.Query("""
            SELECT TOP(1) b.Id,b.SpotId,b.Reference,pc.Result PrecheckResult,pc.Reason PrecheckReason,b.ScheduledAt,b.EndsAt,b.IsOpenEnded,b.NoShowFee,z.HasEntryCamera,b.ExpiresAt,b.ArrivalConfirmedAt,b.VehicleId,
                s.Number SpotNumber,s.ZoneId,z.Name ZoneName,z.CityId,c.Name CityName,z.Address,v.Plate,
                se.RawOccupied,se.StableOccupied FROM dbo.Bookings b JOIN dbo.Spots s ON s.Id=b.SpotId
            JOIN dbo.Zones z ON z.Id=s.ZoneId JOIN dbo.Cities c ON c.Id=z.CityId
            LEFT JOIN dbo.Vehicles v ON v.Id=b.VehicleId JOIN dbo.Sensors se ON se.SpotId=s.Id OUTER APPLY(SELECT TOP(1) Result,Reason FROM dbo.BookingAvailabilityChecks c WHERE c.BookingId=b.Id AND c.ScheduledAt=b.ScheduledAt ORDER BY c.Id DESC)pc
            WHERE b.UserId=@user AND b.Status='Active' AND b.ExpiresAt>SYSUTCDATETIME() ORDER BY b.ScheduledAt
            """, new { user })).FirstOrDefault();
        var session = (await db.Query("""
            SELECT ps.Id,ps.SpotId,ps.EntryAt,ps.IdentityState,ps.BillingWaived,ps.ManualIdentified,ps.NeedsReview,ps.ReviewReason,ps.HourlyRate,ps.LeaseId,ps.PlannedEndAt,ps.BillingVersion,l.StartAt CoverageStart,l.EffectiveEndAt CoverageEnd,
                s.Number SpotNumber,s.ZoneId,z.Name ZoneName,z.CityId,c.Name CityName,z.Address,v.Plate
            FROM dbo.ParkingSessions ps JOIN dbo.Spots s ON s.Id=ps.SpotId JOIN dbo.Zones z ON z.Id=s.ZoneId
            JOIN dbo.Cities c ON c.Id=z.CityId LEFT JOIN dbo.Vehicles v ON v.Id=ps.VehicleId
            LEFT JOIN dbo.Leases l ON l.Id=ps.LeaseId WHERE ps.UserId=@user AND ps.ExitAt IS NULL
            """, new { user })).FirstOrDefault();
        if(session!=null){var charge=SessionCharge(session,DateTimeOffset.UtcNow);session["estimatedCost"]=charge.TotalCost;session["estimatedRegularMinutes"]=charge.RegularMinutes;session["estimatedOvertimeMinutes"]=charge.OvertimeMinutes;}
        var history = await db.Query("SELECT TOP(50) * FROM dbo.vw_Receipts WHERE UserId=@user ORDER BY ExitAt DESC", new { user });
        var bookings = await db.Query("""
            SELECT TOP(30) b.Id,b.SpotId,b.Reference,b.Status,b.CreatedAt,b.ScheduledAt,b.EndsAt,b.IsOpenEnded,b.ExpiresAt,b.NoShowFee,b.CancelReason,(SELECT COUNT(*) FROM dbo.BookingChanges h WHERE h.BookingId=b.Id) ChangeCount,
                z.Id ZoneId,z.Name ZoneName,c.Name CityName,s.Number SpotNumber
            FROM dbo.Bookings b JOIN dbo.Spots s ON s.Id=b.SpotId JOIN dbo.Zones z ON z.Id=s.ZoneId
            JOIN dbo.Cities c ON c.Id=z.CityId WHERE b.UserId=@user ORDER BY b.Id DESC
            """, new { user });
        var debt = await Outstanding(db, user);
        var identityReviews=await SessionReviews(user);
        var pendingIdentity=await db.Query("SELECT ps.Id,ps.EntryAt,ps.ExitAt,ps.HourlyRate,ps.TotalCost,v.Plate,z.Name ZoneName,s.Number SpotNumber FROM dbo.ParkingSessions ps LEFT JOIN dbo.Vehicles v ON v.Id=ps.VehicleId JOIN dbo.Spots s ON s.Id=ps.SpotId JOIN dbo.Zones z ON z.Id=s.ZoneId WHERE ps.UserId=@user AND ps.IdentityState='Pending' AND ps.BillingWaived=0",new{user});
        var accessCommand=(await db.Query("SELECT TOP(1) c.Id,c.Status,c.BookingId,c.LeaseId,c.ValidUntil,c.Error FROM dbo.BarrierCommands c WHERE c.UserId=@user AND c.Target='Lowered' ORDER BY c.CreatedAt DESC",new{user})).FirstOrDefault();
        return new { identityReviews,pendingIdentity,accessCommand,booking, session, history, bookings, debt, wallet = await FundsFor(db, user), serverTime = DateTimeOffset.UtcNow };
    }

    private static Task<decimal> Outstanding(SqlSession db, int user) => db.Scalar<decimal>("""
        SELECT COALESCE((SELECT SUM(s.TotalCost-COALESCE(c.Collected,0)) FROM dbo.ParkingSessions s
        OUTER APPLY(SELECT -SUM(w.Amount) Collected FROM dbo.WalletEntries w WHERE w.SessionId=s.Id) c
        WHERE s.UserId=@user AND s.ExitAt IS NOT NULL AND s.NeedsReview=0 AND s.BillingWaived=0 AND s.IdentityState='Confirmed' AND NOT EXISTS(SELECT 1 FROM dbo.SessionReceipts p WHERE p.SessionId=s.Id)),0)
        +COALESCE((SELECT SUM(f.Amount-COALESCE(c.Collected,0)) FROM dbo.BookingFees f
        OUTER APPLY(SELECT -SUM(w.Amount) Collected FROM dbo.WalletEntries w WHERE w.FeeId=f.Id) c WHERE f.UserId=@user AND NOT EXISTS(SELECT 1 FROM dbo.FeeRefunds r WHERE r.FeeId=f.Id)),0)
        """, new { user });
}
