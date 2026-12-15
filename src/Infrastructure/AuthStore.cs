using Microsoft.AspNetCore.Identity;
using Domain;

namespace Infrastructure;

public sealed partial class SqlStore
{
    public async Task<AuthUser?> FindUser(string email)
    {
        await using var db = await Open();
        var rows = await db.Query("SELECT Id,FullName,Email,PasswordHash,IsBlocked,SecurityVersion FROM dbo.Users WHERE Email=@email", new { email = email.Trim().ToLowerInvariant() });
        if (rows.Count == 0) return null;
        var r = rows[0]; var id = r.Int("Id");
        var roles = await db.Query("SELECT RoleCode FROM dbo.UserRoles WHERE UserId=@id", new { id });
        return new AuthUser(id, r.Text("FullName"), r.Text("Email"), r.Text("PasswordHash"), r.Bool("IsBlocked"), roles.Select(x => x.Text("RoleCode")).ToArray(), r.Int("SecurityVersion"));
    }
    public async Task<AuthUser> Register(PersonNameInput input, string email, string password)
    {
        var name=PersonNameRules.Normalize(input);
        email = email.Trim().ToLowerInvariant();
        await Transaction(async db =>
        {
            if (await db.Scalar<int>("SELECT COUNT(*) FROM dbo.Users WHERE Email=@email", new { email }) > 0) throw new BusinessException("Ця електронна адреса вже зареєстрована.");
            var hash = new PasswordHasher<string>().HashPassword(email, password);
            var id = await db.Scalar<int>("INSERT dbo.Users(FirstName,LastName,Patronymic,Email,PasswordHash) VALUES(@first,@last,@patronymic,@email,@hash);SELECT CAST(SCOPE_IDENTITY() AS int)", new { first=name.FirstName,last=name.LastName,patronymic=name.Patronymic, email, hash });
            await db.Execute("INSERT dbo.UserRoles VALUES(@id,'Driver')", new { id });
            await Audit(db, id, "Register", "User", id, "Створено обліковий запис водія"); return id;
        });
        return (await FindUser(email))!;
    }
    public async Task<object> Profile(int user)
    {
        await using var db = await Open();
        var account = (await db.Query("SELECT Id,FullName,FirstName,LastName,Patronymic,NameNeedsReview,Email,DefaultVehicleId FROM dbo.Users WHERE Id=@user", new { user })).Single();
        var vehicles = await db.Query("SELECT v.Id,v.Plate,a.Label,a.AccessRole FROM dbo.VehicleAccess a JOIN dbo.Vehicles v ON v.Id=a.VehicleId WHERE a.UserId=@user AND a.IsActive=1 ORDER BY v.Id", new { user });
        return new { account, vehicles };
    }
}
