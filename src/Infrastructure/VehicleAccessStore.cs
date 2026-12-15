using Domain;
namespace Infrastructure;

public sealed partial class SqlStore
{
    private static Task<int> ActiveVehicle(SqlSession db,int user,int vehicle)=>db.Scalar<int>("SELECT COUNT(*) FROM dbo.VehicleAccess WHERE UserId=@user AND VehicleId=@vehicle AND IsActive=1",new{user,vehicle});
    public Task<int> AddVehicle(int user,string plate,string? label)=>Transaction(async db=>
    {
        plate=VehicleRules.Plate(plate);await LockUser(db,user);
        if(await db.Scalar<int>("SELECT COUNT(*) FROM dbo.VehicleAccess WHERE UserId=@user AND IsActive=1",new{user})>=5)throw new BusinessException("Можна додати до п’яти автомобілів.");
        // Serialize creation of a canonical identity across different accounts.
        var vehicle=await db.Scalar<int>("SELECT Id FROM dbo.Vehicles WITH(UPDLOCK,HOLDLOCK) WHERE CountryCode='UA' AND Plate=@plate",new{plate});
        if(vehicle!=0)
        {
            var access=await db.Query("SELECT IsActive,RevokedAt FROM dbo.VehicleAccess WHERE VehicleId=@vehicle AND UserId=@user",new{vehicle,user});
            if(access.Count==0)throw new BusinessException("Це авто вже зареєстроване. Попросіть власника надіслати запрошення до спільного доступу.");
            if(access[0]["RevokedAt"]!=null)throw new BusinessException("Власник відкликав доступ. Потрібне нове запрошення.");
            if(access[0].Bool("IsActive"))throw new BusinessException("Цей автомобіль уже є у профілі.");
            await db.Execute("UPDATE dbo.VehicleAccess SET IsActive=1,Label=@label WHERE VehicleId=@vehicle AND UserId=@user",new{vehicle,user,label});
            await Audit(db,user,"RestoreVehicleAccess","Vehicle",vehicle,"Доступ відновлено зі збереженням історії");return vehicle;
        }
        vehicle=await db.Scalar<int>("INSERT dbo.Vehicles(Plate) VALUES(@plate);SELECT CAST(SCOPE_IDENTITY() AS int)",new{plate});
        await db.Execute("INSERT dbo.VehicleAccess(VehicleId,UserId,Label,AccessRole) VALUES(@vehicle,@user,@label,'Owner')",new{vehicle,user,label});
        await Audit(db,user,"RegisterVehicle","Vehicle",vehicle,"Створено фізичну ідентичність авто та доступ власника");return vehicle;
    });
    public async Task<object> VehicleSharing(int user)
    {
        await using var db=await Open();
        var invitations=await db.Query("SELECT i.Id,i.VehicleId,v.Plate,i.InviterId,i.RecipientId,i.Status,i.CreatedAt,i.ExpiresAt,u.FullName InviterName,r.FullName RecipientName FROM dbo.VehicleInvitations i JOIN dbo.Vehicles v ON v.Id=i.VehicleId JOIN dbo.Users u ON u.Id=i.InviterId JOIN dbo.Users r ON r.Id=i.RecipientId WHERE i.InviterId=@user OR i.RecipientId=@user ORDER BY i.Id DESC",new{user});
        var access=await db.Query("SELECT a.VehicleId,a.UserId,a.AccessRole,a.IsActive,u.FullName FROM dbo.VehicleAccess a JOIN dbo.Users u ON u.Id=a.UserId WHERE a.IsActive=1 AND EXISTS(SELECT 1 FROM dbo.VehicleAccess own WHERE own.VehicleId=a.VehicleId AND own.UserId=@user AND own.AccessRole='Owner' AND own.IsActive=1) ORDER BY a.VehicleId,a.UserId",new{user});
        return new{invitations,access};
    }
    public Task<int> InviteVehicle(int user,int vehicle,string email)=>Transaction(async db=>
    {
        await LockUser(db,user);
        if(await db.Scalar<int>("SELECT COUNT(*) FROM dbo.VehicleAccess WHERE VehicleId=@vehicle AND UserId=@user AND AccessRole='Owner' AND IsActive=1",new{vehicle,user})==0)throw new BusinessException("Запрошення надсилає власник автомобіля.",403);
        var recipient=await db.Scalar<int>("SELECT Id FROM dbo.Users WHERE Email=@email AND IsBlocked=0",new{email=email.Trim().ToLowerInvariant()});
        if(recipient==0||recipient==user)throw new BusinessException("Оберіть інший зареєстрований акаунт.",400);
        if(await ActiveVehicle(db,recipient,vehicle)>0)throw new BusinessException("Цей користувач уже має доступ.");
        await db.Execute("UPDATE dbo.VehicleInvitations SET Status='Expired',RespondedAt=SYSUTCDATETIME() WHERE VehicleId=@vehicle AND RecipientId=@recipient AND Status='Pending' AND ExpiresAt<=SYSUTCDATETIME()",new{vehicle,recipient});
        var existing=await db.Scalar<int>("SELECT Id FROM dbo.VehicleInvitations WHERE VehicleId=@vehicle AND RecipientId=@recipient AND Status='Pending'",new{vehicle,recipient});if(existing!=0)return existing;
        var id=await db.Scalar<int>("INSERT dbo.VehicleInvitations(VehicleId,InviterId,RecipientId) VALUES(@vehicle,@user,@recipient);SELECT CAST(SCOPE_IDENTITY() AS int)",new{vehicle,user,recipient});
        await Notify(db,recipient,"vehicle-invite:"+id,"Вас запросили до спільного автомобіля. Прийміть або відхиліть запрошення у профілі.","#profile");
        await Audit(db,user,"InviteVehicleAccess","Vehicle",vehicle,"Створено запрошення №"+id);return id;
    });
    public Task RespondVehicleInvite(int user,int id,bool accept)=>Transaction(async db=>
    {
        await LockUser(db,user);var rows=await db.Query("SELECT * FROM dbo.VehicleInvitations WITH(UPDLOCK,HOLDLOCK) WHERE Id=@id AND RecipientId=@user",new{id,user});
        if(rows.Count==0)throw new BusinessException("Запрошення не знайдено.",404);var i=rows[0];var vehicle=i.Int("VehicleId");
        if(i.Text("Status")== (accept?"Accepted":"Declined"))return true;
        if(i.Text("Status")!="Pending"||i.Time("ExpiresAt")<=DateTimeOffset.UtcNow)throw new BusinessException("Запрошення вже не діє.");
        if(accept)
        {
            if(await db.Scalar<int>("SELECT COUNT(*) FROM dbo.VehicleAccess WHERE VehicleId=@vehicle AND UserId=@owner AND AccessRole='Owner' AND IsActive=1",new{vehicle,owner=i.Int("InviterId")})==0)throw new BusinessException("Доступ власника вже не діє.");
            if(await db.Scalar<int>("SELECT COUNT(*) FROM dbo.VehicleAccess WHERE UserId=@user AND IsActive=1",new{user})>=5)throw new BusinessException("У профілі вже п’ять автомобілів.");
            await db.Execute("IF EXISTS(SELECT 1 FROM dbo.VehicleAccess WHERE VehicleId=@vehicle AND UserId=@user) UPDATE dbo.VehicleAccess SET IsActive=1,RevokedAt=NULL WHERE VehicleId=@vehicle AND UserId=@user; ELSE INSERT dbo.VehicleAccess(VehicleId,UserId,Label,AccessRole) VALUES(@vehicle,@user,N'Спільний автомобіль','Member')",new{vehicle,user});
        }
        await db.Execute("UPDATE dbo.VehicleInvitations SET Status=@status,RespondedAt=SYSUTCDATETIME() WHERE Id=@id",new{id,status=accept?"Accepted":"Declined"});
        await Audit(db,user,"RespondVehicleInvite","Vehicle",vehicle,accept?"Запрошення прийнято":"Запрошення відхилено");return true;
    });
    public Task RevokeVehicleAccess(int owner,int vehicle,int member)=>Transaction(async db=>
    {
        foreach(var user in new[]{owner,member}.Distinct().Order())await LockUser(db,user,true);
        if(owner==member||await db.Scalar<int>("SELECT COUNT(*) FROM dbo.VehicleAccess WHERE VehicleId=@vehicle AND UserId=@owner AND AccessRole='Owner' AND IsActive=1",new{vehicle,owner})==0)throw new BusinessException("Відкликати доступ іншого користувача може власник.",403);
        if(await db.Scalar<int>("SELECT (SELECT COUNT(*) FROM dbo.Bookings WHERE UserId=@member AND VehicleId=@vehicle AND Status='Active')+(SELECT COUNT(*) FROM dbo.ParkingSessions WHERE UserId=@member AND VehicleId=@vehicle AND ExitAt IS NULL)",new{member,vehicle})>0)throw new BusinessException("Доступ використовується в активній броні або стоянці. Спочатку завершіть їх.");
        await db.Execute("UPDATE dbo.Users SET DefaultVehicleId=NULL WHERE Id=@member AND DefaultVehicleId=@vehicle;UPDATE dbo.VehicleAccess SET IsActive=0,RevokedAt=SYSUTCDATETIME() WHERE VehicleId=@vehicle AND UserId=@member AND AccessRole='Member';UPDATE dbo.VehicleInvitations SET Status='Revoked',RespondedAt=SYSUTCDATETIME() WHERE VehicleId=@vehicle AND RecipientId=@member AND Status='Pending'",new{member,vehicle});
        await Notify(db,member,"vehicle-revoke:"+Guid.NewGuid().ToString("N"),"Власник відкликав доступ до спільного авто. Історію поїздок збережено.","#profile");
        await Audit(db,owner,"RevokeVehicleAccess","Vehicle",vehicle,"Доступ користувача №"+member+" відкликано");return true;
    });
}
