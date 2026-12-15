using Domain;
namespace Infrastructure;

public sealed partial class SqlStore
{
    private static async Task<bool> MaintenanceOverlap(SqlSession db, int zone, DateTime start, DateTime end) => await db.Scalar<int>("SELECT COUNT(*) FROM dbo.MaintenanceWindows WHERE ZoneId=@zone AND CancelledAt IS NULL AND StartsAt<@end AND EndsAt>@start", new { zone, start, end }) > 0;
    public async Task<object> ServiceData(int? user = null)
    {
        await using var db = await Open();
        var replacements = await db.Query("SELECT TOP(100) r.*,z.Name ZoneName,nz.Name NewZoneName,nz.Address NewAddress,nz.Location.Lat Latitude,nz.Location.Long Longitude,a.Number OldNumber,b.Number NewNumber FROM dbo.ServiceReplacements r JOIN dbo.Spots a ON a.Id=r.OldSpotId JOIN dbo.Spots b ON b.Id=r.NewSpotId JOIN dbo.Zones z ON z.Id=a.ZoneId JOIN dbo.Zones nz ON nz.Id=b.ZoneId WHERE (@user IS NULL OR r.UserId=@user) ORDER BY r.Id DESC", new { user });
        if (user.HasValue) return new { replacements };
        var maintenance = await db.Query("SELECT m.*,z.Name ZoneName FROM dbo.MaintenanceWindows m JOIN dbo.Zones z ON z.Id=m.ZoneId ORDER BY m.Id DESC");
        var bookings = await db.Query("SELECT TOP(200) b.*,z.Id ZoneId,z.Name ZoneName,s.Number SpotNumber,u.FullName DriverName FROM dbo.Bookings b JOIN dbo.Spots s ON s.Id=b.SpotId JOIN dbo.Zones z ON z.Id=s.ZoneId JOIN dbo.Users u ON u.Id=b.UserId WHERE b.Status='Active' ORDER BY b.ScheduledAt");
        var reviews = await db.Query("SELECT ps.*,z.Name ZoneName,s.Number SpotNumber,u.FullName DriverName FROM dbo.ParkingSessions ps JOIN dbo.Spots s ON s.Id=ps.SpotId JOIN dbo.Zones z ON z.Id=s.ZoneId LEFT JOIN dbo.Users u ON u.Id=ps.UserId WHERE ps.NeedsReview=1 ORDER BY ps.Id DESC");
        var identityReviews=await SessionReviews();
        var anonymous=await db.Query("SELECT ps.Id,ps.SpotId,ps.EntryAt,z.Name ZoneName,s.Number SpotNumber FROM dbo.ParkingSessions ps JOIN dbo.Spots s ON s.Id=ps.SpotId JOIN dbo.Zones z ON z.Id=s.ZoneId WHERE ps.ExitAt IS NULL AND ps.UserId IS NULL AND ps.BillingWaived=0 ORDER BY ps.Id DESC");
        return new { identityReviews,anonymous,replacements, maintenance, bookings, reviews };
    }
    private static void ValidateMaintenance(DateTimeOffset start, DateTimeOffset end)
    {
        if (end <= start || end <= DateTimeOffset.UtcNow || start > DateTimeOffset.UtcNow.AddYears(1) || end - start > TimeSpan.FromDays(365)) throw new BusinessException("Перевірте період робіт: завершення в майбутньому, тривалість до року.", 400);
    }
    public async Task<object> MaintenanceImpact(int zone, DateTimeOffset start, DateTimeOffset end)
    {
        ValidateMaintenance(start, end); await using var db = await Open(); return await db.Query("""
        SELECT 'Booking' Kind,b.Id,u.FullName DriverName,b.ScheduledAt StartsAt,b.EndsAt EndsAt FROM dbo.Bookings b JOIN dbo.Spots s ON s.Id=b.SpotId JOIN dbo.Users u ON u.Id=b.UserId
        WHERE s.ZoneId=@zone AND b.Status='Active' AND b.ScheduledAt<@until AND COALESCE(b.EndsAt,CASE WHEN b.IsOpenEnded=1 THEN CONVERT(datetime2,'9999-12-31') ELSE b.ExpiresAt END)>@at
        UNION ALL SELECT 'Lease',l.Id,u.FullName,l.StartAt,l.EffectiveEndAt FROM dbo.Leases l JOIN dbo.Spots s ON s.Id=l.SpotId JOIN dbo.Users u ON u.Id=l.UserId
        WHERE s.ZoneId=@zone AND l.Status='Active' AND l.StartAt<@until AND l.EffectiveEndAt>@at
        UNION ALL SELECT 'Session',ps.Id,COALESCE(u.FullName,N'Невстановлений заїзд'),ps.EntryAt,NULL FROM dbo.ParkingSessions ps JOIN dbo.Spots s ON s.Id=ps.SpotId LEFT JOIN dbo.Users u ON u.Id=ps.UserId
        WHERE s.ZoneId=@zone AND ps.ExitAt IS NULL
        """, new { zone, at = start.UtcDateTime, until = end.UtcDateTime });
    }
    public Task<int> ScheduleMaintenance(int actor, int zone, DateTimeOffset start, DateTimeOffset end, string reason) => Transaction(async db =>
    {
        ValidateMaintenance(start, end); if (reason.Trim().Length is < 5 or > 300) throw new BusinessException("Причина: від 5 до 300 символів.", 400);
        await LockZone(db, zone); foreach (var s in await db.Query("SELECT Id FROM dbo.Spots WHERE ZoneId=@zone ORDER BY Id", new { zone })) await LockSpot(db, s.Int("Id"));
        if (await MaintenanceOverlap(db, zone, start.UtcDateTime, end.UtcDateTime)) throw new BusinessException("На цей період уже є роботи.");
        var id = await db.Scalar<int>("INSERT dbo.MaintenanceWindows(ZoneId,StartsAt,EndsAt,Reason,CreatedBy) OUTPUT inserted.Id VALUES(@zone,@at,@until,@reason,@actor)", new { zone, at = start.UtcDateTime, until = end.UtcDateTime, reason = reason.Trim(), actor });
        foreach (var b in await db.Query("SELECT b.Id,b.UserId FROM dbo.Bookings b JOIN dbo.Spots s ON s.Id=b.SpotId WHERE s.ZoneId=@zone AND b.Status='Active' AND b.ScheduledAt<@until AND COALESCE(b.EndsAt,CASE WHEN b.IsOpenEnded=1 THEN CONVERT(datetime2,'9999-12-31') ELSE b.ExpiresAt END)>@at ORDER BY b.UserId,b.Id", new { zone, at = start.UtcDateTime, until = end.UtcDateTime }))
        {
            var user = b.Int("UserId"); var booking = b.Int("Id"); await LockUser(db, user, true);
            await db.Execute("UPDATE dbo.Bookings SET Status='Cancelled',ClosedAt=SYSUTCDATETIME(),ServiceIssue=1,CancelReason=N'Планові роботи: '+@reason WHERE Id=@booking", new { booking, reason = reason.Trim() }); await ReleaseBookingHold(db, booking);
            await Notify(db, user, "maintenance-booking:" + id + ":" + booking, "Бронювання скасовано через планові роботи. Штрафу немає, кошти розблоковано.");
        }
        foreach (var l in await db.Query("SELECT l.Id,l.UserId FROM dbo.Leases l JOIN dbo.Spots s ON s.Id=l.SpotId WHERE s.ZoneId=@zone AND l.Status='Active' AND l.StartAt<@until AND l.EffectiveEndAt>@at ORDER BY l.UserId,l.Id", new { zone, at = start.UtcDateTime, until = end.UtcDateTime }))
        { await LockUser(db, l.Int("UserId"), true); await Notify(db, l.Int("UserId"), "maintenance-lease:" + id + ":" + l.Int("Id"), "На парковці абонемента заплановані роботи. Доступне повне повернення; зверніться до оператора.", "#leases"); }
        foreach (var ps in await db.Query("SELECT ps.Id,ps.UserId FROM dbo.ParkingSessions ps JOIN dbo.Spots s ON s.Id=ps.SpotId WHERE s.ZoneId=@zone AND ps.ExitAt IS NULL AND ps.UserId IS NOT NULL", new { zone }))
        { await LockUser(db, ps.Int("UserId"), true); await Notify(db, ps.Int("UserId"), "maintenance-session:" + id + ":" + ps.Int("Id"), "На парковці заплановані роботи. Перевірте період у картці парковки та виїдьте до початку робіт."); }
        await Audit(db, actor, "Maintenance", "Zone", zone, reason.Trim()); return id;
    });
    public Task CancelMaintenance(int actor, int id) => Transaction(async db =>
    {
        var zone = await db.Scalar<int>("SELECT ZoneId FROM dbo.MaintenanceWindows WHERE Id=@id", new { id }); if (zone == 0) throw new BusinessException("Роботи не знайдено.", 404); await LockZone(db, zone);
        await db.Execute("UPDATE dbo.MaintenanceWindows SET CancelledAt=COALESCE(CancelledAt,SYSUTCDATETIME()) WHERE Id=@id", new { id }); await Audit(db, actor, "CancelMaintenance", "Zone", zone, "Роботи скасовано; попередні скасовані броні автоматично не відновлюються"); return true;
    });
    private Task<int> OfferLeaseReplacement(int actor,int lease,int target,string reason)=>Transaction(async db=>
    {
        if(reason.Trim().Length is <5 or >300)throw new BusinessException("Вкажіть причину (5–300 символів).",400);
        var source=(await db.Query("SELECT SpotId,UserId FROM dbo.Leases WHERE Id=@lease AND Status='Active' AND EffectiveEndAt>SYSUTCDATETIME()",new{lease})).FirstOrDefault()??throw new BusinessException("Абонемент не знайдено.",404);
        var old=source.Int("SpotId");var user=source.Int("UserId");if(old==target)throw new BusinessException("Оберіть інше місце.");
        foreach(var spot in new[]{old,target}.Order())await LockSpot(db,spot);await LockUser(db,user,true);
        if(await db.Scalar<int>("SELECT COUNT(*) FROM dbo.Spots a JOIN dbo.Spots b ON b.Id=@target WHERE a.Id=@old AND a.ZoneId=b.ZoneId AND a.TypeCode=b.TypeCode",new{target,old})==0)throw new BusinessException("Для абонемента потрібен той самий тип місця на цій парковці.");
        if(await db.Scalar<int>("SELECT COUNT(*) FROM dbo.ParkingSessions WHERE LeaseId=@lease AND ExitAt IS NULL",new{lease})>0)throw new BusinessException("Спочатку завершіть стоянку.");
        if(await db.Scalar<int>("SELECT COUNT(*) FROM dbo.ServiceReplacements WHERE LeaseId=@lease AND Status='Offered'",new{lease})>0)throw new BusinessException("Для абонемента вже є пропозиція.");
        var id=await db.Scalar<int>("INSERT dbo.ServiceReplacements(UserId,LeaseId,OldSpotId,NewSpotId,OfferedBy,Reason) VALUES(@user,@lease,@old,@target,@actor,@reason);SELECT CAST(SCOPE_IDENTITY() AS int)",new{user,lease,old,target,actor,reason=reason.Trim()});
        await Notify(db,user,"replacement:"+id,"Оператор запропонував заміну місця абонемента. Ціна й строк зберігаються.");await Audit(db,actor,"OfferReplacement","Replacement",id,reason.Trim());return id;
    });
    public Task RespondReplacement(int user, int id, bool accept) => Transaction(async db =>
    {
        var offer = (await db.Query("SELECT * FROM dbo.ServiceReplacements WHERE Id=@id AND UserId=@user", new { id, user })).FirstOrDefault() ?? throw new BusinessException("Пропозицію не знайдено.", 404);
        var old = offer.Int("OldSpotId"); var target = offer.Int("NewSpotId"); foreach (var spot in new[] { old, target }.Order()) await LockSpot(db, spot); await LockUser(db, user);
        offer = (await db.Query("SELECT * FROM dbo.ServiceReplacements WHERE Id=@id AND UserId=@user", new { id, user }))[0]; if (offer.Text("Status") != "Offered")
        {
            if(offer.Text("Status")==(accept?"Accepted":"Declined"))return true;
            throw new BusinessException("Пропозицію вже закрито іншим рішенням. Оновіть поїздки.");
        }
        if (accept)
        {
            if (offer["BookingId"] != null)
            {
                await AcceptBookingReplacement(db,offer,user);
            }
            else
            {
                var lease = offer.Int("LeaseId"); var l = (await db.Query("SELECT * FROM dbo.Leases WHERE Id=@lease AND Status='Active' AND SpotId=@old AND EffectiveEndAt>SYSUTCDATETIME()", new { lease, old })).FirstOrDefault() ?? throw new BusinessException("Абонемент уже завершено.");
                if (await db.Scalar<int>("SELECT COUNT(*) FROM dbo.ParkingSessions WHERE LeaseId=@lease AND ExitAt IS NULL", new { lease }) > 0) throw new BusinessException("Спочатку виїдьте.");
                await ValidateLeaseSpace(db, target, new LeasePeriod(DateOnly.FromDateTime((DateTime)l["StartDate"]!), DateOnly.FromDateTime((DateTime)l["EndDate"]!), l.Time("StartAt").UtcDateTime, l.Time("EndAt").UtcDateTime));
                await db.Execute("UPDATE dbo.ServiceReplacements SET Status='Accepted',RespondedAt=SYSUTCDATETIME() WHERE Id=@id", new { id }); await db.Execute("UPDATE dbo.Leases SET SpotId=@target,ArrivalConfirmedAt=NULL WHERE Id=@lease", new { target, lease });
            }
        }
        await db.Execute("UPDATE dbo.ServiceReplacements SET Status=@status,RespondedAt=SYSUTCDATETIME() WHERE Id=@id", new { id, status = accept ? "Accepted" : "Declined" });
        await Notify(db, user, "replacement-result:" + id, accept ? "Заміна підтверджена. Погоджений строк збережено. Ціна не вища за початкову." : "Заміна відхилена. Початкове замовлення не змінено."); await Audit(db, user, "ReplacementResponse", "Replacement", id, accept ? "Прийнято" : "Відхилено"); return true;
    });
    public async Task CheckJourneyContinuity(bool restarted = false)
    {
        await using var scan = await Open();
        foreach (var s in await scan.Query("SELECT ps.Id,ps.SpotId,ps.UserId FROM dbo.ParkingSessions ps LEFT JOIN dbo.Sensors se ON se.SpotId=ps.SpotId WHERE ps.ExitAt IS NULL AND ps.NeedsReview=0 AND (@restarted=1 OR se.Id IS NULL OR se.IsEnabled=0 OR se.LastSeenAt<DATEADD(SECOND,-90,SYSUTCDATETIME()))", new { restarted })) await Transaction(async db =>
        {
            var session = s.Int("Id"); await LockSpot(db, s.Int("SpotId")); if (s["UserId"] != null) await LockUser(db, s.Int("UserId"), true);
            await db.Execute("UPDATE dbo.ParkingSessions SET NeedsReview=1,ReviewReason=@reason WHERE Id=@session AND ExitAt IS NULL", new { session, reason = restarted ? "Сервер перезапускався під час стоянки" : "Втрачено зв’язок із датчиком" });
            if (s["UserId"] != null) await Notify(db, s.Int("UserId"), "session-review:" + session, "Через перерву зв’язку час стоянки перевірить оператор. Остаточне списання очікує перевірки."); return true;
        });
        await scan.Execute("UPDATE b SET ServiceIssue=1 FROM dbo.Bookings b JOIN dbo.vw_SpotAvailability a ON a.Id=b.SpotId WHERE b.Status='Active' AND b.ScheduledAt<=SYSUTCDATETIME() AND b.ExpiresAt>SYSUTCDATETIME() AND (@restarted=1 OR a.Status IN('Blocked','Unknown','Occupied') OR a.RawOccupied=1)", new { restarted });
        var reminders = await scan.Query("""
        SELECT 'booking-reminder:' Prefix,b.Id,b.UserId,N'Наближається час прибуття. Якщо плани змінилися, скасуйте бронювання до завершення вікна.' Message,'#trips' Link
        FROM dbo.Bookings b WHERE b.Status='Active' AND b.ScheduledAt>SYSUTCDATETIME() AND b.ScheduledAt<=DATEADD(MINUTE,30,SYSUTCDATETIME())
        UNION ALL SELECT 'lease-reminder:',l.Id,l.UserId,N'Абонемент завершується протягом доби. Після завершення покриття — похвилинна оплата за тарифом ×4.','#leases'
        FROM dbo.Leases l WHERE l.Status='Active' AND l.EffectiveEndAt>SYSUTCDATETIME() AND l.EffectiveEndAt<=DATEADD(DAY,1,SYSUTCDATETIME())
        """);
        foreach (var n in reminders) await Transaction(async db => { await LockUser(db, n.Int("UserId"), true); await Notify(db, n.Int("UserId"), n.Text("Prefix") + n.Int("Id"), n.Text("Message"), n.Text("Link")); return true; });
    }
    public Task ReviewSession(int actor, int session, DateTimeOffset exit, string reason) => Transaction(async db =>
    {
        var initial = (await db.Query("SELECT SpotId,UserId FROM dbo.ParkingSessions WHERE Id=@session AND NeedsReview=1", new { session })).FirstOrDefault() ?? throw new BusinessException("Стоянка не потребує перевірки.", 404);
        await LockSpot(db, initial.Int("SpotId")); if (initial["UserId"] != null) await LockUser(db, initial.Int("UserId"), true);
        var row = (await db.Query("SELECT ps.*,l.StartAt CoverageStart,l.EffectiveEndAt CoverageEnd FROM dbo.ParkingSessions ps LEFT JOIN dbo.Leases l ON l.Id=ps.LeaseId WHERE ps.Id=@session AND ps.NeedsReview=1", new { session })).FirstOrDefault() ?? throw new BusinessException("Стоянку вже перевірено.");
        if (exit < row.Time("EntryAt") || exit > DateTimeOffset.UtcNow || reason.Trim().Length is < 5 or > 300) throw new BusinessException("Вкажіть фактичний час виїзду та обґрунтування.", 400);
        await db.Execute("UPDATE dbo.ParkingSessions SET NeedsReview=0,ReviewedBy=@actor,ReviewedAt=SYSUTCDATETIME(),ReviewReason=@reason WHERE Id=@session", new { session, actor, reason = reason.Trim() }); row["NeedsReview"] = false;
        await CloseSessionAt(db, row, exit); await Audit(db, actor, "ReviewSession", "Session", session, reason.Trim()); return true;
    });
}
