using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Domain;
namespace Infrastructure;

public sealed partial class SqlStore
{
    public static void ValidatePassword(string? value)
    {
        if (value == null || value.Length is < 8 or > 128 || !value.Any(char.IsLetter) || !value.Any(char.IsDigit))
            throw new BusinessException("Пароль: 8–128 символів, щонайменше одна літера й одна цифра.", 400);
    }
    public Task ChangePassword(int user, string? current, string? next) => Transaction(async db =>
    {
        ValidatePassword(next); await LockUser(db, user);
        var r = (await db.Query("SELECT Email,PasswordHash FROM dbo.Users WHERE Id=@user", new { user }))[0];
        var hasher = new PasswordHasher<string>();
        if (current == null || current.Length > 128 || hasher.VerifyHashedPassword(r.Text("Email"), r.Text("PasswordHash"), current) == PasswordVerificationResult.Failed)
            throw new BusinessException("Поточний пароль неправильний.", 400);
        if (hasher.VerifyHashedPassword(r.Text("Email"), r.Text("PasswordHash"), next!) != PasswordVerificationResult.Failed)
            throw new BusinessException("Новий пароль має відрізнятися від поточного.", 400);
        await db.Execute("UPDATE dbo.Users SET PasswordHash=@hash,SecurityVersion=SecurityVersion+1 WHERE Id=@user; UPDATE dbo.PasswordResetTokens SET UsedAt=SYSUTCDATETIME() WHERE UserId=@user AND UsedAt IS NULL", new { user, hash = hasher.HashPassword(r.Text("Email"), next!) });
        await Audit(db, user, "ChangePassword", "User", user, "Пароль змінено; усі входи та посилання відновлення відкликано"); return true;
    });
    private static string TokenHash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    // Returned only to the server's mail adapter, never to the HTTP requester.
    public Task<string?> IssuePasswordReset(string email) => Transaction<string?>(async db =>
    {
        var user = await db.Scalar<int>("SELECT Id FROM dbo.Users WHERE Email=@email AND IsBlocked=0", new { email = email.Trim().ToLowerInvariant() });
        if (user == 0) return null; await LockUser(db, user);
        if (await db.Scalar<int>("SELECT COUNT(*) FROM dbo.PasswordResetTokens WHERE UserId=@user AND CreatedAt>DATEADD(SECOND,-60,SYSUTCDATETIME())", new { user }) > 0) return null;
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        await db.Execute("UPDATE dbo.PasswordResetTokens SET UsedAt=SYSUTCDATETIME() WHERE UserId=@user AND UsedAt IS NULL; INSERT dbo.PasswordResetTokens(UserId,TokenHash,ExpiresAt) VALUES(@user,@hash,DATEADD(HOUR,1,SYSUTCDATETIME()))", new { user, hash = TokenHash(token) });
        await Audit(db, user, "RequestPasswordReset", "User", user, "Видано одноразове посилання на одну годину"); return token;
    });
    public Task ResetPassword(string? token, string? next) => Transaction(async db =>
    {
        ValidatePassword(next);
        if (token == null || token.Length != 64 || !token.All(Uri.IsHexDigit)) throw new BusinessException("Посилання недійсне або термін його дії минув.", 400);
        var hash = TokenHash(token);
        var user = await db.Scalar<int>("SELECT UserId FROM dbo.PasswordResetTokens WHERE TokenHash=@hash", new { hash });
        if (user == 0) throw new BusinessException("Посилання недійсне або термін його дії минув.", 400);
        await LockUser(db, user);
        if (await db.Scalar<int>("SELECT COUNT(*) FROM dbo.PasswordResetTokens WITH(UPDLOCK,HOLDLOCK) WHERE TokenHash=@hash AND UsedAt IS NULL AND ExpiresAt>SYSUTCDATETIME()", new { hash }) == 0)
            throw new BusinessException("Посилання недійсне або термін його дії минув.", 400);
        var email = await db.Scalar<string>("SELECT Email FROM dbo.Users WHERE Id=@user", new { user });
        await db.Execute("UPDATE dbo.Users SET PasswordHash=@password,SecurityVersion=SecurityVersion+1 WHERE Id=@user; UPDATE dbo.PasswordResetTokens SET UsedAt=SYSUTCDATETIME() WHERE UserId=@user AND UsedAt IS NULL", new { user, password = new PasswordHasher<string>().HashPassword(email, next!) });
        await Audit(db, user, "ResetPassword", "User", user, "Доступ відновлено; усі попередні входи відкликано"); return true;
    });

    private static async Task<Dictionary<string, object?>> Reschedulable(SqlSession db, int user, int id)
    {
        var rows = await db.Query("SELECT b.*,COALESCE(h.Amount,0) HeldAmount FROM dbo.Bookings b LEFT JOIN dbo.WalletHolds h ON h.BookingId=b.Id AND h.Status='Active' WHERE b.Id=@id AND b.UserId=@user", new { id, user });
        if (rows.Count == 0) throw new BusinessException("Бронювання не знайдено.", 404); var b = rows[0];
        if (b.Text("Status") != "Active" || b["ArrivalConfirmedAt"] != null || b.Time("ScheduledAt") <= DateTimeOffset.UtcNow)
            throw new BusinessException("Перенесення доступне до початку вікна прибуття, поки заїзд не підтверджено.");
        return b;
    }
    private static async Task CheckUserWindow(SqlSession db, int user, int id, DateTimeOffset at, DateTimeOffset until)
    {
        if (await db.Scalar<int>("SELECT COUNT(*) FROM dbo.Bookings WHERE UserId=@user AND Id<>@id AND Status='Active' AND ScheduledAt<@until AND COALESCE(EndsAt,CASE WHEN IsOpenEnded=1 THEN CONVERT(datetime2,'9999-12-30') ELSE ExpiresAt END)>@at", new { user, id, at = at.UtcDateTime, until = until.UtcDateTime }) > 0)
            throw new BusinessException("У вас уже є бронювання на цей час.");
        if(at<=DateTimeOffset.UtcNow.AddSeconds(5)&&await db.Scalar<int>("SELECT COUNT(*) FROM dbo.BarrierCommands WHERE UserId=@user AND Target='Lowered' AND(Status='Pending' OR(Status='Executed' AND ConsumedAt IS NULL AND ValidUntil>SYSUTCDATETIME()))",new{user})>0)throw new BusinessException("Спочатку завершіть поточний заїзд або дочекайтеся закриття попереднього дозволу.");
        if (at <= DateTimeOffset.UtcNow.AddSeconds(5) && (await db.Scalar<int>("SELECT COUNT(*) FROM dbo.ParkingSessions WHERE UserId=@user AND ExitAt IS NULL", new { user }) > 0 || await db.Scalar<int>("SELECT COUNT(*) FROM dbo.Leases WHERE UserId=@user AND Status='Active' AND ArrivalConfirmedAt>DATEADD(MINUTE,-15,SYSUTCDATETIME())", new { user }) > 0))
            throw new BusinessException("Спочатку завершіть поточну стоянку або підтвердження заїзду.");
    }
    private static DateTimeOffset RescheduleArrival(DateTimeOffset arrival)
    {
        var now = DateTimeOffset.UtcNow;
        if (arrival <= now) throw new BusinessException("Оберіть майбутній час прибуття.", 400);
        return BookingPolicy.Arrival(arrival, now);
    }
    public async Task<object> RescheduleQuote(int user, int id, DateTimeOffset arrival)
    {
        await using var db = await Open(); var b = await Reschedulable(db, user, id);
        var at = RescheduleArrival(arrival); var until = at.AddMinutes(15); var end = b["EndsAt"] == null ? at.AddHours(2) : at+(b.Time("EndsAt")-b.Time("ScheduledAt"));
        await CheckUserWindow(db, user, id, at, end); var space = await BookingSpace(db, b.Int("SpotId"), at, end, id);
        var rate = space.Money("HourlyRate"); var guarantee = BookingPolicy.Guarantee(rate);
        return new { oldArrivalAt = b.Time("ScheduledAt"), arrivalAt = at, expiresAt = until, endsAt=end, hourlyRate = rate, noShowFee = rate, guarantee, previousGuarantee = b.Money("HeldAmount"), additionalHold = guarantee - b.Money("HeldAmount"), available = (await FundsFor(db, user)).Available };
    }
    public Task<object> Reschedule(int user, int id, DateTimeOffset arrival, DateTimeOffset expectedArrival, decimal expectedRate, Guid request) => Transaction<object>(async db =>
    {
        if (request == Guid.Empty) throw new BusinessException("Потрібний ідентифікатор операції.", 400);
        var spot = await db.Scalar<int>("SELECT SpotId FROM dbo.Bookings WHERE Id=@id AND UserId=@user", new { id, user });
        if (spot == 0) throw new BusinessException("Бронювання не знайдено.", 404);
        await LockSpot(db, spot); await LockUser(db, user);
        var previous = await db.Query("SELECT * FROM dbo.BookingChanges WHERE UserId=@user AND RequestKey=@request", new { user, request });
        if (previous.Count > 0)
        {
            var p = previous[0]; if (p.Text("ChangeKind")!="Reschedule" || p.Int("BookingId") != id || Math.Abs((p.Time("NewScheduledAt") - arrival).TotalMilliseconds) > 5 || p.Money("NewRate") != expectedRate)
                throw new BusinessException("Ідентифікатор використано для іншого перенесення.", 400);
            return new { id, repeated = true };
        }
        var b = await Reschedulable(db, user, id);
        if (b.Int("SpotId") != spot) throw new BusinessException("Місце бронювання вже змінено. Перевірте нові умови.");
        if (Math.Abs((b.Time("ScheduledAt") - expectedArrival).TotalMilliseconds) > 5) throw new BusinessException("Бронювання вже змінено. Перевірте нові умови.");
        var at = RescheduleArrival(arrival); var until = at.AddMinutes(15); var end = b["EndsAt"] == null ? at.AddHours(2) : at+(b.Time("EndsAt")-b.Time("ScheduledAt"));
        if (await Outstanding(db, user) > 0) throw new BusinessException("Спочатку погасіть борг.");
        await CheckUserWindow(db, user, id, at, end); var space = await BookingSpace(db, spot, at, end, id);
        var rate = space.Money("HourlyRate"); if (rate != expectedRate) throw new BusinessException("Тариф змінився. Перевірте розрахунок знову.");
        var amount = BookingPolicy.Guarantee(rate);
        if ((await FundsFor(db, user)).Available + b.Money("HeldAmount") < amount) throw new BusinessException("Недостатньо доступних коштів для нового гарантійного резерву. Попередня бронь збережена.");
        await db.Execute("UPDATE dbo.Bookings SET ScheduledAt=@at,ExpiresAt=@until,EndsAt=@end,IsOpenEnded=0,BillingVersion=2,TariffId=@tariff,ReservedRate=@rate,NoShowFee=@rate,FinancialVersion=1,ServiceIssue=0 WHERE Id=@id", new { id, at = at.UtcDateTime, until = until.UtcDateTime, end=end.UtcDateTime, tariff = space.Int("TariffId"), rate });
        if (await db.Scalar<int>("SELECT COUNT(*) FROM dbo.WalletHolds WHERE BookingId=@id AND Status='Active' AND SessionId IS NULL", new { id }) == 1)
            await db.Execute("UPDATE dbo.WalletHolds SET Amount=@amount WHERE BookingId=@id AND Status='Active'", new { id, amount });
        else await HoldForBooking(db, user, id, amount);
        await db.Execute("INSERT dbo.BookingChanges(BookingId,UserId,RequestKey,OldScheduledAt,NewScheduledAt,OldRate,NewRate,ChangeKind,OldEndsAt,NewEndsAt) VALUES(@id,@user,@request,@old,@at,@oldRate,@rate,'Reschedule',@oldEnd,@newEnd); UPDATE dbo.ServiceReplacements SET Status='Declined',RespondedAt=SYSUTCDATETIME() WHERE BookingId=@id AND Status='Offered'", new { id, user, request, old = b.Time("ScheduledAt").UtcDateTime, at = at.UtcDateTime, oldRate = b.Money("ReservedRate"), rate, oldEnd=b["EndsAt"], newEnd=end.UtcDateTime });
        await Notify(db, user, "reschedule:" + request.ToString("N"), "Бронювання перенесено. Нове вікно прибуття та тариф збережені в поїздках.");
        await Audit(db, user, "RescheduleBooking", "Booking", id, $"{b.Time("ScheduledAt"):O} → {at:O}; тариф {rate:0.00}"); return new { id, repeated = false };
    });
}
