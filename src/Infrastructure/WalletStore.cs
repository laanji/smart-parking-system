using Domain;
namespace Infrastructure;

public sealed partial class SqlStore
{
    private sealed record Funds(decimal Balance, decimal Held) { public decimal Available => Balance - Held; }
    private static async Task<Funds> FundsFor(SqlSession db, int user) => new(
        await db.Scalar<decimal>("SELECT COALESCE(SUM(Amount),0) FROM dbo.WalletEntries WHERE UserId=@user", new { user }),
        await db.Scalar<decimal>("SELECT COALESCE(SUM(Amount),0) FROM dbo.WalletHolds WHERE UserId=@user AND Status='Active'", new { user }));
    private static Task Notify(SqlSession db, int user, string key, string message, string link = "#trips") => db.Execute("""
        IF NOT EXISTS(SELECT 1 FROM dbo.Notifications WITH(UPDLOCK,HOLDLOCK) WHERE UserId=@user AND EventKey=@key)
        INSERT dbo.Notifications(UserId,EventKey,Message,Link) VALUES(@user,@key,@message,@link)
        """, new { user, key, message, link });
    public async Task<object> Wallet(int user)
    {
        await using var db = await Open(); var funds = await FundsFor(db, user);
        var entries = await db.Query("SELECT TOP(100) * FROM dbo.WalletEntries WHERE UserId=@user ORDER BY Id DESC", new { user });
        var holds = await db.Query("SELECT Id,Amount,BookingId,SessionId FROM dbo.WalletHolds WHERE UserId=@user AND Status='Active' ORDER BY Id", new { user });
        var fees = await db.Query("SELECT f.*,b.Reference,r.Id RefundId,r.Amount RefundedAmount,r.Reason RefundReason FROM dbo.BookingFees f JOIN dbo.Bookings b ON b.Id=f.BookingId LEFT JOIN dbo.FeeRefunds r ON r.FeeId=f.Id WHERE f.UserId=@user ORDER BY f.Id DESC", new { user });
        return new { funds.Balance, funds.Held, funds.Available, entries, holds, fees, debt = await Outstanding(db, user) };
    }
    public Task<object> TopUp(int user, decimal amount, Guid request) => Transaction<object>(async db =>
    {
        if (amount is < 1 or > 10000 || Math.Round(amount, 2) != amount || request == Guid.Empty) throw new BusinessException("Поповнення: від 1 до 10000 ₴, до двох знаків після коми.", 400);
        await LockUser(db, user); await RequireParkingAccount(db,user); var key = "topup:" + request.ToString("N");
        var old = await db.Query("SELECT Id,Amount FROM dbo.WalletEntries WHERE UserId=@user AND OperationKey=@key", new { user, key });
        if (old.Count > 0) { if (old[0].Money("Amount") != amount) throw new BusinessException("Ідентифікатор уже використано для іншої суми.", 400); return new { id = old[0]["Id"], repeated = true }; }
        if ((await FundsFor(db, user)).Balance + amount > 100000) throw new BusinessException("Ліміт демонстраційного балансу — 100000 ₴.");
        var id = await db.Scalar<long>("INSERT dbo.WalletEntries(UserId,Kind,Amount,OperationKey) VALUES(@user,'TopUp',@amount,@key); SELECT CAST(SCOPE_IDENTITY() AS bigint)", new { user, amount, key });
        await Audit(db, user, "WalletTopUp", "User", user, "Демонстраційне поповнення; реальні кошти не списуються"); return new { id, repeated = false };
    });
    private static async Task HoldForBooking(SqlSession db, int user, int booking, decimal amount)
    {
        if ((await FundsFor(db, user)).Available < amount) throw new BusinessException($"Для гарантійного резерву потрібно {amount:0.00} ₴ доступного балансу. Відкрийте «Баланс».");
        await db.Execute("INSERT dbo.WalletHolds(UserId,BookingId,Amount) VALUES(@user,@booking,@amount)", new { user, booking, amount });
    }
    private static Task ReleaseBookingHold(SqlSession db, int booking) => db.Execute("UPDATE dbo.WalletHolds SET Status='Released',ReleasedAt=SYSUTCDATETIME() WHERE BookingId=@booking AND Status='Active' AND SessionId IS NULL", new { booking });
    private static async Task DebitLease(SqlSession db, int user, int lease, decimal price)
    {
        if ((await FundsFor(db, user)).Available < price) throw new BusinessException("Недостатньо доступного балансу для абонемента.");
        if (price > 0) await db.Execute("INSERT dbo.WalletEntries(UserId,Kind,Amount,OperationKey,LeaseId) VALUES(@user,'LeaseDebit',-@price,@key,@lease)", new { user, lease, price, key = "lease:" + lease });
    }
    private static async Task RefundLeaseBalance(SqlSession db, int user, int lease, decimal amount)
    {
        if (amount > 0) await db.Execute("INSERT dbo.WalletEntries(UserId,Kind,Amount,OperationKey,LeaseId) VALUES(@user,'LeaseRefund',@amount,@key,@lease)", new { user, lease, amount, key = "refund:" + lease });
        await Notify(db, user, "lease-refund:" + lease, $"Абонемент скасовано. На баланс повернено {amount:0.00} ₴.", "#leases");
    }
    private static async Task SettleSession(SqlSession db, int user, int session)
    {
        var rows = await db.Query("SELECT TotalCost,ExitAt,NeedsReview,BillingWaived,IdentityState FROM dbo.ParkingSessions WHERE Id=@session AND UserId=@user", new { session, user });
        if (rows.Count == 0 || rows[0]["ExitAt"] == null || rows[0].Bool("NeedsReview") || rows[0].Bool("BillingWaived") || rows[0].Text("IdentityState")!="Confirmed") return;
        if (await db.Scalar<int>("SELECT COUNT(*) FROM dbo.SessionReceipts WHERE SessionId=@session", new { session }) > 0) return;
        await db.Execute("UPDATE dbo.WalletHolds SET Status='Settled',ReleasedAt=SYSUTCDATETIME() WHERE SessionId=@session AND Status='Active'", new { session });
        var cost = rows[0].Money("TotalCost"); var paid = await db.Scalar<decimal>("SELECT COALESCE(-SUM(Amount),0) FROM dbo.WalletEntries WHERE SessionId=@session", new { session });
        var amount = Math.Min(Math.Max(0, cost - paid), Math.Max(0, (await FundsFor(db, user)).Available));
        if (amount > 0) await db.Execute("INSERT dbo.WalletEntries(UserId,Kind,Amount,OperationKey,SessionId) VALUES(@user,'SessionDebit',-@amount,@key,@session)", new { user, amount, session, key = "session:" + session + ":" + Guid.NewGuid().ToString("N") });
        if (paid + amount >= cost)
        {
            var reference = "WALLET-" + Guid.NewGuid().ToString("N")[..16].ToUpperInvariant();
            await db.Execute("INSERT dbo.SessionReceipts(SessionId,Amount,Reference) VALUES(@session,@cost,@reference)", new { session, cost, reference });
            await Notify(db, user, "session-paid:" + session, $"Стоянку завершено. Чек: {cost:0.00} ₴. Оплата з балансу.");
        }
        else await Notify(db, user, "session-debt:" + session, $"Стоянку завершено. Залишилось сплатити {cost - paid - amount:0.00} ₴.", "#wallet");
    }
    private static async Task SettleFee(SqlSession db, int user, int fee)
    {
        if (await db.Scalar<int>("SELECT COUNT(*) FROM dbo.FeeRefunds WHERE FeeId=@fee", new { fee }) > 0) return;
        var cost = await db.Scalar<decimal>("SELECT Amount FROM dbo.BookingFees WHERE Id=@fee AND UserId=@user", new { fee, user });
        var paid = await db.Scalar<decimal>("SELECT COALESCE(-SUM(Amount),0) FROM dbo.WalletEntries WHERE FeeId=@fee", new { fee });
        var amount = Math.Min(Math.Max(0, cost - paid), Math.Max(0, (await FundsFor(db, user)).Available));
        if (amount > 0) await db.Execute("INSERT dbo.WalletEntries(UserId,Kind,Amount,OperationKey,FeeId) VALUES(@user,'NoShowDebit',-@amount,@key,@fee)", new { user, fee, amount, key = "fee:" + fee + ":" + Guid.NewGuid().ToString("N") });
    }
    public Task PayOutstanding(int user) => Transaction(async db =>
    {
        await LockUser(db, user);
        foreach (var s in await db.Query("SELECT Id FROM dbo.ParkingSessions WHERE UserId=@user AND ExitAt IS NOT NULL AND NeedsReview=0 ORDER BY Id", new { user })) await SettleSession(db, user, s.Int("Id"));
        foreach (var fee in await db.Query("SELECT Id FROM dbo.BookingFees WHERE UserId=@user ORDER BY Id", new { user })) await SettleFee(db, user, fee.Int("Id")); return true;
    });
    public async Task<object> Notifications(int user) { await using var db = await Open(); return await db.Query("SELECT TOP(100) Id,Message,Link,CreatedAt,ReadAt FROM dbo.Notifications WHERE UserId=@user ORDER BY Id DESC", new { user }); }
    public Task ReadNotifications(int user, long? id) => Transaction(async db => { await LockUser(db, user); await db.Execute("UPDATE dbo.Notifications SET ReadAt=COALESCE(ReadAt,SYSUTCDATETIME()) WHERE UserId=@user AND (@id IS NULL OR Id=@id)", new { user, id }); return true; });
    public Task DefaultVehicle(int user, int vehicle) => Transaction(async db =>
    {
        await LockUser(db, user); if (await db.Scalar<int>("SELECT COUNT(*) FROM dbo.VehicleAccess WHERE VehicleId=@vehicle AND UserId=@user AND IsActive=1", new { vehicle, user }) == 0) throw new BusinessException("Оберіть власний активний автомобіль.", 400);
        await db.Execute("UPDATE dbo.Users SET DefaultVehicleId=@vehicle WHERE Id=@user", new { user, vehicle }); return true;
    });
    public async Task RefreshJourneyFunds()
    {
        await using var scan = await Open();
        foreach (var row in await scan.Query("SELECT Id,SpotId,UserId FROM dbo.ParkingSessions WHERE ExitAt IS NULL AND UserId IS NOT NULL AND NeedsReview=0 AND BillingWaived=0 AND IdentityState='Confirmed'")) await Transaction(async db =>
        {
            var user = row.Int("UserId"); var session = row.Int("Id"); await LockSpot(db, row.Int("SpotId")); await LockUser(db, user, true);
            var rows = await db.Query("SELECT ps.*,l.StartAt CoverageStart,l.EffectiveEndAt CoverageEnd FROM dbo.ParkingSessions ps LEFT JOIN dbo.Leases l ON l.Id=ps.LeaseId WHERE ps.Id=@session AND ps.ExitAt IS NULL AND ps.NeedsReview=0 AND ps.BillingWaived=0 AND ps.IdentityState='Confirmed'", new { session }); if (rows.Count == 0) return true;
            var s = rows[0]; var rate = s.Money("HourlyRate"); var now = DateTimeOffset.UtcNow;
            var cost = SessionCharge(s,now).TotalCost;
            if (cost <= 0 || rate <= 0) return true;
            var holds = await db.Query("SELECT Id,Amount FROM dbo.WalletHolds WHERE SessionId=@session AND Status='Active'", new { session }); var held = holds.Count > 0 ? holds[0].Money("Amount") : 0m;
            if (cost >= held - rate)
            {
                var extra = Math.Min(Math.Max(0, cost + rate * 2 - held), Math.Max(0, (await FundsFor(db, user)).Available));
                if (extra > 0) { if (holds.Count > 0) await db.Execute("UPDATE dbo.WalletHolds SET Amount=Amount+@extra WHERE Id=@id", new { extra, id = holds[0].Int("Id") }); else await db.Execute("INSERT dbo.WalletHolds(UserId,SessionId,Amount) VALUES(@user,@session,@extra)", new { user, session, extra }); held += extra; }
                if (cost >= held - rate) await Notify(db, user, "low-funds:" + session, "Кошти для стоянки закінчуються. Поповніть баланс; облік часу продовжується.", "#wallet");
            }
            return true;
        });
    }
}
