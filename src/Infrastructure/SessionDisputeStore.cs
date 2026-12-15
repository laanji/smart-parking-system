using Domain;
namespace Infrastructure;

public sealed partial class SqlStore
{
    public Task<int> RequestSessionReview(int user,int? booking,int? session,string reason)=>Transaction(async db=>
    {
        reason=reason.Trim();if(reason.Length is <5 or >500||booking.HasValue==session.HasValue)throw new BusinessException("Оберіть бронювання або стоянку та опишіть проблему (5–500 символів).",400);
        var source=(await db.Query(session.HasValue?"SELECT SpotId,BookingId FROM dbo.ParkingSessions WHERE Id=@id AND UserId=@user AND BillingWaived=0":"SELECT SpotId,Id BookingId FROM dbo.Bookings WHERE Id=@id AND UserId=@user AND Status='Active' AND ArrivalConfirmedAt IS NOT NULL",new{id=session??booking,user})).FirstOrDefault()??throw new BusinessException("Замовлення не знайдено.",404);
        var spot=source.Int("SpotId");await LockSpot(db,spot);await LockUser(db,user,true);
        booking=source["BookingId"]==null?null:source.Int("BookingId");
        if(!session.HasValue)session=await db.Scalar<int?>("SELECT Id FROM dbo.ParkingSessions WHERE BookingId=@booking AND UserId=@user",new{booking,user});
        var existing=await db.Scalar<int>("SELECT Id FROM dbo.SessionDisputes WHERE UserId=@user AND Status='Open' AND ((@session IS NOT NULL AND SessionId=@session) OR (@booking IS NOT NULL AND BookingId=@booking))",new{user,session,booking});if(existing!=0)return existing;
        if(session.HasValue&&await db.Scalar<int>("SELECT COUNT(*) FROM dbo.ParkingSessions WHERE Id=@session AND UserId=@user AND BillingWaived=0",new{session,user})==0)throw new BusinessException("Стоянку вже виправлено.");
        var id=await db.Scalar<int>("INSERT dbo.SessionDisputes(UserId,BookingId,SessionId,Reason) VALUES(@user,@booking,@session,@reason);SELECT CAST(SCOPE_IDENTITY() AS int)",new{user,booking,session,reason});
        if(session.HasValue)await db.Execute("UPDATE dbo.ParkingSessions SET IdentityState='Disputed' WHERE Id=@session",new{session});
        if(booking.HasValue)await db.Execute("UPDATE dbo.Bookings SET ServiceIssue=1 WHERE Id=@booking",new{booking});
        await NotifyStaff(db,"identity-review:"+id,"Клієнт оскаржив прив’язку авто. Справа №"+id+". Подальший розрахунок призупинено.");
        await Notify(db,user,"identity-review:"+id,"Запит №"+id+" передано оператору. Подальші списання за спірну стоянку призупинені до рішення.","#trips");
        await Audit(db,user,"RequestIdentityReview","SessionDispute",id,reason);return id;
    });
    public async Task<object> SessionReviews(int? user=null)
    {
        await using var db=await Open();return await db.Query("SELECT d.*,u.FullName DriverName,s.Number SpotNumber,z.Name ZoneName,ps.EntryAt,ps.ExitAt,ps.IdentityState,COALESCE((SELECT -SUM(w.Amount) FROM dbo.WalletEntries w WHERE w.SessionId=d.SessionId AND w.Kind='SessionDebit'),0) Collected FROM dbo.SessionDisputes d JOIN dbo.Users u ON u.Id=d.UserId LEFT JOIN dbo.ParkingSessions ps ON ps.Id=d.SessionId LEFT JOIN dbo.Bookings b ON b.Id=d.BookingId JOIN dbo.Spots s ON s.Id=COALESCE(ps.SpotId,b.SpotId) JOIN dbo.Zones z ON z.Id=s.ZoneId WHERE (@user IS NULL OR d.UserId=@user) ORDER BY d.Id DESC",new{user});
    }
    public async Task<object> AttributionCandidates(int actor)
    {
        await using var db=await Open();if(!await Staff(db,actor))throw new BusinessException("Доступ заборонено.",403);
        return await db.Query("SELECT a.UserId,a.VehicleId,u.FullName,v.Plate FROM dbo.VehicleAccess a JOIN dbo.Users u ON u.Id=a.UserId JOIN dbo.Vehicles v ON v.Id=a.VehicleId WHERE a.IsActive=1 AND u.IsBlocked=0 ORDER BY u.FullName,v.Plate");
    }
    public Task<object> ResolveSessionReview(int actor,int id,string outcome,string reason,int? newUser,int? newVehicle)=>Transaction<object>(async db=>
    {
        reason=reason.Trim();if(reason.Length is <5 or >500||!new[]{"Confirmed","Released","Reassigned"}.Contains(outcome))throw new BusinessException("Оберіть рішення та вкажіть обґрунтування.",400);
        if(!await Staff(db,actor))throw new BusinessException("Доступ заборонено.",403);
        var initial=(await db.Query("SELECT d.*,COALESCE(ps.SpotId,b.SpotId) SpotId FROM dbo.SessionDisputes d LEFT JOIN dbo.ParkingSessions ps ON ps.Id=d.SessionId LEFT JOIN dbo.Bookings b ON b.Id=d.BookingId WHERE d.Id=@id",new{id})).FirstOrDefault()??throw new BusinessException("Справу не знайдено.",404);
        var spot=initial.Int("SpotId");await LockSpot(db,spot);foreach(var user in new[]{initial.Int("UserId"),newUser??initial.Int("UserId")}.Distinct().Order())await LockUser(db,user,true);
        var d=(await db.Query("SELECT * FROM dbo.SessionDisputes WHERE Id=@id",new{id}))[0];
        if(d.Text("Status")!="Open"){if(d.Text("Status")!=outcome)throw new BusinessException("Справу вже завершено іншим рішенням.");return new{id,repeated=true};}
        var owner=d.Int("UserId");int? session=d["SessionId"]==null?null:d.Int("SessionId");int? booking=d["BookingId"]==null?null:d.Int("BookingId");
        if(!session.HasValue&&booking.HasValue)session=await db.Scalar<int?>("SELECT Id FROM dbo.ParkingSessions WHERE BookingId=@booking",new{booking});
        if(session.HasValue)await db.Execute("UPDATE dbo.SessionDisputes SET SessionId=@session WHERE Id=@id",new{id,session});
        int? replacement=null;
        if(outcome=="Confirmed")
        {
            if(session.HasValue){await db.Execute("UPDATE dbo.ParkingSessions SET IdentityState='Confirmed' WHERE Id=@session",new{session});await SettleSession(db,owner,session.Value);}
        }
        else if(session.HasValue)
        {
            var ps=(await db.Query("SELECT ps.*,l.StartAt CoverageStart,l.EffectiveEndAt CoverageEnd FROM dbo.ParkingSessions ps LEFT JOIN dbo.Leases l ON l.Id=ps.LeaseId WHERE ps.Id=@session",new{session}))[0];
            var paid=await db.Scalar<decimal>("SELECT COALESCE(-SUM(Amount),0) FROM dbo.WalletEntries WHERE SessionId=@session AND Kind='SessionDebit'",new{session});
            if(paid>0&&await db.Scalar<int>("SELECT COUNT(*) FROM dbo.UserRoles WHERE UserId=@actor AND RoleCode='Administrator'",new{actor})==0)throw new BusinessException("Повернення проведених коштів погоджує адміністратор.",403);
            if(outcome=="Reassigned"&&(!newUser.HasValue||!newVehicle.HasValue||newUser==owner&&ps["UserId"]!=null||await ActiveVehicle(db,newUser.Value,newVehicle.Value)==0))throw new BusinessException("Оберіть іншого користувача з чинним доступом до авто.",400);
            if(outcome=="Reassigned"&&await db.Scalar<int>("SELECT COUNT(*) FROM dbo.ParkingSessions WHERE UserId=@user AND ExitAt IS NULL AND BillingWaived=0",new{user=newUser})>0)throw new BusinessException("У вибраного користувача вже є поточна стоянка.");
            if(outcome=="Reassigned"&&await db.Scalar<int>("SELECT COUNT(*) FROM dbo.ParkingSessions WHERE VehicleId=@vehicle AND ExitAt IS NULL AND BillingWaived=0 AND Id<>@session",new{vehicle=newVehicle,session})>0)throw new BusinessException("Цей автомобіль уже має іншу поточну стоянку.");
            await db.Execute("UPDATE dbo.ParkingSessions SET BillingWaived=1,IdentityState='Unidentified' WHERE Id=@session;UPDATE dbo.WalletHolds SET Status='Released',ReleasedAt=SYSUTCDATETIME() WHERE SessionId=@session AND Status='Active'",new{session});
            var wasOpen=ps["ExitAt"]==null;
            if(wasOpen){ps["BillingWaived"]=true;ps["IdentityState"]="Unidentified";await CloseSessionAt(db,ps,DateTimeOffset.UtcNow);}
            if(ps["UserId"]!=null)await db.Execute("INSERT dbo.SessionRefunds(SessionId,UserId,DisputeId,Amount,ApprovedBy,Reason) VALUES(@session,@owner,@id,@paid,@actor,@reason)",new{session,owner,id,paid,actor,reason});
            if(paid>0)await db.Execute("INSERT dbo.WalletEntries(UserId,Kind,Amount,OperationKey,SessionId) VALUES(@owner,'SessionRefund',@paid,@key,@session)",new{owner,paid,key="session-refund:"+session,session});
            var physical=await db.Scalar<int>("SELECT COUNT(*) FROM dbo.Sensors WHERE SpotId=@spot AND (RawOccupied=1 OR StableOccupied=1)",new{spot})>0;
            if(outcome=="Reassigned"||wasOpen&&physical)
            {
                var assigned=outcome=="Reassigned";replacement=await db.Scalar<int>("INSERT dbo.ParkingSessions(SpotId,UserId,VehicleId,TariffId,HourlyRate,EntryAt,NeedsReview,ReviewReason,IdentityState,ManualIdentified,ReplacesSessionId) VALUES(@spot,@user,@vehicle,@tariff,@rate,@entry,@review,@reviewReason,@state,@manual,@session);SELECT CAST(SCOPE_IDENTITY() AS int)",new{spot,user=assigned?newUser:null,vehicle=assigned?newVehicle:null,tariff=ps.Int("TariffId"),rate=ps.Money("HourlyRate"),entry=ps.Time("EntryAt").UtcDateTime,review=ps.Bool("NeedsReview"),reviewReason=ps["ReviewReason"],state=assigned?"Pending":"Unidentified",manual=assigned,session});
                if(!wasOpen||!physical)
                {
                    var copy=(await db.Query("SELECT ps.*,CAST(NULL AS datetime2) CoverageStart,CAST(NULL AS datetime2) CoverageEnd FROM dbo.ParkingSessions ps WHERE ps.Id=@replacement",new{replacement}))[0];
                    await CloseSessionAt(db,copy,wasOpen?DateTimeOffset.UtcNow:ps.Time("ExitAt"));
                }
                if(assigned)await Notify(db,newUser!.Value,"identity-assigned:"+id,"Оператор запропонував прив’язку стоянки до вас. Перевірте авто, час і тариф у поїздках та підтвердіть відповідальність. До підтвердження списання немає.","#trips");
            }
            await db.Execute("IF NOT EXISTS(SELECT 1 FROM dbo.Incidents WHERE SpotId=@spot AND Type='UnauthorizedParking' AND ResolvedAt IS NULL) INSERT dbo.Incidents(SpotId,Type) VALUES(@spot,'UnauthorizedParking')",new{spot});
        }
        else
        {
            if(outcome=="Reassigned")throw new BusinessException("Спочатку дочекайтеся стабільного сигналу або оберіть звільнення клієнта.");
            await db.Execute("UPDATE dbo.Bookings SET Status='Cancelled',ClosedAt=SYSUTCDATETIME(),CancelReason=N'Прив’язку заїзду відхилено оператором',ServiceIssue=1 WHERE Id=@booking AND Status='Active'",new{booking});if(booking.HasValue)await ReleaseBookingHold(db,booking.Value);
        }
        await db.Execute("UPDATE dbo.SessionDisputes SET Status=@outcome,ResolvedAt=SYSUTCDATETIME(),ResolvedBy=@actor,Resolution=@reason,NewUserId=@newUser,NewVehicleId=@newVehicle,ResolutionSessionId=@replacement WHERE Id=@id",new{id,outcome,actor,reason,newUser=outcome=="Reassigned"?newUser:null,newVehicle=outcome=="Reassigned"?newVehicle:null,replacement});
        await Notify(db,owner,"identity-decision:"+id,outcome=="Confirmed"?"За справою №"+id+" оператор підтвердив вашу стоянку. Рішення та причина збережені.":"За справою №"+id+" нарахування з вас знято. Сплачені кошти повернені на баланс; історія рішення збережена.","#trips");
        await Audit(db,actor,"ResolveIdentityReview","SessionDispute",id,outcome+": "+(reason.Length>450?reason[..450]:reason));return new{id,replacement,repeated=false};
    });
    public Task ConfirmAssignedSession(int user,int session)=>Transaction(async db=>
    {
        var initial=(await db.Query("SELECT SpotId FROM dbo.ParkingSessions WHERE Id=@session AND UserId=@user AND ManualIdentified=1",new{session,user})).FirstOrDefault()??throw new BusinessException("Стоянку не знайдено.",404);
        await LockSpot(db,initial.Int("SpotId"));await LockUser(db,user);
        var s=(await db.Query("SELECT * FROM dbo.ParkingSessions WHERE Id=@session AND UserId=@user",new{session,user}))[0];
        await RequireParkingAccount(db,user);
        if(s.Bool("BillingWaived")||s.Text("IdentityState")=="Disputed")throw new BusinessException("Стоянка очікує рішення оператора.");if(s.Text("IdentityState")=="Confirmed")return true;
        if(await ActiveVehicle(db,user,s.Int("VehicleId"))==0)throw new BusinessException("Доступ до автомобіля вже не діє.");
        if(s["ExitAt"]==null)
        {
            var hold=BookingPolicy.Guarantee(s.Money("HourlyRate"));if((await FundsFor(db,user)).Available<hold)throw new BusinessException("Поповніть баланс для гарантійного резерву перед підтвердженням.");
            await db.Execute("INSERT dbo.WalletHolds(UserId,SessionId,Amount) VALUES(@user,@session,@hold)",new{user,session,hold});
        }
        await db.Execute("UPDATE dbo.ParkingSessions SET IdentityState='Confirmed' WHERE Id=@session",new{session});await SettleSession(db,user,session);
        await Audit(db,user,"ConfirmAssignedSession","Session",session,"Користувач погодив автомобіль, час і тариф запропонованої прив’язки");return true;
    });
}
