using System.Security.Cryptography;
using Domain;
namespace Infrastructure;

public sealed partial class SqlStore
{
    private static DateTimeOffset ReservationEnd(Dictionary<string, object?> b) => b["EndsAt"] != null ? b.Time("EndsAt") : b.Bool("IsOpenEnded") ? DateTimeOffset.MaxValue.AddDays(-1) : b.Time("ExpiresAt");

    private static async Task<Dictionary<string, object?>> BookingSpace(SqlSession db,int spot,DateTimeOffset at,DateTimeOffset until,int exclude=0)
    {
        var p=(await db.Query("SELECT s.*,z.IsActive ZoneActive,z.HasEntryCamera,t.Id TariffId,t.HourlyRate,a.Status,a.RawOccupied,a.BarrierState,a.BarrierEnabled,a.BarrierLastSeenAt FROM dbo.Spots s JOIN dbo.Zones z ON z.Id=s.ZoneId JOIN dbo.Tariffs t ON t.ZoneId=z.Id AND t.ValidTo IS NULL LEFT JOIN dbo.vw_SpotAvailability a ON a.Id=s.Id WHERE s.Id=@spot",new{spot})).FirstOrDefault()??throw new BusinessException("Місце не знайдено.",404);
        if(!p.Bool("IsActive")||!p.Bool("ZoneActive")||p.Bool("IsBlocked"))throw new BusinessException("Місце недоступне.");
        if(p.Text("Status")=="Unknown"||p.Text("BarrierState") is "Fault" or "Unknown"||!p.Bool("BarrierEnabled"))throw new BusinessException("Обладнання місця зараз несправне або не підтверджує стан. Оберіть інше місце.");
        if(at<=DateTimeOffset.UtcNow.AddSeconds(5)&&(p.Text("Status")!="Free"||p.Bool("RawOccupied")))throw new BusinessException("Зараз місце зайняте, зарезервоване або обладнання недоступне.");
        if(await db.Scalar<int>("SELECT COUNT(*) FROM dbo.Bookings b WHERE SpotId=@spot AND Id<>@exclude AND(b.Status='Active' OR(b.Status='Fulfilled' AND EXISTS(SELECT 1 FROM dbo.ParkingSessions ps WHERE ps.BookingId=b.Id AND ps.ExitAt IS NULL))) AND ScheduledAt<@until AND COALESCE(EndsAt,CASE WHEN IsOpenEnded=1 THEN CONVERT(datetime2,'9999-12-30') ELSE ExpiresAt END)>@at",new{spot,exclude,at=at.UtcDateTime,until=until.UtcDateTime})>0)throw new BusinessException("Місце вже заброньоване на частину інтервалу.");
        if(await db.Scalar<int>("SELECT COUNT(*) FROM dbo.Leases WHERE SpotId=@spot AND Status='Active' AND StartAt<@until AND EffectiveEndAt>@at",new{spot,at=at.UtcDateTime,until=until.UtcDateTime})>0)throw new BusinessException("Місце орендоване на цей час.");
        if(await MaintenanceOverlap(db,p.Int("ZoneId"),at.UtcDateTime,until.UtcDateTime))throw new BusinessException("На цей період заплановані роботи.");return p;
    }
    public async Task<object> BookingQuote(int spot,DateTimeOffset? arrival,DateTimeOffset? endsAt=null,bool openEnded=false)
    {
        var now=DateTimeOffset.UtcNow;var at=BookingPolicy.Arrival(arrival,now);var end=IntervalBilling.End(at,endsAt,openEnded,now);
        await using var db=await Open();var p=await BookingSpace(db,spot,at,end??DateTimeOffset.MaxValue.AddDays(-1));var rate=p.Money("HourlyRate");
        return new{arrivalAt=at,endsAt=end,openEnded,expiresAt=at.AddMinutes(15),hourlyRate=rate,minuteRate=rate/60,overtimeMultiplier=4,overtimeMinuteRate=rate*4/60,guarantee=BookingPolicy.Guarantee(rate),noShowFee=rate,graceMinutes=15,requiresVehicle=p.Bool("HasEntryCamera")};
    }
    public async Task<object> CreateBooking(int user,int spot,int? vehicle,DateTimeOffset? arrival=null,Guid? request=null,decimal? expectedRate=null,DateTimeOffset? endsAt=null,bool openEnded=false)
    {
        if(vehicle is <=0)throw new BusinessException("Некоректний ідентифікатор автомобіля.",400);
        await ExpireDueBookings();return await Transaction<object>(async db=>
        {
            await LockSpot(db,spot);await LockUser(db,user);
            if(request.HasValue&&request!=Guid.Empty)
            {
                var old=(await db.Query("SELECT * FROM dbo.Bookings WHERE UserId=@user AND RequestKey=@request",new{user,request})).FirstOrDefault();
                if(old!=null){if(old.Int("SpotId")!=spot||old["VehicleId"] as int? !=vehicle||old.Bool("IsOpenEnded")!=openEnded||(arrival.HasValue&&Math.Abs((old.Time("ScheduledAt")-arrival.Value).TotalMilliseconds)>=1)||(endsAt.HasValue&&(old["EndsAt"]==null||Math.Abs((old.Time("EndsAt")-endsAt.Value).TotalMilliseconds)>=1)))throw new BusinessException("Ідентифікатор уже використано для іншого бронювання.",400);return new{id=old.Int("Id"),reference=old.Text("Reference"),repeated=true};}
            }
            await RequireParkingAccount(db,user);await ValidateSelectedVehicle(db,user,spot,vehicle);
            if(await Outstanding(db,user)>0)throw new BusinessException("Спочатку погасіть борг у розділі «Баланс».");
            var now=DateTimeOffset.UtcNow;var at=BookingPolicy.Arrival(arrival,now);var end=IntervalBilling.End(at,endsAt,openEnded,now);var until=end??DateTimeOffset.MaxValue.AddDays(-1);var expiry=at.AddMinutes(15);
            if(await db.Scalar<int>("SELECT COUNT(*) FROM dbo.Bookings WHERE UserId=@user AND Status='Active'",new{user})>=10)throw new BusinessException("Можна мати до 10 запланованих бронювань.");
            await CheckUserWindow(db,user,0,at,until);
            if(vehicle.HasValue&&at<=now.AddSeconds(5)&&await db.Scalar<int>("SELECT COUNT(*) FROM dbo.ParkingSessions WHERE VehicleId=@vehicle AND ExitAt IS NULL AND BillingWaived=0",new{vehicle})>0)throw new BusinessException("Для цього автомобіля вже триває стоянка.");
            var p=await BookingSpace(db,spot,at,until);var rate=p.Money("HourlyRate");if(expectedRate.HasValue&&rate!=expectedRate)throw new BusinessException("Тариф змінився. Оновіть розрахунок.");
            var reference=Convert.ToHexString(RandomNumberGenerator.GetBytes(4));var key=request??Guid.NewGuid();
            var id=await db.Scalar<int>("INSERT dbo.Bookings(UserId,SpotId,VehicleId,ScheduledAt,ExpiresAt,EndsAt,IsOpenEnded,BillingVersion,Reference,TariffId,ReservedRate,NoShowFee,FinancialVersion,RequestKey) VALUES(@user,@spot,@vehicle,@at,@expiry,@end,@openEnded,2,@reference,@tariff,@rate,@rate,1,@key);SELECT CAST(SCOPE_IDENTITY() AS int)",new{user,spot,vehicle,at=at.UtcDateTime,expiry=expiry.UtcDateTime,end=end?.UtcDateTime,openEnded,reference,tariff=p.Int("TariffId"),rate,key});
            await HoldForBooking(db,user,id,BookingPolicy.Guarantee(rate));
            await Notify(db,user,"booking:"+id,openEnded?"Місце зарезервовано. Після заїзду — похвилинна оплата до фактичного виїзду.":"Інтервал заброньовано. Після погодженого завершення — похвилинна оплата ×4.");
            await Audit(db,user,"CreateBooking","Booking",id,"Погоджено інтервал, тариф та перевищення ×4; доступ через блокіратор");return new{id,reference,expiresAt=expiry,arrivalAt=at,endsAt=end,repeated=false};
        });
    }
    public Task CancelBooking(int user,int id,string reason="Скасовано користувачем")=>Transaction(async db=>
    {
        var spot=await db.Scalar<int>("SELECT SpotId FROM dbo.Bookings WHERE Id=@id AND UserId=@user",new{id,user});if(spot==0)throw new BusinessException("Бронювання не знайдено.",404);
        await LockSpot(db,spot);await LockUser(db,user,true);var b=(await db.Query("SELECT b.*,se.RawOccupied,se.StableOccupied FROM dbo.Bookings b LEFT JOIN dbo.Sensors se ON se.SpotId=b.SpotId WHERE b.Id=@id",new{id}))[0];
        if(b.Text("Status")=="Cancelled")return true;if(b.Text("Status")!="Active"||b.Time("ExpiresAt")<=DateTimeOffset.UtcNow)throw new BusinessException("Вікно прибуття вже завершилося.");
        if(b["ArrivalConfirmedAt"]!=null&&(b.Bool("RawOccupied")||b.Bool("StableOccupied")))throw new BusinessException("Заїзд уже обробляється. Для помилки доступне оскарження стоянки.");
        await db.Execute("UPDATE dbo.Bookings SET Status='Cancelled',ClosedAt=SYSUTCDATETIME(),CancelReason=@reason WHERE Id=@id;UPDATE dbo.BarrierCommands SET ValidUntil=CASE WHEN ValidUntil>DATEADD(MILLISECOND,-1,SYSUTCDATETIME()) THEN DATEADD(MILLISECOND,-1,SYSUTCDATETIME()) ELSE ValidUntil END WHERE BookingId=@id AND Status='Executed' AND ConsumedAt IS NULL;UPDATE dbo.BarrierCommands SET Status='Failed',CompletedAt=SYSUTCDATETIME(),Error=N'Бронювання скасовано' WHERE BookingId=@id AND Status='Pending'",new{id,reason});
        await ReleaseBookingHold(db,id);await Notify(db,user,"booking-cancel:"+id,"Бронювання скасовано без штрафу. Гарантійні кошти розблоковано.");await Audit(db,user,"CancelBooking","Booking",id,reason);return true;
    });
    // The legacy URL delegates to the command workflow; it cannot assert physical arrival.
    public async Task ConfirmArrival(int user,int id)=>_ = await OpenParkingBarrier(user,id,null,Guid.NewGuid());
    public async Task ExpireDueBookings()
    {
        await using var scan = await Open(); foreach (var b in await scan.Query("SELECT TOP(100) Id,SpotId,UserId FROM dbo.Bookings WHERE Status='Active' AND ExpiresAt<=SYSUTCDATETIME() ORDER BY Id")) await Transaction(async db =>
        {
            var id = b.Int("Id"); var spot = b.Int("SpotId"); var user = b.Int("UserId"); await LockSpot(db, spot); await LockUser(db, user, true);
            var rows = await db.Query("SELECT b.*,s.ZoneId,s.IsBlocked,se.RawOccupied,se.StableOccupied,se.IsEnabled,se.LastSeenAt FROM dbo.Bookings b JOIN dbo.Spots s ON s.Id=b.SpotId LEFT JOIN dbo.Sensors se ON se.SpotId=s.Id WHERE b.Id=@id AND b.Status='Active' AND b.ExpiresAt<=SYSUTCDATETIME()", new { id }); if (rows.Count == 0) return true; var r = rows[0];
            if(r.Bool("RawOccupied") && r["ArrivalConfirmedAt"]!=null && DateTimeOffset.UtcNow<r.Time("ExpiresAt").AddSeconds(10))return false;
            var interrupted = await InterruptedArrival(db,r.Time("ScheduledAt"),r.Time("ExpiresAt"));
            if(interrupted)await db.Execute("UPDATE dbo.Bookings SET ServiceIssue=1 WHERE Id=@id",new{id});
            var barrierFailed=await db.Scalar<int>("SELECT COUNT(*) FROM dbo.ParkingBarriers WHERE SpotId=@spot AND IsEnabled=1 AND State NOT IN('Fault','Unknown') AND LastSeenAt>=DATEADD(SECOND,-90,SYSUTCDATETIME())",new{spot})==0;
            var unavailable = barrierFailed || interrupted || r.Bool("ServiceIssue") || r.Bool("IsBlocked") || r["LastSeenAt"] == null || !r.Bool("IsEnabled") || r.Time("LastSeenAt") < DateTimeOffset.UtcNow.AddSeconds(-90) || r.Bool("RawOccupied") || r.Bool("StableOccupied") || await MaintenanceOverlap(db, r.Int("ZoneId"), r.Time("ScheduledAt").UtcDateTime, r.Time("ExpiresAt").UtcDateTime);
            await db.Execute("UPDATE dbo.Bookings SET Status='Expired',ClosedAt=SYSUTCDATETIME(),CancelReason=@reason WHERE Id=@id", new { id, reason = unavailable ? "Недоступність сервісу: без штрафу" : "Неявка у вікно прибуття" }); await ReleaseBookingHold(db, id);
            var fee = r.Bool("FinancialVersion") && !unavailable ? r.Money("NoShowFee") : 0;
            if (fee > 0) { var feeId = await db.Scalar<int>("INSERT dbo.BookingFees(BookingId,UserId,Amount) VALUES(@id,@user,@fee); SELECT CAST(SCOPE_IDENTITY() AS int)", new { id, user, fee }); await SettleFee(db, user, feeId); }
            await Notify(db, user, "no-show:" + id, fee > 0 ? $"За неявку нараховано {fee:0.00} ₴ — одну годину погодженого тарифу. Решту гарантійних коштів розблоковано." : "Вікно прибуття завершилося без штрафу. Кошти розблоковано.");
            await Audit(db, null, "ExpireBooking", "Booking", id, fee > 0 ? "Штраф за неявку — одна година тарифу" : "Завершено без штрафу"); return true;
        });
    }
    public Task<object> Pay(int user, int session) => Transaction<object>(async db =>
    {
        await LockUser(db, user); var rows = await db.Query("SELECT ExitAt,NeedsReview,IdentityState,BillingWaived FROM dbo.ParkingSessions WHERE Id=@session AND UserId=@user", new { session, user });
        if (rows.Count == 0) throw new BusinessException("Сесію не знайдено.", 404); if (rows[0]["ExitAt"] == null || rows[0].Bool("NeedsReview") || rows[0].Bool("BillingWaived") || rows[0].Text("IdentityState")!="Confirmed") throw new BusinessException("Оплата доступна після завершення й перевірки стоянки.");
        await SettleSession(db, user, session); var paid = await db.Query("SELECT Reference,Amount,IssuedAt FROM dbo.SessionReceipts WHERE SessionId=@session", new { session }); return paid.Count > 0 ? (object)paid[0] : new { pending = true, message = "Поповніть баланс і погасіть залишок." };
    });
}
