using Domain;
namespace Infrastructure;

public sealed partial class SqlStore
{
    public Task<Guid> BeginServiceRun()=>Transaction(async db=>
    {
        var id=Guid.NewGuid();var now=DateTime.UtcNow;
        var previous=await db.Query("SELECT TOP(1) LastHeartbeatAt,StoppedAt FROM dbo.ServiceRuns WITH(UPDLOCK,HOLDLOCK) ORDER BY StartedAt DESC");
        DateTime? gap=previous.Count==0?await db.Scalar<DateTime?>("SELECT MIN(ScheduledAt) FROM dbo.Bookings WHERE Status='Active' AND ScheduledAt<SYSUTCDATETIME()"):(DateTime?)(previous[0]["StoppedAt"]??previous[0]["LastHeartbeatAt"]);
        await db.Execute("INSERT dbo.ServiceRuns(Id,StartedAt,LastHeartbeatAt) VALUES(@id,@now,@now)",new{id,now});
        if(gap.HasValue&&gap<now)await RecordInterruption(db,id,gap.Value,now,"Сервіс не працював або попередня робота завершилась без підтвердження безперервності");
        await Audit(db,null,"ServiceStarted","ServiceRun",null,"Запуск сервісу; перетини простоїв із бронюваннями перевірено");return id;
    });
    public Task ServiceHeartbeat(Guid id)=>Transaction(async db=>
    {
        var previous=await db.Scalar<DateTime>("SELECT LastHeartbeatAt FROM dbo.ServiceRuns WITH(UPDLOCK,HOLDLOCK) WHERE Id=@id AND StoppedAt IS NULL",new{id});
        if(previous==default)return false;var now=DateTime.UtcNow;
        if(now-previous>TimeSpan.FromSeconds(15))await RecordInterruption(db,id,previous,now,"Перерва підтверджених тактів сервісу понад 15 секунд");
        if(now-previous>=TimeSpan.FromSeconds(4))await db.Execute("UPDATE dbo.ServiceRuns SET LastHeartbeatAt=@now WHERE Id=@id",new{id,now});return true;
    });
    public Task EndServiceRun(Guid id)=>Transaction(async db=>
    {
        await db.Execute("UPDATE dbo.ServiceRuns SET StoppedAt=SYSUTCDATETIME(),LastHeartbeatAt=SYSUTCDATETIME() WHERE Id=@id AND StoppedAt IS NULL",new{id});
        await Audit(db,null,"ServiceStopped","ServiceRun",null,"Сервіс зупинено; наступний запуск врахує період недоступності");return true;
    });
    private static async Task RecordInterruption(SqlSession db,Guid run,DateTime start,DateTime end,string reason)
    {
        await db.Execute("INSERT dbo.ServiceInterruptions(StartedAt,EndedAt,DetectedBy,Reason) VALUES(@start,@end,@run,@reason); UPDATE dbo.Bookings SET ServiceIssue=1 WHERE Status='Active' AND ScheduledAt<@end AND ExpiresAt>@start",new{run,start,end,reason});
    }
    private static Task<bool> InterruptedArrival(SqlSession db,DateTimeOffset start,DateTimeOffset end)=>db.Scalar<bool>("""
        SELECT CONVERT(bit,CASE WHEN EXISTS(SELECT 1 FROM dbo.ServiceInterruptions WHERE StartedAt<@end AND EndedAt>@start)
        OR EXISTS(SELECT 1 FROM (SELECT TOP(1) LastHeartbeatAt,StoppedAt FROM dbo.ServiceRuns ORDER BY StartedAt DESC) r
          WHERE COALESCE(r.StoppedAt,r.LastHeartbeatAt)<@end AND (r.StoppedAt IS NOT NULL OR r.LastHeartbeatAt<DATEADD(SECOND,-15,SYSUTCDATETIME()))) THEN 1 ELSE 0 END)
        """,new{start=start.UtcDateTime,end=end.UtcDateTime});
    public async Task CheckUpcomingBookings()
    {
        await using var scan=await Open();
        var upcoming=await scan.Query("SELECT Id,SpotId,UserId FROM dbo.Bookings b WHERE Status='Active' AND ScheduledAt>SYSUTCDATETIME() AND ScheduledAt<=DATEADD(MINUTE,15,SYSUTCDATETIME()) AND NOT EXISTS(SELECT 1 FROM dbo.BookingAvailabilityChecks c WHERE c.BookingId=b.Id AND c.ScheduledAt=b.ScheduledAt)");
        foreach(var row in upcoming)await Transaction(async db=>
        {
            var id=row.Int("Id");var user=row.Int("UserId");await LockSpot(db,row.Int("SpotId"));await LockUser(db,user,true);
            var rows=await db.Query("SELECT b.*,s.ZoneId,s.IsBlocked,se.IsEnabled,se.LastSeenAt,se.RawOccupied,se.StableOccupied,z.IsActive ZoneActive FROM dbo.Bookings b JOIN dbo.Spots s ON s.Id=b.SpotId JOIN dbo.Zones z ON z.Id=s.ZoneId LEFT JOIN dbo.Sensors se ON se.SpotId=s.Id WHERE b.Id=@id AND b.Status='Active' AND b.ScheduledAt>SYSUTCDATETIME()",new{id});
            if(rows.Count==0)return false;var b=rows[0];
            if(await db.Scalar<int>("SELECT COUNT(*) FROM dbo.BookingAvailabilityChecks WHERE BookingId=@id AND ScheduledAt=@at",new{id,at=b.Time("ScheduledAt").UtcDateTime})>0)return false;
            var unavailable=b.Bool("IsBlocked")||!b.Bool("ZoneActive")||!b.Bool("IsEnabled")||b["LastSeenAt"]==null||b.Time("LastSeenAt")<DateTimeOffset.UtcNow.AddSeconds(-90)||await MaintenanceOverlap(db,b.Int("ZoneId"),b.Time("ScheduledAt").UtcDateTime,b.Time("ExpiresAt").UtcDateTime);
            var occupied=b.Bool("RawOccupied")||b.Bool("StableOccupied");var result=unavailable?"Unavailable":occupied?"Risk":"Available";
            var reason=unavailable?"Місце або датчик зараз недоступні. Оберіть заміну через підтримку або скасуйте без штрафу.":occupied?"Місце ще зайняте попереднім авто. Вчасний виїзд не гарантований; перевірте стан перед поїздкою або зверніться для заміни.":"Місце зараз доступне. Стан буде повторно перевірено під час прибуття.";
            var check=await db.Scalar<int>("INSERT dbo.BookingAvailabilityChecks(BookingId,ScheduledAt,Result,Reason) VALUES(@id,@at,@result,@reason);SELECT CAST(SCOPE_IDENTITY() AS int)",new{id,at=b.Time("ScheduledAt").UtcDateTime,result,reason});
            if(unavailable)await db.Execute("UPDATE dbo.Bookings SET ServiceIssue=1 WHERE Id=@id",new{id});
            await Notify(db,user,"precheck:"+check,reason,"#trips");
            if(result!="Available")await NotifyStaff(db,"precheck:"+check,"До прибуття за бронню "+b.Text("Reference")+" лишилось до 15 хвилин. "+reason);
            await Audit(db,null,"BookingPrecheck","Booking",id,"Перевірка перед прибуттям: "+result);return true;
        });
    }
    private static async Task NotifyStaff(SqlSession db,string key,string message)
    {
        foreach(var staff in await db.Query("SELECT DISTINCT u.Id FROM dbo.Users u JOIN dbo.UserRoles r ON r.UserId=u.Id WHERE r.RoleCode IN('Operator','Administrator') AND u.IsBlocked=0 ORDER BY u.Id"))
            await Notify(db,staff.Int("Id"),key,message,"#service");
    }
}
