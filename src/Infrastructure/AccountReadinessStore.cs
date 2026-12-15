using System.Security.Cryptography;
using Domain;

namespace Infrastructure;

public sealed partial class SqlStore
{
    private static async Task RequireParkingAccount(SqlSession db, int user)
    {
        if (await db.Scalar<int>("SELECT COUNT(*) FROM dbo.Users WHERE Id=@user AND IsBlocked=0 AND EmailVerifiedAt IS NOT NULL", new { user }) == 0)
            throw new BusinessException("Підтвердьте електронну пошту в профілі перед користуванням парковкою.");
        if (await db.Scalar<int>("SELECT COUNT(*) FROM dbo.PaymentMethods WHERE UserId=@user AND Status='Verified'", new { user }) == 0)
            throw new BusinessException("Прив’яжіть і перевірте тестову картку в розділі «Баланс».");
    }

    public async Task<object> AccountReadiness(int user)
    {
        await using var db = await Open();
        var account = (await db.Query("SELECT Email,EmailVerifiedAt FROM dbo.Users WHERE Id=@user", new { user })).Single();
        var methods = await db.Query("SELECT Id,Brand,Last4,Status,VerifiedAt FROM dbo.PaymentMethods WHERE UserId=@user AND Status='Verified'", new { user });
        var checks = await db.Query("SELECT TOP(10) Id,Scenario,Amount,ReturnedAmount,CreatedAt FROM dbo.CardVerifications WHERE UserId=@user ORDER BY Id DESC", new { user });
        return new { email = account["Email"], emailVerified = account["EmailVerifiedAt"] != null, methods, checks, ready = account["EmailVerifiedAt"] != null && methods.Count > 0 };
    }

    public Task<string?> IssueEmailVerification(int user) => Transaction<string?>(async db =>
    {
        await LockUser(db, user);
        if (await db.Scalar<int>("SELECT COUNT(*) FROM dbo.Users WHERE Id=@user AND EmailVerifiedAt IS NOT NULL", new { user }) > 0) return null;
        if (await db.Scalar<int>("SELECT COUNT(*) FROM dbo.EmailVerificationTokens WHERE UserId=@user AND CreatedAt>DATEADD(SECOND,-60,SYSUTCDATETIME())", new { user }) > 0)
            throw new BusinessException("Лист уже створено. Перевірте локальну пошту або повторіть через хвилину.");
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        await db.Execute("UPDATE dbo.EmailVerificationTokens SET UsedAt=SYSUTCDATETIME() WHERE UserId=@user AND UsedAt IS NULL; INSERT dbo.EmailVerificationTokens(UserId,TokenHash,ExpiresAt) VALUES(@user,@hash,DATEADD(MINUTE,30,SYSUTCDATETIME()))", new { user, hash = TokenHash(token) });
        await Audit(db, user, "IssueEmailVerification", "User", user, "Одноразове підтвердження контакту на 30 хвилин; локальна демо-доставка");
        return token;
    });

    public Task VerifyEmail(int user, string? token) => Transaction(async db =>
    {
        if (token?.Length != 64 || !token.All(Uri.IsHexDigit)) throw new BusinessException("Посилання підтвердження некоректне.", 400);
        await LockUser(db, user);
        if (await db.Scalar<int>("SELECT COUNT(*) FROM dbo.EmailVerificationTokens WHERE UserId=@user AND TokenHash=@hash AND UsedAt IS NULL AND ExpiresAt>SYSUTCDATETIME()", new { user, hash = TokenHash(token) }) == 0)
            throw new BusinessException("Підтвердження використане або прострочене.");
        await db.Execute("UPDATE dbo.Users SET EmailVerifiedAt=COALESCE(EmailVerifiedAt,SYSUTCDATETIME()) WHERE Id=@user;UPDATE dbo.EmailVerificationTokens SET UsedAt=SYSUTCDATETIME() WHERE UserId=@user AND UsedAt IS NULL", new { user });
        await Audit(db, user, "VerifyEmail", "User", user, "Контакт підтверджено одноразовим токеном"); return true;
    });

    public Task<object> VerifyDemoCard(int user, string scenario, Guid request) => Transaction<object>(async db =>
    {
        if (request == Guid.Empty || scenario is not ("Success" or "Declined")) throw new BusinessException("Оберіть тестовий сценарій перевірки картки.", 400);
        await LockUser(db, user);
        if (await db.Scalar<int>("SELECT COUNT(*) FROM dbo.Users WHERE Id=@user AND EmailVerifiedAt IS NOT NULL", new { user }) == 0)
            throw new BusinessException("Спочатку підтвердьте пошту в профілі.");
        var previous = (await db.Query("SELECT * FROM dbo.CardVerifications WHERE UserId=@user AND RequestKey=@request", new { user, request })).FirstOrDefault();
        if (previous != null)
        {
            if (previous.Text("Scenario") != scenario) throw new BusinessException("Ідентифікатор перевірки вже використано для іншого сценарію.", 400);
            return new { verified = scenario == "Success", repeated = true };
        }
        int? method = null;
        if (scenario == "Success")
        {
            method = await db.Scalar<int?>("SELECT Id FROM dbo.PaymentMethods WHERE UserId=@user AND Status='Verified'", new { user });
            method ??= await db.Scalar<int>("INSERT dbo.PaymentMethods(UserId,ProviderToken,Brand,Last4,Status,VerifiedAt) VALUES(@user,@token,'Demo Visa','4242','Verified',SYSUTCDATETIME());SELECT CAST(SCOPE_IDENTITY() AS int)", new { user, token = "demo_" + Guid.NewGuid().ToString("N") });
        }
        await db.Execute("INSERT dbo.CardVerifications(UserId,RequestKey,PaymentMethodId,Scenario,Amount,ReturnedAmount) VALUES(@user,@request,@method,@scenario,@amount,@amount)", new { user, request, method, scenario, amount = method.HasValue ? 1m : 0m });
        await Audit(db, user, "VerifyDemoCard", "User", user, scenario == "Success" ? "Тестове списання 1 ₴ і повернення 1 ₴; реальні карткові дані не обробляються" : "Емулятор провайдера відхилив картку; коштів не списано");
        return new { verified = method.HasValue, repeated = false };
    });

    public Task RemovePaymentMethod(int user, int method) => Transaction(async db =>
    {
        await LockUser(db, user);
        if (await db.Scalar<int>("SELECT (SELECT COUNT(*) FROM dbo.Bookings WHERE UserId=@user AND Status='Active')+(SELECT COUNT(*) FROM dbo.ParkingSessions WHERE UserId=@user AND ExitAt IS NULL)+(SELECT COUNT(*) FROM dbo.Leases WHERE UserId=@user AND Status='Active' AND EffectiveEndAt>SYSUTCDATETIME())", new { user }) > 0 || await Outstanding(db, user) > 0)
            throw new BusinessException("Картку можна відв’язати після завершення бронювань, абонементів, стоянок і погашення боргу.");
        if (await db.Execute("UPDATE dbo.PaymentMethods SET Status='Removed' WHERE Id=@method AND UserId=@user AND Status='Verified'", new { method, user }) == 0)
            throw new BusinessException("Спосіб оплати не знайдено.", 404);
        await Audit(db, user, "RemovePaymentMethod", "PaymentMethod", method, "Токен деактивовано; історію перевірок збережено"); return true;
    });

    private static async Task ValidateSelectedVehicle(SqlSession db, int user, int spot, int? vehicle)
    {
        if (vehicle.HasValue && await db.Scalar<int>("SELECT COUNT(*) FROM dbo.VehicleAccess WHERE UserId=@user AND VehicleId=@vehicle AND IsActive=1", new { user, vehicle }) == 0)
            throw new BusinessException("Оберіть автомобіль із власного профілю або користування без прив’язки авто.", 400);
        if (!vehicle.HasValue && await db.Scalar<int>("SELECT COUNT(*) FROM dbo.Spots s JOIN dbo.Zones z ON z.Id=s.ZoneId WHERE s.Id=@spot AND z.HasEntryCamera=1", new { spot }) > 0)
            throw new BusinessException("Для цієї парковки з камерою на в’їзді потрібен номер автомобіля.", 400);
    }
}
