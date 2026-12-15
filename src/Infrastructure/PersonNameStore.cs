using Domain;
namespace Infrastructure;
public sealed partial class SqlStore
{
    public Task UpdatePersonName(int user,PersonNameInput input)=>Transaction(async db=>
    {
        var name=PersonNameRules.Normalize(input);await LockUser(db,user);
        await db.Execute("UPDATE dbo.Users SET FirstName=@first,LastName=@last,Patronymic=@patronymic,LegacyDisplayName=NULL WHERE Id=@user",new{user,first=name.FirstName,last=name.LastName,patronymic=name.Patronymic});
        await Audit(db,user,"UpdatePersonName","User",user,"Користувач підтвердив структуровані дані імені");return true;
    });
}
