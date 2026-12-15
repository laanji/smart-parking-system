using Domain;

namespace Infrastructure;

public sealed partial class SqlStore
{
    public async Task<object> AccessData(int? user = null)
    {
        await using var db = await Open();
        var commands = await db.Query("""
            SELECT TOP(80) c.*,p.SpotId,s.Number SpotNumber,z.Name ZoneName FROM dbo.BarrierCommands c
            JOIN dbo.ParkingBarriers p ON p.Id=c.BarrierId JOIN dbo.Spots s ON s.Id=p.SpotId JOIN dbo.Zones z ON z.Id=s.ZoneId
            WHERE (@user IS NULL OR c.UserId=@user) ORDER BY c.CreatedAt DESC
            """, new { user });
        var barriers = user.HasValue ? [] : await db.Query("SELECT p.*,s.Number SpotNumber,z.Id ZoneId,z.Name ZoneName,z.CityId FROM dbo.ParkingBarriers p JOIN dbo.Spots s ON s.Id=p.SpotId JOIN dbo.Zones z ON z.Id=s.ZoneId WHERE s.IsActive=1 AND z.IsActive=1 ORDER BY z.Id,s.Number");
        return new { commands, barriers };
    }

    public Task<object> OpenParkingBarrier(int user,int? booking,int? lease,Guid request,int? vehicle=null,string? observedPlate=null,int? observedZone=null)
        =>Transaction<object>(db=>OpenParkingBarrierCore(db,user,booking,lease,request,vehicle,observedPlate,observedZone));

    private async Task<object> OpenParkingBarrierCore(SqlSession db,int user,int? booking,int? lease,Guid request,int? vehicle=null,string? observedPlate=null,int? observedZone=null)
    {
        if (request == Guid.Empty || booking.HasValue == lease.HasValue) throw new BusinessException("Некоректна команда відкриття.", 400);
        var spot = await db.Scalar<int>(booking.HasValue ? "SELECT SpotId FROM dbo.Bookings WHERE Id=@id AND UserId=@user" : "SELECT SpotId FROM dbo.Leases WHERE Id=@id AND UserId=@user", new { id = booking ?? lease, user });
        if (spot == 0) throw new BusinessException("Замовлення не знайдено.", 404);
        await LockSpot(db, spot); await LockUser(db, user);
        var previous = (await db.Query("SELECT * FROM dbo.BarrierCommands WHERE RequestKey=@request", new { request })).FirstOrDefault();
        if (previous != null)
        {
            if (previous.Int("UserId") != user || previous["BookingId"] as int? != booking || previous["LeaseId"] as int? != lease)
                throw new BusinessException("Ідентифікатор команди вже використано.", 400);
            return new { commandId = previous["Id"], status = previous["Status"], repeated = true };
        }
        await RequireParkingAccount(db, user);
        if (await Outstanding(db, user) > 0) throw new BusinessException("Погасіть борг перед новим заїздом.");
        if (await db.Scalar<int>("SELECT COUNT(*) FROM dbo.ParkingSessions WHERE UserId=@user AND ExitAt IS NULL", new { user }) > 0)
            throw new BusinessException("Спочатку завершіть поточну стоянку.");
        if(lease.HasValue&&await db.Scalar<int>("SELECT COUNT(*) FROM dbo.Bookings WHERE UserId=@user AND Status='Active' AND ScheduledAt<=SYSUTCDATETIME() AND ExpiresAt>SYSUTCDATETIME()",new{user})>0)throw new BusinessException("Спочатку скасуйте поточну коротку бронь або завершіть її стоянку.");
        var now = DateTimeOffset.UtcNow;
        var order = (await db.Query(booking.HasValue ? "SELECT * FROM dbo.Bookings WHERE Id=@id AND UserId=@user AND Status='Active' AND ScheduledAt<=SYSUTCDATETIME() AND ExpiresAt>SYSUTCDATETIME()" : "SELECT * FROM dbo.Leases WHERE Id=@id AND UserId=@user AND Status='Active' AND StartAt<=SYSUTCDATETIME() AND EffectiveEndAt>SYSUTCDATETIME()", new { id = booking ?? lease, user })).FirstOrDefault()
            ?? throw new BusinessException("Відкриття доступне лише в чинне вікно прибуття або строк абонемента.");
        var selected = lease.HasValue
            ? vehicle ?? await db.Scalar<int?>("SELECT DefaultVehicleId FROM dbo.Users WHERE Id=@user",new{user}) ?? order["VehicleId"] as int?
            : order["VehicleId"] as int?;
        await ValidateSelectedVehicle(db, user, spot, selected);
        if(observedPlate!=null && await db.Scalar<int>("SELECT COUNT(*) FROM dbo.Spots s JOIN dbo.Zones z ON z.Id=s.ZoneId JOIN dbo.Vehicles v ON v.Id=@selected WHERE s.Id=@spot AND z.Id=@observedZone AND z.HasEntryCamera=1 AND v.Plate=@plate",new{spot,selected,observedZone,plate=VehicleRules.Plate(observedPlate)})!=1)
            throw new BusinessException("Номер камери не відповідає автомобілю обраного замовлення на цій парковці.");
        if (selected.HasValue && await db.Scalar<int>("SELECT COUNT(*) FROM dbo.ParkingSessions WHERE VehicleId=@selected AND ExitAt IS NULL AND BillingWaived=0", new { selected }) > 0)
            throw new BusinessException("Для вибраного автомобіля вже триває стоянка.");
        var place = (await db.Query("SELECT * FROM dbo.vw_SpotAvailability WHERE Id=@spot", new { spot })).Single();
        if (place.Text("Status") != (booking.HasValue ? "Reserved" : "Leased") || place.Bool("RawOccupied") || place.Bool("StableOccupied"))
            throw new BusinessException("Місце недоступне. Перегляньте пропозиції заміни або скасуйте без штрафу.");
        var barrier = (await db.Query("SELECT * FROM dbo.ParkingBarriers WHERE SpotId=@spot", new { spot })).Single();
        if (!barrier.Bool("IsEnabled") || barrier.Text("State") != "Raised" || barrier["LastSeenAt"] == null || barrier.Time("LastSeenAt") < now.AddSeconds(-90))
            throw new BusinessException("Блокіратор не готовий. Дочекайтеся закриття або зверніться до оператора.");
        if (await db.Scalar<int>("SELECT COUNT(*) FROM dbo.BarrierCommands c JOIN dbo.ParkingBarriers p ON p.Id=c.BarrierId WHERE c.UserId=@user AND c.Target='Lowered' AND (c.Status='Pending' OR(c.Status='Executed' AND c.ValidUntil>SYSUTCDATETIME() AND c.ConsumedAt IS NULL))", new { user }) > 0)
            throw new BusinessException("Попередня команда доступу ще чинна. Дочекайтеся заїзду або завершення дозволу.");
        if (lease.HasValue) await db.Execute("UPDATE dbo.Leases SET VehicleId=@selected WHERE Id=@lease", new { selected, lease });
        var id = Guid.NewGuid();
        await db.Execute("INSERT dbo.BarrierCommands(Id,BarrierId,UserId,BookingId,LeaseId,RequestKey,Target,ExpiresAt) VALUES(@id,@barrier,@user,@booking,@lease,@request,'Lowered',DATEADD(SECOND,30,SYSUTCDATETIME()))", new { id, barrier = barrier.Int("Id"), user, booking, lease, request });
        await Audit(db, user, "RequestBarrierOpen", "Barrier", barrier.Int("Id"), "Команду поставлено в чергу; заїзд очікує підтвердження контролера");
        return new { commandId = id, status = "Pending", repeated = false };
    }

    private static async Task<bool> FreshEmptySpot(SqlSession db, int spot) => await db.Scalar<int>("SELECT COUNT(*) FROM dbo.Sensors WHERE SpotId=@spot AND IsEnabled=1 AND LastSeenAt>=DATEADD(SECOND,-90,SYSUTCDATETIME()) AND RawOccupied=0 AND StableOccupied=0", new { spot }) == 1;

    public Task<bool> BarrierTelemetry(int barrier,Guid eventId,long sequence,Guid? command,string state,Guid? deviceSessionId=null)=>Transaction(async db=>
    {
        if(eventId==Guid.Empty||sequence<=0||state is not("Raised" or "Lowered" or "Unknown" or "Fault"))throw new BusinessException("Некоректна подія блокіратора.",400);
        var spot=await db.Scalar<int>("SELECT SpotId FROM dbo.ParkingBarriers WHERE Id=@barrier",new{barrier});
        if(spot==0)throw new BusinessException("Блокіратор не зареєстрований.",404);
        await LockSpot(db,spot);
        if(await db.Scalar<int>("SELECT COUNT(*) FROM dbo.BarrierEvents WHERE EventId=@eventId OR(BarrierId=@barrier AND Sequence=@sequence AND(DeviceSessionId=@deviceSessionId OR(DeviceSessionId IS NULL AND @deviceSessionId IS NULL)))",new{eventId,barrier,sequence,deviceSessionId})>0)return false;
        var p=(await db.Query("SELECT * FROM dbo.ParkingBarriers WHERE Id=@barrier",new{barrier})).Single();
        if(deviceSessionId.HasValue&&await db.Scalar<int>("SELECT COUNT(*) FROM dbo.DeviceSessions WHERE Id=@deviceSessionId AND BarrierId=@barrier",new{deviceSessionId,barrier})==0)throw new BusinessException("Сеанс не належить цьому пристрою.",400);
        var accepted=await IsCurrentDeviceSession(db,p["DeviceSessionId"] as Guid?,deviceSessionId)&&p.Bool("IsEnabled")&&sequence>Convert.ToInt64(p["LastSequence"]);
        var c=command.HasValue?(await db.Query("SELECT * FROM dbo.BarrierCommands WHERE Id=@command AND BarrierId=@barrier",new{command,barrier})).FirstOrDefault():null;
        if(command.HasValue&&c==null)throw new BusinessException("Команда не належить цьому пристрою.",400);
        var executable=accepted&&c!=null&&c.Text("Status")=="Pending"&&c.Time("ExpiresAt")>DateTimeOffset.UtcNow&&c.Text("Target")==state;
        var unsafeRaise=accepted&&state=="Raised"&&!await FreshEmptySpot(db,spot);
        accepted &= !unsafeRaise;
        var grant=executable&&!unsafeRaise;
        if(state=="Lowered"&&grant&&c is not null)
        {
            grant=await FreshEmptySpot(db,spot);
            await LockUser(db,c!.Int("UserId"),true);
            grant &= await db.Scalar<int>(c["BookingId"]!=null?
                "SELECT COUNT(*) FROM dbo.Bookings WHERE Id=@id AND UserId=@user AND Status='Active' AND ScheduledAt<=SYSUTCDATETIME() AND ExpiresAt>SYSUTCDATETIME()":
                "SELECT COUNT(*) FROM dbo.Leases WHERE Id=@id AND UserId=@user AND Status='Active' AND StartAt<=SYSUTCDATETIME() AND EffectiveEndAt>SYSUTCDATETIME()",
                new{id=c["BookingId"]??c["LeaseId"],user=c.Int("UserId")})==1;
            grant &= await db.Scalar<int>("SELECT COUNT(*) FROM dbo.Users u JOIN dbo.PaymentMethods m ON m.UserId=u.Id AND m.Status='Verified' WHERE u.Id=@user AND u.IsBlocked=0 AND u.EmailVerifiedAt IS NOT NULL",new{user=c.Int("UserId")})==1;
            grant &= await db.Scalar<int>("SELECT COUNT(*) FROM dbo.Spots s JOIN dbo.Zones z ON z.Id=s.ZoneId WHERE s.Id=@spot AND s.IsActive=1 AND z.IsActive=1 AND s.IsBlocked=0",new{spot})==1;
            grant &= !await MaintenanceOverlap(db,await db.Scalar<int>("SELECT ZoneId FROM dbo.Spots WHERE Id=@spot",new{spot}),DateTime.UtcNow,DateTime.UtcNow.AddSeconds(1));
        }
        await db.Execute("INSERT dbo.BarrierEvents(EventId,BarrierId,Sequence,CommandId,State,Accepted,DeviceSessionId) VALUES(@eventId,@barrier,@sequence,@command,@state,@accepted,@deviceSessionId)",new{eventId,barrier,sequence,command,state,accepted,deviceSessionId});
        if(unsafeRaise)
        {
            await db.Execute("UPDATE dbo.ParkingBarriers SET State='Fault',LastSeenAt=SYSUTCDATETIME(),LastSequence=@sequence WHERE Id=@barrier",new{sequence,barrier});
            await NotifyStaff(db,"unsafe-barrier:"+eventId,"Контролер блокіратора №"+barrier+" повідомив підняття без підтвердження відсутності автомобіля. Пристрій потребує перевірки.");
        }
        else if(accepted)
        {
            // A late or cancelled ACK is still a physical fact. It does not renew authorisation.
            await db.Execute("UPDATE dbo.ParkingBarriers SET State=@state,LastSeenAt=SYSUTCDATETIME(),LastSequence=@sequence WHERE Id=@barrier",new{state,sequence,barrier});
        }
        if(c!=null&&c.Text("Status")=="Pending"&&(accepted||unsafeRaise))
        {
            if(grant)
            {
                DateTime? validUntil=state=="Lowered"?DateTime.UtcNow.AddMinutes(3):null;
                if(c["BookingId"]!=null)
                {
                    var expiry=await db.Scalar<DateTime>("SELECT ExpiresAt FROM dbo.Bookings WHERE Id=@id",new{id=c["BookingId"]});
                    if(validUntil>expiry)validUntil=expiry;
                    await db.Execute("UPDATE dbo.Bookings SET ArrivalConfirmedAt=SYSUTCDATETIME() WHERE Id=@id",new{id=c["BookingId"]});
                }
                if(c["LeaseId"]!=null)await db.Execute("UPDATE dbo.Leases SET ArrivalConfirmedAt=SYSUTCDATETIME() WHERE Id=@id",new{id=c["LeaseId"]});
                await db.Execute("UPDATE dbo.BarrierCommands SET Status='Executed',CompletedAt=SYSUTCDATETIME(),ValidUntil=@validUntil WHERE Id=@command",new{command,validUntil});
            }
            else await db.Execute("UPDATE dbo.BarrierCommands SET Status='Failed',CompletedAt=SYSUTCDATETIME(),Error=N'Відповідь не надала чинного безпечного доступу' WHERE Id=@command;UPDATE dbo.Bookings SET ServiceIssue=1 WHERE Id=@booking AND Status='Active'",new{command,booking=c["BookingId"]});
        }
        if(unsafeRaise||(accepted&&state is "Fault" or "Unknown"))await RevokeUnusedAccess(db,barrier,spot,"Обладнання втратило готовність після відкриття");
        if(accepted||unsafeRaise)await Audit(db,c?["UserId"] as int?,"BarrierConfirmed","Barrier",barrier,unsafeRaise?"Небезпечне повідомлення: пристрій позначено несправним":grant?"Підтверджено чинну команду: "+state:"Фізичний стан без нового дозволу: "+state);
        return accepted;
    });

    public async Task<bool> ProcessBarrierCommands(bool simulate)
    {
        var changed = false;
        await using var scan = await Open();
        var invalidGrants=await scan.Query("""
            SELECT c.Id,c.BarrierId,p.SpotId FROM dbo.BarrierCommands c
            JOIN dbo.ParkingBarriers p ON p.Id=c.BarrierId JOIN dbo.Spots s ON s.Id=p.SpotId JOIN dbo.Zones z ON z.Id=s.ZoneId
            WHERE c.Status='Executed' AND c.Target='Lowered' AND c.ConsumedAt IS NULL AND c.ValidUntil>SYSUTCDATETIME()
            AND(p.State IN('Fault','Unknown') OR p.IsEnabled=0 OR p.LastSeenAt IS NULL OR p.LastSeenAt<DATEADD(SECOND,-90,SYSUTCDATETIME()) OR s.IsBlocked=1 OR s.IsActive=0 OR z.IsActive=0
            OR NOT EXISTS(SELECT 1 FROM dbo.Users u WHERE u.Id=c.UserId AND u.IsBlocked=0)
            OR(c.BookingId IS NOT NULL AND NOT EXISTS(SELECT 1 FROM dbo.Bookings b WHERE b.Id=c.BookingId AND b.Status='Active' AND b.ExpiresAt>SYSUTCDATETIME()))
            OR(c.LeaseId IS NOT NULL AND NOT EXISTS(SELECT 1 FROM dbo.Leases l WHERE l.Id=c.LeaseId AND l.Status='Active' AND l.EffectiveEndAt>SYSUTCDATETIME()))
            OR EXISTS(SELECT 1 FROM dbo.MaintenanceWindows m WHERE m.ZoneId=z.Id AND m.CancelledAt IS NULL AND m.StartsAt<=SYSUTCDATETIME() AND m.EndsAt>SYSUTCDATETIME()));
            """);
        foreach(var grant in invalidGrants)changed|=await Transaction(async db=>
        {
            await LockSpot(db,grant.Int("SpotId"));
            var revoked=await db.Execute("""
                UPDATE c SET ValidUntil=CASE WHEN ValidUntil>DATEADD(MILLISECOND,-1,SYSUTCDATETIME()) THEN DATEADD(MILLISECOND,-1,SYSUTCDATETIME()) ELSE ValidUntil END FROM dbo.BarrierCommands c
                JOIN dbo.ParkingBarriers p ON p.Id=c.BarrierId JOIN dbo.Spots s ON s.Id=p.SpotId JOIN dbo.Zones z ON z.Id=s.ZoneId
                WHERE c.Id=@id AND c.Status='Executed' AND c.Target='Lowered' AND c.ConsumedAt IS NULL AND c.ValidUntil>SYSUTCDATETIME()
                AND(p.State IN('Fault','Unknown') OR p.IsEnabled=0 OR p.LastSeenAt IS NULL OR p.LastSeenAt<DATEADD(SECOND,-90,SYSUTCDATETIME()) OR s.IsBlocked=1 OR s.IsActive=0 OR z.IsActive=0
                OR NOT EXISTS(SELECT 1 FROM dbo.Users u WHERE u.Id=c.UserId AND u.IsBlocked=0)
                OR(c.BookingId IS NOT NULL AND NOT EXISTS(SELECT 1 FROM dbo.Bookings b WHERE b.Id=c.BookingId AND b.Status='Active' AND b.ExpiresAt>SYSUTCDATETIME()))
                OR(c.LeaseId IS NOT NULL AND NOT EXISTS(SELECT 1 FROM dbo.Leases l WHERE l.Id=c.LeaseId AND l.Status='Active' AND l.EffectiveEndAt>SYSUTCDATETIME()))
                OR EXISTS(SELECT 1 FROM dbo.MaintenanceWindows m WHERE m.ZoneId=z.Id AND m.CancelledAt IS NULL AND m.StartsAt<=SYSUTCDATETIME() AND m.EndsAt>SYSUTCDATETIME()))
                """,new{id=grant["Id"]})>0;
            if(revoked)
            {
                await db.Execute("UPDATE b SET ServiceIssue=1 FROM dbo.Bookings b JOIN dbo.BarrierCommands c ON c.BookingId=b.Id WHERE c.Id=@id AND b.Status='Active'",new{id=grant["Id"]});
                await RecoverEmptyAccess(db,grant.Int("BarrierId"),grant.Int("SpotId"),"Обладнання або доступ стали недоступні; дозвіл відкликано");
            }
            return revoked;
        });
        var pending = await scan.Query("SELECT c.*,p.IsSimulated,p.IsEnabled,p.State,p.LastSequence,p.SpotId,p.DeviceSessionId FROM dbo.BarrierCommands c JOIN dbo.ParkingBarriers p ON p.Id=c.BarrierId WHERE c.Status='Pending'");
        foreach (var c in pending)
        {
            if (c.Time("ExpiresAt") <= DateTimeOffset.UtcNow || !c.Bool("IsEnabled") || c.Text("State") == "Fault")
            {
                await Transaction(async db =>
                {
                    await LockSpot(db, c.Int("SpotId"));
                    await db.Execute("UPDATE c SET Status='TimedOut',CompletedAt=SYSUTCDATETIME(),Error=N'Немає підтвердження пристрою; доступ не надано' FROM dbo.BarrierCommands c JOIN dbo.ParkingBarriers p ON p.Id=c.BarrierId WHERE c.Id=@id AND c.Status='Pending' AND(c.ExpiresAt<=SYSUTCDATETIME() OR p.IsEnabled=0 OR p.State IN('Fault','Unknown'));IF @@ROWCOUNT>0 UPDATE dbo.Bookings SET ServiceIssue=1 WHERE Id=@booking AND Status='Active'", new { id = c["Id"], booking = c["BookingId"] });
                    return true;
                });
                changed = true;
                continue;
            }
            if (simulate && c.Bool("IsSimulated") && c.Time("CreatedAt") < DateTimeOffset.UtcNow.AddSeconds(-1))
                changed |= await BarrierTelemetry(c.Int("BarrierId"), Guid.NewGuid(), c["DeviceSessionId"]!=null?Convert.ToInt64(c["LastSequence"])+1:Math.Max(DateTime.UtcNow.Ticks, Convert.ToInt64(c["LastSequence"]) + 1), (Guid)c["Id"]!, c.Text("Target"),c["DeviceSessionId"] as Guid?);
        }
        foreach(var p in await scan.Query("SELECT p.Id,p.SpotId FROM dbo.ParkingBarriers p WHERE(p.State IN('Fault','Unknown') OR p.IsEnabled=0) AND(EXISTS(SELECT 1 FROM dbo.Bookings b WHERE b.SpotId=p.SpotId AND b.Status='Active' AND b.ArrivalConfirmedAt IS NOT NULL) OR EXISTS(SELECT 1 FROM dbo.Leases l WHERE l.SpotId=p.SpotId AND l.ArrivalConfirmedAt IS NOT NULL))"))
            await Transaction(async db=>{await LockSpot(db,p.Int("SpotId"));await RecoverEmptyAccess(db,p.Int("Id"),p.Int("SpotId"),"Обладнання недоступне; старий дозвіл закрито");return true;});
        var closable = await scan.Query("""
            SELECT p.Id,p.SpotId FROM dbo.ParkingBarriers p JOIN dbo.Sensors se ON se.SpotId=p.SpotId
            WHERE p.IsEnabled=1 AND p.State='Lowered' AND se.IsEnabled=1 AND se.RawOccupied=0 AND se.StableOccupied=0
            AND se.LastSeenAt>=DATEADD(SECOND,-90,SYSUTCDATETIME())
            AND NOT EXISTS(SELECT 1 FROM dbo.ParkingSessions ps WHERE ps.SpotId=p.SpotId AND ps.ExitAt IS NULL)
            AND NOT EXISTS(SELECT 1 FROM dbo.BarrierCommands c WHERE c.BarrierId=p.Id AND(c.Status='Pending' OR(c.Status='Executed' AND c.Target='Lowered' AND c.ValidUntil>SYSUTCDATETIME() AND c.ConsumedAt IS NULL)))
            """);
        foreach (var p in closable) changed |= await Transaction(async db =>
        {
            var spot = p.Int("SpotId"); var barrier = p.Int("Id"); await LockSpot(db, spot);
            if (!await FreshEmptySpot(db, spot) || await db.Scalar<int>("SELECT COUNT(*) FROM dbo.BarrierCommands WHERE BarrierId=@barrier AND(Status='Pending' OR(Status='Executed' AND Target='Lowered' AND ValidUntil>SYSUTCDATETIME() AND ConsumedAt IS NULL))", new { barrier }) > 0) return false;
            await db.Execute("INSERT dbo.BarrierCommands(Id,BarrierId,RequestKey,Target,ExpiresAt) VALUES(NEWID(),@barrier,NEWID(),'Raised',DATEADD(SECOND,30,SYSUTCDATETIME()))", new { barrier }); return true;
        });
        // The same spot lock and order as cancellation/entry: never update bookings while
        // acquiring spot locks through a broad UPDATE join in the opposite direction.
        var reset=await scan.Query("""
            SELECT p.Id,p.SpotId FROM dbo.ParkingBarriers p WHERE p.State='Raised'
            AND(EXISTS(SELECT 1 FROM dbo.Bookings b WHERE b.SpotId=p.SpotId AND b.Status='Active' AND b.ArrivalConfirmedAt IS NOT NULL)
              OR EXISTS(SELECT 1 FROM dbo.Leases l WHERE l.SpotId=p.SpotId AND l.ArrivalConfirmedAt IS NOT NULL))
            """);
        foreach(var p in reset)changed|=await Transaction(async db=>
        {
            var spot=p.Int("SpotId");var barrier=p.Int("Id");await LockSpot(db,spot);
            if(!await FreshEmptySpot(db,spot)||await db.Scalar<int>("SELECT COUNT(*) FROM dbo.ParkingBarriers WHERE Id=@barrier AND State='Raised'",new{barrier})!=1
              ||await db.Scalar<int>("SELECT COUNT(*) FROM dbo.ParkingSessions WHERE SpotId=@spot AND ExitAt IS NULL",new{spot})>0
              ||await db.Scalar<int>("SELECT COUNT(*) FROM dbo.BarrierCommands WHERE BarrierId=@barrier AND(Status='Pending' OR(Status='Executed' AND ConsumedAt IS NULL AND ValidUntil>SYSUTCDATETIME()))",new{barrier})>0)return false;
            return await db.Execute("UPDATE dbo.Bookings SET ArrivalConfirmedAt=NULL WHERE SpotId=@spot AND Status='Active' AND ArrivalConfirmedAt IS NOT NULL;UPDATE dbo.Leases SET ArrivalConfirmedAt=NULL WHERE SpotId=@spot AND ArrivalConfirmedAt IS NOT NULL",new{spot})>0;
        });
        return changed;
    }

    public Task ServiceBarrier(int actor, int barrier, string state, string reason) => Transaction(async db =>
    {
        reason=(reason??"").Trim();
        if (state is not ("Raised" or "Fault" or "Unknown") || reason.Length is < 5 or > 300) throw new BusinessException("Вкажіть стан і причину (5–300 символів).", 400);
        var spot = await db.Scalar<int>("SELECT SpotId FROM dbo.ParkingBarriers WHERE Id=@barrier AND IsSimulated=1", new { barrier });
        if (spot == 0) throw new BusinessException("Стан можна емулювати лише для демонстраційного пристрою.", 404);
        await LockSpot(db, spot);
        if (state == "Raised" && !await FreshEmptySpot(db, spot)) throw new BusinessException("Піднімати блокіратор можна лише за свіжого підтвердження відсутності авто.");
        await db.Execute("UPDATE dbo.ParkingBarriers SET State=@state,LastSeenAt=SYSUTCDATETIME() WHERE Id=@barrier;UPDATE dbo.BarrierCommands SET ValidUntil=CASE WHEN ValidUntil>DATEADD(MILLISECOND,-1,SYSUTCDATETIME()) THEN DATEADD(MILLISECOND,-1,SYSUTCDATETIME()) ELSE ValidUntil END WHERE BarrierId=@barrier AND Status='Executed' AND ConsumedAt IS NULL;UPDATE dbo.BarrierCommands SET Status='Failed',CompletedAt=SYSUTCDATETIME(),Error=@reason WHERE BarrierId=@barrier AND Status='Pending';UPDATE dbo.Bookings SET ServiceIssue=1 WHERE SpotId=@spot AND Status='Active'", new { state, barrier, reason, spot });
        await RecoverEmptyAccess(db,barrier,spot,"Обладнання передано на обслуговування");
        await Audit(db, actor, "ServiceBarrier", "Barrier", barrier, state + ": " + reason); return true;
    });
}
