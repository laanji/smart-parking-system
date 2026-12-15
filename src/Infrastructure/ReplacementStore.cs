using Domain;

namespace Infrastructure;

public sealed partial class SqlStore
{
    public Task<int> OfferReplacement(int? actor, int? booking, int? lease, int target, string reason)
    {
        if (lease.HasValue && !booking.HasValue && actor.HasValue) return OfferLeaseReplacement(actor.Value, lease.Value, target, reason);
        return Transaction(async db =>
        {
            if (!booking.HasValue || lease.HasValue || reason.Trim().Length is < 5 or > 300) throw new BusinessException("Оберіть замовлення та причину.", 400);
            var b = (await db.Query("SELECT b.*,s.ZoneId,s.TypeCode FROM dbo.Bookings b JOIN dbo.Spots s ON s.Id=b.SpotId WHERE b.Id=@booking AND b.Status='Active' AND b.ExpiresAt>SYSUTCDATETIME()", new { booking })).FirstOrDefault()
                ?? throw new BusinessException("Чинне бронювання не знайдено.", 404);
            var old = b.Int("SpotId"); if (old == target) throw new BusinessException("Оберіть інше місце.");
            foreach (var spot in new[] { old, target }.Order()) await LockSpot(db, spot);
            var user = b.Int("UserId"); await LockUser(db, user, true);
            var candidate = (await db.Query("SELECT s.TypeCode,z.Id ZoneId,z.CityId,z.IsCovered TargetCovered,a.IsCovered OldCovered,t.Id TariffId,t.HourlyRate,CONVERT(int,z.Location.STDistance(a.Location)) DistanceMeters,a.CityId OldCity FROM dbo.Spots s JOIN dbo.Zones z ON z.Id=s.ZoneId JOIN dbo.Zones a ON a.Id=@oldZone JOIN dbo.Tariffs t ON t.ZoneId=z.Id AND t.ValidTo IS NULL WHERE s.Id=@target", new { target, oldZone = b.Int("ZoneId") })).FirstOrDefault()
                ?? throw new BusinessException("Місце заміни не знайдено.", 404);
            if (candidate.Text("TypeCode") != b.Text("TypeCode") || candidate.Int("CityId") != candidate.Int("OldCity") || candidate.Int("DistanceMeters") > 2000 || (candidate.Bool("OldCovered")&&!candidate.Bool("TargetCovered")))
                throw new BusinessException("Заміна має бути того самого типу, у цьому місті, в межах 2 км.");
            await ValidateSelectedVehicle(db,user,target,b["VehicleId"] as int?);
            await BookingSpace(db, target, b.Time("ScheduledAt"), ReservationEnd(b));
            var previous = await db.Scalar<int>("SELECT Id FROM dbo.ServiceReplacements WHERE BookingId=@booking AND NewSpotId=@target AND Status='Offered' AND OfferExpiresAt>SYSUTCDATETIME()", new { booking, target });
            if (previous != 0) return previous;
            var price = Math.Min(b.Money("ReservedRate"), candidate.Money("HourlyRate"));
            if (candidate.Int("ZoneId") != b.Int("ZoneId")) price = Math.Round(price * .9m, 2, MidpointRounding.AwayFromZero);
            var id = await db.Scalar<int>("INSERT dbo.ServiceReplacements(UserId,BookingId,OldSpotId,NewSpotId,OfferedBy,Reason,OfferedRate,OfferExpiresAt,IsAutomatic,DistanceMeters) VALUES(@user,@booking,@old,@target,@actor,@reason,@price,@expiry,@automatic,@distance);SELECT CAST(SCOPE_IDENTITY() AS int)", new { user, booking, old, target, actor, reason, price, expiry = b.Time("ExpiresAt").UtcDateTime, automatic = !actor.HasValue, distance = candidate.Int("DistanceMeters") });
            await db.Execute("UPDATE dbo.Bookings SET ServiceIssue=1 WHERE Id=@booking", new { booking });
            await Notify(db, user, "replacement:" + id, "Доступна рівноцінна заміна місця. Ціна не вища за погоджену; на сусідній парковці — додаткова знижка 10%. Оберіть у поїздках.");
            await Audit(db, actor, "OfferReplacement", "Replacement", id, reason); return id;
        });
    }

    private async Task SuggestAutomaticReplacements()
    {
        await using var db = await Open();
        var affected = await db.Query("""
            SELECT b.Id,b.SpotId,b.VehicleId,s.ZoneId,s.TypeCode FROM dbo.Bookings b JOIN dbo.Spots s ON s.Id=b.SpotId
            JOIN dbo.vw_SpotAvailability a ON a.Id=b.SpotId WHERE b.Status='Active' AND b.ExpiresAt>SYSUTCDATETIME()
            AND b.ScheduledAt<=DATEADD(MINUTE,15,SYSUTCDATETIME()) AND b.ArrivalConfirmedAt IS NULL
            AND(a.Status IN('Occupied','Blocked','Unknown') OR a.RawOccupied=1)
            AND NOT EXISTS(SELECT 1 FROM dbo.ServiceReplacements r WHERE r.BookingId=b.Id AND r.IsAutomatic=1)
            """);
        foreach (var b in affected)
        {
            var candidates = await db.Query("""
                SELECT TOP(12) s.Id FROM dbo.vw_SpotAvailability s JOIN dbo.Zones z ON z.Id=s.ZoneId
                JOIN dbo.Zones a ON a.Id=@zone WHERE s.Id<>@spot AND s.TypeCode=@type AND s.Status='Free' AND s.RawOccupied=0
                AND z.IsActive=1 AND z.CityId=a.CityId AND(a.IsCovered=0 OR z.IsCovered=1) AND(@vehicle IS NOT NULL OR z.HasEntryCamera=0) AND z.Location.STDistance(a.Location)<=2000
                ORDER BY CASE WHEN z.Id=a.Id THEN 0 ELSE 1 END,z.Location.STDistance(a.Location),s.Id
                """, new { zone = b.Int("ZoneId"), spot = b.Int("SpotId"), type = b.Text("TypeCode"),vehicle=b["VehicleId"] });
            var offered = 0;
            foreach (var candidate in candidates)
            {
                try { await OfferReplacement(null, b.Int("Id"), null, candidate.Int("Id"), "Автоматичний підбір: початкове місце зараз недоступне"); offered++; }
                catch (BusinessException) { /* Candidate changed or its interval is unavailable; try the next. */ }
                if (offered == 3) break;
            }
        }
    }

    private static async Task AcceptBookingReplacement(SqlSession db, Dictionary<string, object?> offer, int user)
    {
        var id = offer.Int("Id"); var old = offer.Int("OldSpotId"); var target = offer.Int("NewSpotId"); var booking = offer.Int("BookingId");
        if (offer["OfferExpiresAt"] != null && offer.Time("OfferExpiresAt") <= DateTimeOffset.UtcNow) throw new BusinessException("Пропозиція прострочена. Оновіть поїздки.");
        var b = (await db.Query("SELECT * FROM dbo.Bookings WHERE Id=@booking AND UserId=@user AND Status='Active' AND SpotId=@old AND ExpiresAt>SYSUTCDATETIME()", new { booking, user, old })).FirstOrDefault()
            ?? throw new BusinessException("Бронювання вже завершено або змінено.");
        if (b["ArrivalConfirmedAt"] != null) throw new BusinessException("Доступ до початкового місця вже відкрито. Спочатку відкличте дозвіл через підтримку.");
        await BookingSpace(db, target, b.Time("ScheduledAt"), ReservationEnd(b));
        await ValidateSelectedVehicle(db, user, target, b["VehicleId"] as int?);
        var tariff = (await db.Query("SELECT t.Id,t.HourlyRate FROM dbo.Tariffs t JOIN dbo.Spots s ON s.ZoneId=t.ZoneId WHERE s.Id=@target AND t.ValidTo IS NULL", new { target })).Single();
        var rate = Math.Min(b.Money("ReservedRate"), offer["OfferedRate"] == null ? tariff.Money("HourlyRate") : offer.Money("OfferedRate"));
        var expiry=b.Time("ExpiresAt");var extra=DateTimeOffset.UtcNow.AddMinutes(15);
        if(extra>expiry)expiry=extra;
        if(b["EndsAt"]!=null&&expiry>b.Time("EndsAt"))expiry=b.Time("EndsAt");
        await db.Execute("UPDATE dbo.BarrierCommands SET Status='Failed',CompletedAt=SYSUTCDATETIME(),Error=N'Користувач прийняв заміну' WHERE BookingId=@booking AND Status='Pending';UPDATE dbo.ServiceReplacements SET Status='Accepted',RespondedAt=SYSUTCDATETIME() WHERE Id=@id;UPDATE dbo.Bookings SET SpotId=@target,TariffId=@tariff,ReservedRate=@rate,NoShowFee=0,ExpiresAt=@expiry,ArrivalConfirmedAt=NULL,ServiceIssue=1 WHERE Id=@booking;UPDATE dbo.WalletHolds SET Amount=@hold WHERE BookingId=@booking AND Status='Active' AND SessionId IS NULL;UPDATE dbo.ServiceReplacements SET Status='Declined',RespondedAt=SYSUTCDATETIME() WHERE BookingId=@booking AND Status='Offered' AND Id<>@id", new { booking, id, target, tariff = tariff.Int("Id"), rate, expiry=expiry.UtcDateTime, hold = BookingPolicy.Guarantee(rate) });
    }
}
