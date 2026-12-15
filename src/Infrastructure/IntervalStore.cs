using Domain;

namespace Infrastructure;

public sealed partial class SqlStore
{
    public async Task EnsureAccessHardware()
    {
        await using var db = await Open();
        await db.Execute("""
            INSERT dbo.ParkingBarriers(SpotId,SerialNumber,State,LastSeenAt)
            SELECT s.Id,CONCAT('BL-',s.Id),CASE WHEN se.RawOccupied=1 OR se.StableOccupied=1 THEN 'Lowered' ELSE 'Raised' END,SYSUTCDATETIME()
            FROM dbo.Spots s LEFT JOIN dbo.Sensors se ON se.SpotId=s.Id WHERE NOT EXISTS(SELECT 1 FROM dbo.ParkingBarriers p WHERE p.SpotId=s.Id);
            UPDATE p SET State='Lowered' FROM dbo.ParkingBarriers p JOIN dbo.Sensors se ON se.SpotId=p.SpotId
            WHERE p.IsSimulated=1 AND p.DeviceSessionId IS NULL AND p.LastSequence=0 AND(se.RawOccupied=1 OR se.StableOccupied=1)
            AND NOT EXISTS(SELECT 1 FROM dbo.BarrierCommands c WHERE c.BarrierId=p.Id);
            """);
    }

    private static ParkingCharge SessionCharge(Dictionary<string, object?> row, DateTimeOffset exit)
    {
        var entry = row.Time("EntryAt"); var rate = row.Money("HourlyRate");
        if (row.TryGetValue("BillingVersion", out var version) && Convert.ToInt32(version) >= 1)
            return IntervalBilling.Calculate(entry, exit, rate, row["PlannedEndAt"] == null ? null : row.Time("PlannedEndAt"), row["LeaseId"] != null, Convert.ToInt32(version)>=2);
        if (row["LeaseId"] != null)
        {
            var old = LeaseRules.Charge(entry, exit, rate, row.Time("CoverageStart"), row.Time("CoverageEnd"));
            return new(old.BillableMinutes, 0, old.TotalCost, 0);
        }
        return new(ParkingRules.BillableMinutes(entry, exit), 0, ParkingRules.Cost(entry, exit, rate), 0);
    }

    public Task<object> ExtendParking(int user, int session, DateTimeOffset end, DateTimeOffset? expectedEnd,Guid? requestId=null) => Transaction<object>(async db =>
    {
        static DateTimeOffset Precision(DateTimeOffset time)=>new(time.UtcTicks-time.UtcTicks%TimeSpan.TicksPerMillisecond,TimeSpan.Zero);
        end=Precision(end);if(expectedEnd.HasValue)expectedEnd=Precision(expectedEnd.Value);
        var row = (await db.Query("SELECT * FROM dbo.ParkingSessions WHERE Id=@session AND UserId=@user", new { session, user })).FirstOrDefault()
            ?? throw new BusinessException("Стоянку не знайдено.", 404);
        await LockSpot(db, row.Int("SpotId")); await LockUser(db, user);
        if(requestId==Guid.Empty)throw new BusinessException("Некоректний ідентифікатор продовження.",400);
        if(requestId.HasValue)
        {
            var prior=(await db.Query("SELECT * FROM dbo.BookingChanges WHERE UserId=@user AND RequestKey=@requestId",new{user,requestId})).FirstOrDefault();
            if(prior!=null)
            {
                if(prior.Text("ChangeKind")!="Extend"||prior["BookingId"] as int? !=row["BookingId"] as int?||prior.Time("NewEndsAt")!=end||!expectedEnd.HasValue||prior.Time("OldEndsAt")!=expectedEnd.Value)throw new BusinessException("Ідентифікатор уже використано для інших умов.",400);
                return new{endsAt=prior.Time("NewEndsAt"),hourlyRate=prior.Money("NewRate"),repeated=true};
            }
        }
        row = (await db.Query("SELECT * FROM dbo.ParkingSessions WHERE Id=@session AND UserId=@user AND ExitAt IS NULL", new { session, user })).FirstOrDefault()
            ?? throw new BusinessException("Стоянку вже завершено.");
        if (row["BookingId"] == null || row["PlannedEndAt"] == null || row.Int("BillingVersion") < 1 || row.Bool("NeedsReview") || row.Text("IdentityState") != "Confirmed")
            throw new BusinessException("Продовження доступне для підтвердженої інтервальної стоянки без спору.");
        await RequireParkingAccount(db, user);
        var old = row.Time("PlannedEndAt");
        if (!expectedEnd.HasValue || old != expectedEnd.Value) throw new BusinessException("Умови вже змінилися. Оновіть стоянку.");
        if (old <= DateTimeOffset.UtcNow) throw new BusinessException("Після початку перевищення погоджений строк не змінюється. Вартість рахується за тарифом ×4.");
        if (end <= old || end > row.Time("EntryAt").AddDays(7)) throw new BusinessException("Нове завершення має бути пізнішим, у межах 7 днів від заїзду.", 400);
        var booking = row.Int("BookingId");
        await BookingSpace(db, row.Int("SpotId"), old, end, booking);
        await db.Execute("UPDATE dbo.Bookings SET EndsAt=@end WHERE Id=@booking;UPDATE dbo.ParkingSessions SET PlannedEndAt=@end WHERE Id=@session AND ExitAt IS NULL", new { booking, session, end = end.UtcDateTime });
        await db.Execute("INSERT dbo.BookingChanges(BookingId,UserId,RequestKey,OldScheduledAt,NewScheduledAt,OldRate,NewRate,ChangeKind,OldEndsAt,NewEndsAt) SELECT Id,@user,@requestId,ScheduledAt,ScheduledAt,ReservedRate,ReservedRate,'Extend',@old,@end FROM dbo.Bookings WHERE Id=@booking",new{booking,user,requestId=requestId??Guid.NewGuid(),old=old.UtcDateTime,end=end.UtcDateTime});
        await Audit(db, user, "ExtendParking", "Session", session, $"{old:O} → {end:O}; погоджена ставка незмінна");
        await Notify(db, user, "extended:" + session + ":" + end.UtcTicks, "Стоянку продовжено. Новий погоджений час завершення збережено.");
        return new { endsAt = end, hourlyRate = row.Money("HourlyRate"),repeated=false };
    });

    public async Task<object> BookingChangeHistory(int user,int booking)
    {
        await using var db=await Open();
        if(await db.Scalar<int>("SELECT COUNT(*) FROM dbo.Bookings WHERE Id=@booking AND UserId=@user",new{booking,user})==0)throw new BusinessException("Бронювання не знайдено.",404);
        return await db.Query("SELECT h.*,u.FullName ActorName FROM dbo.BookingChanges h JOIN dbo.Users u ON u.Id=h.UserId WHERE h.BookingId=@booking ORDER BY h.CreatedAt,h.Id",new{booking});
    }

    public async Task CheckIntervalOperations()
    {
        await using var scan = await Open();
        var rows = await scan.Query("SELECT Id,SpotId,UserId,PlannedEndAt FROM dbo.ParkingSessions WHERE ExitAt IS NULL AND UserId IS NOT NULL AND BillingVersion>=1 AND PlannedEndAt IS NOT NULL AND BillingWaived=0 AND PlannedEndAt<=DATEADD(MINUTE,20,SYSUTCDATETIME())");
        foreach (var s in rows) await Transaction(async db =>
        {
            var user = s.Int("UserId"); var id = s.Int("Id"); await LockSpot(db, s.Int("SpotId")); await LockUser(db, user, true);
            if (await db.Scalar<int>("SELECT COUNT(*) FROM dbo.ParkingSessions WHERE Id=@id AND ExitAt IS NULL AND PlannedEndAt=@end", new { id, end = s.Time("PlannedEndAt").UtcDateTime }) == 0) return false;
            var late = s.Time("PlannedEndAt") <= DateTimeOffset.UtcNow;
            var key = (late ? "overtime:" : "ending:") + id + ":" + s.Time("PlannedEndAt").UtcTicks;
            await Notify(db, user, key, late ? "Погоджений час стоянки завершився. Перевищення оплачується похвилинно за тарифом ×4. Звільніть місце." : "До завершення стоянки лишилося до 20 хвилин. Виїдьте вчасно або перевірте можливість продовження.");
            if (late) await NotifyStaff(db, "overtime:" + id, "Стоянка №" + id + " перевищила погоджений час. Наступним бронюванням можуть знадобитися заміни.");
            return true;
        });
        await SuggestAutomaticReplacements();
    }
}
