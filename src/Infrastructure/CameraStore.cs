using Domain;
namespace Infrastructure;

public sealed partial class SqlStore
{
    public Task<object> CameraArrival(Guid eventId,int zone,int? booking,string plate,int? expectedUser=null)=>Transaction<object>(async db=>
    {
        if(eventId==Guid.Empty)throw new BusinessException("Потрібен ідентифікатор події камери.",400);
        plate=VehicleRules.Plate(plate);
        await db.Execute("DECLARE @r int; EXEC @r=sys.sp_getapplock @Resource=@resource,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000; IF @r<0 THROW 51076,N'Подія камери обробляється; повторіть запит.',1",new{resource="camera:"+eventId});
        var old=(await db.Query("SELECT * FROM dbo.CameraEvents WHERE EventId=@eventId",new{eventId})).FirstOrDefault();
        if(old!=null)
        {
            if(old.Int("ZoneId")!=zone||old.Text("Plate")!=plate||(booking.HasValue&&old["BookingId"] as int? !=booking))throw new BusinessException("Подію вже використано для інших даних.",400);
            if(expectedUser.HasValue&&old["UserId"] as int? !=expectedUser)throw new BusinessException("Подію не знайдено.",404);
            return new{accepted=old.Bool("Accepted"),commandId=old["CommandId"],reason=old.Text("Reason"),repeated=true};
        }
        if(await db.Scalar<int>("SELECT COUNT(*) FROM dbo.Zones WHERE Id=@zone AND HasEntryCamera=1 AND IsActive=1",new{zone})!=1)throw new BusinessException("В’їзна камера цієї парковки недоступна.",404);
        int? hintUser=null;
        if(booking.HasValue)
        {
            hintUser=await db.Scalar<int?>("SELECT b.UserId FROM dbo.Bookings b JOIN dbo.Spots s ON s.Id=b.SpotId WHERE b.Id=@booking AND s.ZoneId=@zone AND(@expectedUser IS NULL OR b.UserId=@expectedUser)",new{booking,zone,expectedUser});
            if(!hintUser.HasValue)throw new BusinessException("Бронювання не знайдено.",404);
        }
        var matches=await db.Query("""
            SELECT b.Id BookingId,CAST(NULL AS int) LeaseId,b.UserId,b.VehicleId FROM dbo.Bookings b
            JOIN dbo.Spots s ON s.Id=b.SpotId JOIN dbo.Vehicles v ON v.Id=b.VehicleId
            WHERE s.ZoneId=@zone AND v.Plate=@plate AND b.Status='Active' AND b.ScheduledAt<=SYSUTCDATETIME() AND b.ExpiresAt>SYSUTCDATETIME()
            AND(@expectedUser IS NULL OR b.UserId=@expectedUser) AND(@booking IS NULL OR b.Id=@booking)
            UNION ALL
            SELECT NULL,l.Id,l.UserId,v.Id FROM dbo.Leases l JOIN dbo.Spots s ON s.Id=l.SpotId JOIN dbo.Users u ON u.Id=l.UserId
            JOIN dbo.Vehicles v ON v.Id=COALESCE(u.DefaultVehicleId,l.VehicleId)
            JOIN dbo.VehicleAccess a ON a.VehicleId=v.Id AND a.UserId=l.UserId AND a.IsActive=1
            WHERE @booking IS NULL AND s.ZoneId=@zone AND v.Plate=@plate AND l.Status='Active'
            AND l.StartAt<=SYSUTCDATETIME() AND l.EffectiveEndAt>SYSUTCDATETIME() AND(@expectedUser IS NULL OR l.UserId=@expectedUser)
            """,new{zone,plate,expectedUser,booking});
        Guid? command=null;int? lease=null,user=hintUser??expectedUser;
        var reason=matches.Count==0?"Для номера немає чинної броні або абонемента на цій парковці.":"Для номера знайдено кілька замовлень. Оберіть своє місце у профілі.";
        if(matches.Count==1)
        {
            var match=matches[0];booking=match["BookingId"] as int?;lease=match["LeaseId"] as int?;user=match.Int("UserId");
            try
            {
                await OpenParkingBarrierCore(db,user.Value,booking,lease,eventId,match["VehicleId"] as int?,plate,zone);
                command=await db.Scalar<Guid?>("SELECT Id FROM dbo.BarrierCommands WHERE RequestKey=@eventId AND Status IN('Pending','Executed')",new{eventId});
                reason=command.HasValue?"Замовлення знайдено за номером; очікується підтвердження контролера.":"Команда завершилася без доступу. Запросіть нове відкриття.";
            }
            catch(BusinessException e){reason=e.Message;}
        }
        await db.Execute("INSERT dbo.CameraEvents(EventId,ZoneId,BookingId,LeaseId,UserId,Plate,Accepted,CommandId,Reason) VALUES(@eventId,@zone,@booking,@lease,@user,@plate,@accepted,@command,@reason)",new{eventId,zone,booking,lease,user,plate,accepted=command.HasValue,command,reason});
        return new{accepted=command.HasValue,commandId=command,bookingId=booking,leaseId=lease,reason,repeated=false};
    });
}
