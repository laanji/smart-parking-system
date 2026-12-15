using Domain;
namespace Infrastructure;

public sealed partial class SqlStore
{
    public Task<int> PrepareOperatorAssignment(int actor,int session,int targetUser,int vehicle,string reason)=>Transaction(async db=>
    {
        if(!await Staff(db,actor))throw new BusinessException("Доступ заборонено.",403);
        if(reason.Trim().Length is <5 or >500)throw new BusinessException("Вкажіть причину (5–500 символів).",400);
        var initial=(await db.Query("SELECT SpotId,UserId,BookingId,BillingWaived FROM dbo.ParkingSessions WHERE Id=@session",new{session})).FirstOrDefault()??throw new BusinessException("Стоянку не знайдено.",404);
        await LockSpot(db,initial.Int("SpotId"));await LockUser(db,targetUser);
        if(await ActiveVehicle(db,targetUser,vehicle)==0)throw new BusinessException("Користувач не має чинного доступу до цього авто.",400);
        if(initial.Bool("BillingWaived"))throw new BusinessException("Стоянку вже виправлено. Перевірте новий запис.");
        var owner=initial["UserId"]==null?targetUser:initial.Int("UserId");
        var existing=await db.Scalar<int>("SELECT Id FROM dbo.SessionDisputes WHERE SessionId=@session AND Status='Open'",new{session});if(existing!=0)return existing;
        var id=await db.Scalar<int>("INSERT dbo.SessionDisputes(UserId,SessionId,BookingId,Reason) VALUES(@owner,@session,@booking,@reason);SELECT CAST(SCOPE_IDENTITY() AS int)",new{owner,session,booking=initial["BookingId"],reason=reason.Trim()});
        await db.Execute("UPDATE dbo.ParkingSessions SET IdentityState='Disputed' WHERE Id=@session AND UserId IS NOT NULL",new{session});
        await Audit(db,actor,"OperatorIdentityReview","SessionDispute",id,"Почато встановлення фактичного водія");return id;
    });
}
