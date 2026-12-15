using Domain;

namespace Infrastructure;

public sealed partial class SqlStore
{
    public Task<bool> Ingest(int sensor, Guid eventId, long sequence, bool occupied, int battery, Guid? deviceSessionId=null) => Transaction(async db =>
    {
        var spot = await db.Scalar<int>("SELECT SpotId FROM dbo.Sensors WHERE Id=@sensor", new { sensor });
        if (spot == 0) throw new BusinessException("Датчик не зареєстрований.", 404);
        await LockSpot(db, spot);
        if (await db.Scalar<int>("SELECT COUNT(*) FROM dbo.SensorEvents WHERE EventId=@eventId OR (SensorId=@sensor AND Sequence=@sequence AND (DeviceSessionId=@deviceSessionId OR(DeviceSessionId IS NULL AND @deviceSessionId IS NULL)))", new { eventId, sensor, sequence, deviceSessionId }) > 0) return false;
        var state = (await db.Query("SELECT se.DeviceSessionId,se.LastSequence,se.IsEnabled,s.IsActive SpotActive,z.IsActive ZoneActive FROM dbo.Sensors se WITH(UPDLOCK,HOLDLOCK) JOIN dbo.Spots s ON s.Id=se.SpotId JOIN dbo.Zones z ON z.Id=s.ZoneId WHERE se.Id=@sensor", new { sensor }))[0];
        if(deviceSessionId.HasValue&&await db.Scalar<int>("SELECT COUNT(*) FROM dbo.DeviceSessions WHERE Id=@deviceSessionId AND SensorId=@sensor",new{deviceSessionId,sensor})==0)throw new BusinessException("Сеанс не належить цьому пристрою.",400);
        var accepted = await IsCurrentDeviceSession(db,state["DeviceSessionId"] as Guid?,deviceSessionId) && state.Bool("IsEnabled") && state.Bool("SpotActive") && state.Bool("ZoneActive") && sequence > Convert.ToInt64(state["LastSequence"]);
        await db.Execute("INSERT dbo.SensorEvents(EventId,SensorId,Sequence,Occupied,Accepted,DeviceSessionId) VALUES(@eventId,@sensor,@sequence,@occupied,@accepted,@deviceSessionId)", new { eventId, sensor, sequence, occupied, accepted, deviceSessionId });
        if (accepted) await db.Execute("""
            UPDATE dbo.Sensors SET PendingSince=CASE WHEN LastSeenAt IS NULL OR RawOccupied<>@occupied THEN SYSUTCDATETIME() ELSE PendingSince END,
            RawOccupied=@occupied,LastSeenAt=SYSUTCDATETIME(),LastSequence=@sequence,BatteryPercent=@battery WHERE Id=@sensor
            """, new { sensor, sequence, occupied, battery });
        return accepted;
    });

    public async Task<bool> ApplyStableSignals()
    {
        await using var scan = await Open();
        var changed = await scan.Query("SELECT se.Id,se.SpotId FROM dbo.Sensors se JOIN dbo.Spots s ON s.Id=se.SpotId JOIN dbo.Zones z ON z.Id=s.ZoneId WHERE s.IsActive=1 AND z.IsActive=1 AND se.IsEnabled=1 AND LastSeenAt>=DATEADD(SECOND,-90,SYSUTCDATETIME()) AND (StableOccupied IS NULL OR StableOccupied<>RawOccupied) AND PendingSince<=DATEADD(SECOND,-5,SYSUTCDATETIME())");
        foreach (var se in changed) await Transaction(async db =>
        {
            var sensor = se.Int("Id"); var spot = se.Int("SpotId"); await LockSpot(db, spot);
            if (await db.Scalar<int>("SELECT COUNT(*) FROM dbo.Spots s JOIN dbo.Zones z ON z.Id=s.ZoneId WHERE s.Id=@spot AND s.IsActive=1 AND z.IsActive=1", new { spot }) == 0) return false;
            var r = (await db.Query("SELECT RawOccupied,StableOccupied,PendingSince,LastSeenAt,IsEnabled FROM dbo.Sensors WITH(UPDLOCK,HOLDLOCK) WHERE Id=@sensor", new { sensor }))[0];
            if (!r.Bool("IsEnabled") || r.Time("LastSeenAt") < DateTimeOffset.UtcNow.AddSeconds(-90) || r.Time("PendingSince") > DateTimeOffset.UtcNow.AddSeconds(-5) ||
                (r["StableOccupied"] != null && r.Bool("StableOccupied") == r.Bool("RawOccupied"))) return false;
            await db.Execute("UPDATE dbo.Sensors SET StableOccupied=RawOccupied WHERE Id=@sensor", new { sensor });
            await Audit(db, null, "StableSignal", "Spot", spot, r.Bool("RawOccupied") ? "Датчик стабільно підтвердив присутність авто" : "Датчик стабільно підтвердив відсутність авто");
            if (r.Bool("RawOccupied")) await OpenSession(db, spot);
            else await CloseSession(db, spot);
            return true;
        });
        return changed.Count > 0;
    }

    private static async Task OpenSession(SqlSession db,int spot)
    {
        if(await db.Scalar<int>("SELECT COUNT(*) FROM dbo.ParkingSessions WHERE SpotId=@spot AND ExitAt IS NULL",new{spot})>0)return;
        var physical=(await db.Query("SELECT PendingSince FROM dbo.Sensors WHERE SpotId=@spot",new{spot})).Single().Time("PendingSince");
        var command=(await db.Query("SELECT TOP(1) c.* FROM dbo.BarrierCommands c JOIN dbo.ParkingBarriers p ON p.Id=c.BarrierId WHERE p.SpotId=@spot AND p.State='Lowered' AND c.Target='Lowered' AND c.Status='Executed' AND c.ConsumedAt IS NULL AND c.ValidUntil>=@physical AND c.CompletedAt<=@physical ORDER BY c.CompletedAt DESC",new{spot,physical=physical.UtcDateTime})).FirstOrDefault();
        Dictionary<string,object?>? booking=null,lease=null;
        if(command!=null&&command["BookingId"]!=null)
            booking=(await db.Query("SELECT * FROM dbo.Bookings WHERE Id=@id AND SpotId=@spot AND Status='Active' AND ScheduledAt<=@physical AND ExpiresAt>=@physical",new{id=command["BookingId"],spot,physical=physical.UtcDateTime})).FirstOrDefault();
        if(command!=null&&command["LeaseId"]!=null)
            lease=(await db.Query("SELECT l.* FROM dbo.Leases l JOIN dbo.LeaseReceipts r ON r.LeaseId=l.Id WHERE l.Id=@id AND l.SpotId=@spot AND l.Status='Active' AND l.StartAt<=@physical AND l.EffectiveEndAt>@physical",new{id=command["LeaseId"],spot,physical=physical.UtcDateTime})).FirstOrDefault();
        int? user=booking?["UserId"] as int? ?? lease?["UserId"] as int?;
        int? vehicle=booking?["VehicleId"] as int? ?? lease?["VehicleId"] as int?;
        if(user.HasValue)
        {
            await LockUser(db,user.Value,true);
            if(await db.Scalar<int>("SELECT COUNT(*) FROM dbo.Users WHERE Id=@user AND IsBlocked=0",new{user})!=1||await db.Scalar<int>("SELECT COUNT(*) FROM dbo.ParkingSessions WHERE ExitAt IS NULL AND(UserId=@user OR(VehicleId=@vehicle AND BillingWaived=0))",new{user,vehicle})>0
                ||await db.Scalar<int>("SELECT COUNT(*) FROM dbo.Spots WHERE Id=@spot AND IsBlocked=1",new{spot})>0)
            {booking=null;lease=null;user=null;vehicle=null;}
        }
        if(!user.HasValue)command=null;
        var tariff=booking!=null&&booking["TariffId"]!=null
            ?(await db.Query("SELECT Id,HourlyRate FROM dbo.Tariffs WHERE Id=@id",new{id=booking["TariffId"]})).Single()
            :(await db.Query("SELECT t.Id,t.HourlyRate FROM dbo.Tariffs t JOIN dbo.Spots s ON s.ZoneId=t.ZoneId WHERE s.Id=@spot AND t.ValidTo IS NULL",new{spot})).Single();
        var rate=booking?.Money("ReservedRate")??tariff.Money("HourlyRate");
        var version=booking?.Int("BillingVersion")??(lease!=null?2:0);
        DateTime? plannedEnd=booking?["EndsAt"] as DateTime? ?? lease?["EffectiveEndAt"] as DateTime?;
        var id=await db.Scalar<int>("INSERT dbo.ParkingSessions(SpotId,BookingId,LeaseId,UserId,VehicleId,TariffId,HourlyRate,IdentityState,EntryAt,PlannedEndAt,BillingVersion,AccessCommandId) VALUES(@spot,@bookingId,@leaseId,@user,@vehicle,@tariffId,@rate,@identity,@entry,@plannedEnd,@version,@command);SELECT CAST(SCOPE_IDENTITY() AS int)",new{spot,bookingId=booking?["Id"],leaseId=lease?["Id"],user,vehicle,tariffId=tariff.Int("Id"),rate,identity=user.HasValue?"Confirmed":"Unidentified",entry=physical.UtcDateTime,plannedEnd,version,command=command?["Id"]});
        if(command!=null)await db.Execute("UPDATE dbo.BarrierCommands SET ConsumedAt=SYSUTCDATETIME() WHERE Id=@id",new{id=command["Id"]});
        if(booking!=null)
        {
            await db.Execute("UPDATE dbo.WalletHolds SET SessionId=@id WHERE BookingId=@booking AND Status='Active';UPDATE dbo.Bookings SET Status='Fulfilled',ClosedAt=SYSUTCDATETIME() WHERE Id=@booking",new{id,booking=booking.Int("Id")});
            await db.Execute("UPDATE dbo.SessionDisputes SET SessionId=@id WHERE BookingId=@booking AND Status='Open' AND SessionId IS NULL;IF EXISTS(SELECT 1 FROM dbo.SessionDisputes WHERE SessionId=@id AND Status='Open') UPDATE dbo.ParkingSessions SET IdentityState='Disputed' WHERE Id=@id",new{id,booking=booking.Int("Id")});
        }
        if(lease!=null)await db.Execute("UPDATE dbo.Leases SET ArrivalConfirmedAt=NULL WHERE Id=@id",new{id=lease.Int("Id")});
        if(user==null)await db.Execute("IF NOT EXISTS(SELECT 1 FROM dbo.Incidents WHERE SpotId=@spot AND Type='UnauthorizedParking' AND ResolvedAt IS NULL) INSERT dbo.Incidents(SpotId,Type) VALUES(@spot,'UnauthorizedParking')",new{spot});
        await Audit(db,user,"SensorEntry","Session",id,user.HasValue?"Заїзд після підтвердженого відкриття індивідуального блокіратора":"Присутність без чинного дозволу; платника автоматично не призначено");
    }

    private static async Task CloseSession(SqlSession db, int spot)
    {
        var rows = await db.Query("SELECT ps.*,l.StartAt CoverageStart,l.EffectiveEndAt CoverageEnd FROM dbo.ParkingSessions ps LEFT JOIN dbo.Leases l ON l.Id=ps.LeaseId WHERE ps.SpotId=@spot AND ps.ExitAt IS NULL", new { spot });
        if (rows.Count == 0) return; var row = rows[0]; if (row["UserId"] != null) await LockUser(db, row.Int("UserId"), true); var observed=await db.Scalar<DateTime>("SELECT PendingSince FROM dbo.Sensors WHERE SpotId=@spot",new{spot});
        await CloseSessionAt(db,row,observed<row.Time("EntryAt").UtcDateTime?DateTimeOffset.UtcNow:new DateTimeOffset(observed));
    }
    private static async Task CloseSessionAt(SqlSession db, Dictionary<string, object?> row, DateTimeOffset exit)
    {
        var charge=SessionCharge(row,exit);var covered=0;
        if(row["LeaseId"]!=null)covered=LeaseRules.Charge(row.Time("EntryAt"),exit,row.Money("HourlyRate"),row.Time("CoverageStart"),row.Time("CoverageEnd")).CoveredSeconds;
        var id=row.Int("Id");
        await db.Execute("UPDATE dbo.ParkingSessions SET ExitAt=@exit,BillableMinutes=@minutes,TotalCost=@cost,CoveredSeconds=@covered,RegularMinutes=@regular,OvertimeMinutes=@late,RegularCost=@regularCost,OvertimeCost=@lateCost WHERE Id=@id",new{id,exit=exit.UtcDateTime,minutes=charge.BillableMinutes,cost=charge.TotalCost,covered,regular=charge.RegularMinutes,late=charge.OvertimeMinutes,regularCost=charge.RegularCost,lateCost=charge.OvertimeCost});
        if (row["UserId"] != null && !row.Bool("NeedsReview")) await SettleSession(db, row.Int("UserId"), id);
        await Audit(db, null, "SensorExit", "Session", id, row.Bool("NeedsReview") ? "Розрахунок очікує перевірки часу" : row.Bool("BillingWaived") ? "Стоянку завершено; нарахування знято" : row.Text("IdentityState")!="Confirmed" ? "Стоянку завершено; списання очікує підтвердження прив’язки" : "Стоянку завершено; виконано розрахунок із балансу");
    }

    public async Task DemoHeartbeat()
    {
        await using var db = await Open();
        // Heartbeats represent unchanged sensor readings; they never alter occupancy or deadlines.
        await db.Execute("UPDATE dbo.ParkingBarriers SET LastSeenAt=SYSUTCDATETIME() WHERE IsSimulated=1 AND IsEnabled=1 AND State NOT IN('Unknown','Fault')");
        await db.Execute("UPDATE se SET LastSeenAt=SYSUTCDATETIME() FROM dbo.Sensors se JOIN dbo.Spots s ON s.Id=se.SpotId JOIN dbo.Zones z ON z.Id=s.ZoneId WHERE se.IsSimulated=1 AND se.IsEnabled=1 AND se.LastSeenAt IS NOT NULL AND s.IsActive=1 AND z.IsActive=1");
    }

    public async Task DetectOffline()
    {
        await using var db = await Open();
        await db.Execute("""
            INSERT dbo.Incidents(SpotId,Type)
            SELECT se.SpotId,'SensorOffline' FROM dbo.Sensors se
            JOIN dbo.Spots s ON s.Id=se.SpotId JOIN dbo.Zones z ON z.Id=s.ZoneId
            WHERE s.IsActive=1 AND z.IsActive=1 AND (se.IsEnabled=0 OR se.LastSeenAt IS NULL OR se.LastSeenAt<DATEADD(SECOND,-90,SYSUTCDATETIME()))
            AND NOT EXISTS(SELECT 1 FROM dbo.Incidents i WHERE i.SpotId=se.SpotId AND i.Type='SensorOffline' AND i.ResolvedAt IS NULL)
            """);
    }
}
