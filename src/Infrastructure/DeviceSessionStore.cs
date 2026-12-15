using Domain;

namespace Infrastructure;

public sealed partial class SqlStore
{
    public async Task<object> DeviceStatus(int? sensor,int? barrier)
    {
        if(sensor.HasValue==barrier.HasValue)throw new BusinessException("Оберіть один пристрій.",400);
        await using var db=await Open();
        return (await db.Query(sensor.HasValue?
            "SELECT Id,DeviceSessionId,LastSequence,IsEnabled FROM dbo.Sensors WHERE Id=@id":
            "SELECT Id,DeviceSessionId,LastSequence,IsEnabled,State FROM dbo.ParkingBarriers WHERE Id=@id",new{id=sensor??barrier})).FirstOrDefault()
            ??throw new BusinessException("Пристрій не знайдено.",404);
    }

    public Task<object> StartDeviceSession(int? sensor,int? barrier,Guid request)=>Transaction<object>(async db=>
    {
        if(sensor.HasValue==barrier.HasValue||request==Guid.Empty)throw new BusinessException("Оберіть один пристрій та ідентифікатор запуску.",400);
        var spot=await db.Scalar<int>(sensor.HasValue?"SELECT SpotId FROM dbo.Sensors WHERE Id=@id":"SELECT SpotId FROM dbo.ParkingBarriers WHERE Id=@id",new{id=sensor??barrier});
        if(spot==0)throw new BusinessException("Пристрій не знайдено.",404);
        await LockSpot(db,spot);
        var previous=(await db.Query("SELECT * FROM dbo.DeviceSessions WHERE Id=@request",new{request})).FirstOrDefault();
        if(previous!=null)
        {
            if(previous["SensorId"] as int? !=sensor||previous["BarrierId"] as int? !=barrier)throw new BusinessException("Ідентифікатор запуску вже належить іншому пристрою.",400);
            return new{deviceSessionId=request,active=previous["ClosedAt"]==null,repeated=true};
        }
        if(await db.Scalar<int>(sensor.HasValue?"SELECT COUNT(*) FROM dbo.Sensors WHERE Id=@id AND IsEnabled=1":"SELECT COUNT(*) FROM dbo.ParkingBarriers WHERE Id=@id AND IsEnabled=1",new{id=sensor??barrier})!=1)
            throw new BusinessException("Пристрій вимкнено оператором.");
        await db.Execute("UPDATE dbo.DeviceSessions SET ClosedAt=SYSUTCDATETIME() WHERE ClosedAt IS NULL AND((@sensor IS NOT NULL AND SensorId=@sensor) OR(@barrier IS NOT NULL AND BarrierId=@barrier));INSERT dbo.DeviceSessions(Id,SensorId,BarrierId) VALUES(@request,@sensor,@barrier)",new{sensor,barrier,request});
        if(sensor.HasValue)
        {
            await db.Execute("UPDATE dbo.Sensors SET DeviceSessionId=@request,LastSequence=0,LastSeenAt=NULL,StableOccupied=NULL,PendingSince=SYSUTCDATETIME() WHERE Id=@sensor;UPDATE dbo.ParkingSessions SET NeedsReview=1,ReviewReason=N'Датчик перезапустився; потрібна перевірка безперервності' WHERE SpotId=@spot AND ExitAt IS NULL",new{request,sensor,spot});
            var p=await db.Scalar<int>("SELECT Id FROM dbo.ParkingBarriers WHERE SpotId=@spot",new{spot});
            await RevokeUnusedAccess(db,p,spot,"Датчик перезапустився; попередній дозвіл відкликано");
        }
        else
        {
            await db.Execute("UPDATE dbo.ParkingBarriers SET DeviceSessionId=@request,LastSequence=0,LastSeenAt=NULL,State='Unknown' WHERE Id=@barrier",new{request,barrier});
            await RevokeUnusedAccess(db,barrier!.Value,spot,"Контролер перезапустився; попередній дозвіл відкликано");
        }
        await Audit(db,null,"DeviceRestart",sensor.HasValue?"Sensor":"Barrier",sensor??barrier,"Новий сеанс пристрою: "+request);
        return new{deviceSessionId=request,active=true,repeated=false};
    });

    // Legacy packets are supported only until the device first negotiates a session.
    private static async Task<bool> IsCurrentDeviceSession(SqlSession db,Guid? current,Guid? supplied)
        =>current==supplied&&(!current.HasValue||await db.Scalar<int>("SELECT COUNT(*) FROM dbo.DeviceSessions WHERE Id=@id AND ClosedAt IS NULL",new{id=current})==1);

    public async Task<bool> SimulateSensor(int sensor,bool occupied)
    {
        await using var db=await Open();
        var state=(await db.Query("SELECT LastSequence,DeviceSessionId FROM dbo.Sensors WHERE Id=@sensor",new{sensor})).FirstOrDefault()??throw new BusinessException("Датчик не знайдено.",404);
        return await Ingest(sensor,Guid.NewGuid(),state["DeviceSessionId"]!=null?Convert.ToInt64(state["LastSequence"])+1:Math.Max(DateTime.UtcNow.Ticks,Convert.ToInt64(state["LastSequence"])+1),occupied,100,state["DeviceSessionId"] as Guid?);
    }

    private static async Task RevokeUnusedAccess(SqlSession db,int barrier,int spot,string reason)
    {
        await db.Execute("UPDATE dbo.BarrierCommands SET ValidUntil=CASE WHEN ValidUntil>DATEADD(MILLISECOND,-1,SYSUTCDATETIME()) THEN DATEADD(MILLISECOND,-1,SYSUTCDATETIME()) ELSE ValidUntil END WHERE BarrierId=@barrier AND Status='Executed' AND ConsumedAt IS NULL;UPDATE dbo.BarrierCommands SET Status='Failed',CompletedAt=SYSUTCDATETIME(),Error=@reason WHERE BarrierId=@barrier AND Status='Pending';UPDATE dbo.Bookings SET ServiceIssue=1 WHERE SpotId=@spot AND Status='Active'",new{barrier,spot,reason});
        await RecoverEmptyAccess(db,barrier,spot,reason);
    }

    private static async Task RecoverEmptyAccess(SqlSession db,int barrier,int spot,string reason)
    {
        if(!await FreshEmptySpot(db,spot)||await db.Scalar<int>("SELECT COUNT(*) FROM dbo.ParkingSessions WHERE SpotId=@spot AND ExitAt IS NULL",new{spot})>0)return;
        if(await db.Scalar<int>("SELECT COUNT(*) FROM dbo.BarrierCommands WHERE BarrierId=@barrier AND(Status='Pending' OR(Status='Executed' AND ConsumedAt IS NULL AND ValidUntil>SYSUTCDATETIME()))",new{barrier})>0)return;
        var bookings=await db.Query("SELECT Id,UserId FROM dbo.Bookings WHERE SpotId=@spot AND Status='Active' AND ArrivalConfirmedAt IS NOT NULL",new{spot});
        await db.Execute("UPDATE dbo.Bookings SET ArrivalConfirmedAt=NULL,ServiceIssue=1 WHERE SpotId=@spot AND Status='Active' AND ArrivalConfirmedAt IS NOT NULL;UPDATE dbo.Leases SET ArrivalConfirmedAt=NULL WHERE SpotId=@spot AND ArrivalConfirmedAt IS NOT NULL",new{spot});
        foreach(var b in bookings)await Notify(db,b.Int("UserId"),"access-recovery:"+b.Int("Id"),reason+". Стоянка не почалася; перегляньте заміни або скасуйте без штрафу.","#trips");
    }
}
