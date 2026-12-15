using Domain;

namespace Infrastructure;

public sealed partial class SqlStore
{
    private const string LeaseSelect = """
        SELECT l.*,p.Id ReceiptId,p.Reference ReceiptReference,p.IssuedAt,
            COALESCE(r.Amount,0) RefundAmount,r.Reference RefundReference,r.RefundedAt,
            s.Number SpotNumber,s.IsBlocked,s.BlockReason,z.Id ZoneId,z.Name ZoneName,z.Address,
            z.CityId,c.Name CityName,v.Plate,z.HasEntryCamera,COALESCE((SELECT v2.Plate FROM dbo.Vehicles v2 WHERE v2.Id=u.DefaultVehicleId),v.Plate) CameraPlate,u.FullName DriverName,
            CASE WHEN l.Status='Cancelled' THEN 'Cancelled'
                 WHEN l.EffectiveEndAt<=SYSUTCDATETIME() THEN 'Expired'
                 WHEN l.StartAt>SYSUTCDATETIME() THEN 'Upcoming' ELSE 'Active' END State,
            a.Status SpotStatus,a.BarrierState
        FROM dbo.Leases l JOIN dbo.LeaseReceipts p ON p.LeaseId=l.Id
        LEFT JOIN dbo.LeaseRefunds r ON r.ReceiptId=p.Id
        JOIN dbo.Spots s ON s.Id=l.SpotId JOIN dbo.Zones z ON z.Id=s.ZoneId
        JOIN dbo.Cities c ON c.Id=z.CityId LEFT JOIN dbo.Vehicles v ON v.Id=l.VehicleId
        JOIN dbo.Users u ON u.Id=l.UserId LEFT JOIN dbo.vw_SpotAvailability a ON a.Id=s.Id
        """;

    public async Task<object> Leases(int? user)
    {
        await using var db = await Open();
        return await db.Query(LeaseSelect + " WHERE (@user IS NULL OR l.UserId=@user) ORDER BY l.Id DESC",
            new { user });
    }

    public async Task<object> LeaseQuote(int spot, DateOnly startDate)
    {
        await using var db = await Open();
        var period = LeasePeriod.Create(startDate, DateTimeOffset.UtcNow);
        var place = await ValidateLeaseSpace(db, spot, period);
        return new
        {
            spotId = spot,
            price = place.Money("MonthlyRate"),
            period.StartDate,
            period.EndDate,
            period.StartAt,
            period.EndAt,
            days = period.Days,
            zoneName = place.Text("Name"),
            spotNumber = place.Text("Number")
        };
    }

    public Task<object> PurchaseLease(int user, int spot, int? vehicle, DateOnly startDate, decimal? expectedPrice = null) =>
        Transaction<object>(async db =>
        {
            var now = DateTimeOffset.UtcNow;
            var period = LeasePeriod.Create(startDate, now);
            await LockSpot(db, spot);
            await LockUser(db, user);
            if (await Outstanding(db, user) > 0) throw new BusinessException("Спочатку сплатіть завершені стоянки.");
            await RequireParkingAccount(db,user);
            if(vehicle is <=0)throw new BusinessException("Некоректний ідентифікатор автомобіля.",400);
            await ValidateSelectedVehicle(db,user,spot,vehicle);
            var place = await ValidateLeaseSpace(db, spot, period);
            var price = place.Money("MonthlyRate");
            if (expectedPrice.HasValue && expectedPrice.Value != price)
                throw new BusinessException("Ціна змінилася. Оновіть розрахунок і підтвердьте нову суму.");
            var id = await db.Scalar<int>("""
                INSERT dbo.Leases(UserId,VehicleId,SpotId,StartDate,EndDate,StartAt,EndAt,EffectiveEndAt,Price,Status)
                VALUES(@user,@vehicle,@spot,@startDate,@endDate,@StartAt,@EndAt,@EndAt,@price,'Pending');
                SELECT CAST(SCOPE_IDENTITY() AS int);
                """, new
            {
                user,
                vehicle,
                spot,
                startDate = period.StartDate.ToDateTime(TimeOnly.MinValue),
                endDate = period.EndDate.ToDateTime(TimeOnly.MinValue),
                period.StartAt,
                period.EndAt,
                price
            });
            var reference = "MONTH-" + Guid.NewGuid().ToString("N")[..16].ToUpperInvariant();
            await DebitLease(db, user, id, price);
            await db.Execute("INSERT dbo.LeaseReceipts(LeaseId,Amount,Reference) VALUES(@id,@price,@reference)",
                new { id, price, reference });
            await db.Execute("UPDATE dbo.Leases SET Status='Active' WHERE Id=@id", new { id });
            await Audit(db, user, "PurchaseLease", "Lease", id, "Місячна оренда; демонстраційна оплата");
            return new { id, price, reference, period.StartDate, period.EndDate };
        });

    private static async Task<Dictionary<string, object?>> ValidateLeaseSpace(SqlSession db, int spot, LeasePeriod period)
    {
        var rows = await db.Query("""
            SELECT z.MonthlyRate,z.Name,s.Number,s.IsBlocked,a.Status,
                se.IsEnabled,se.LastSeenAt,se.RawOccupied,se.StableOccupied
            FROM dbo.Spots s JOIN dbo.Zones z ON z.Id=s.ZoneId
            LEFT JOIN dbo.Sensors se ON se.SpotId=s.Id
            LEFT JOIN dbo.vw_SpotAvailability a ON a.Id=s.Id
            WHERE s.Id=@spot AND s.IsActive=1 AND z.IsActive=1
            """, new { spot });
        if (rows.Count == 0) throw new BusinessException("Місце недоступне.", 404);
        var place = rows[0];
        if(await db.Scalar<int>("SELECT COUNT(*) FROM dbo.ParkingBarriers WHERE SpotId=@spot AND IsEnabled=1 AND State IN('Raised','Lowered') AND LastSeenAt>=DATEADD(SECOND,-90,SYSUTCDATETIME())",new{spot})!=1)throw new BusinessException("Блокіратор несправний або недоступний. Оберіть інше місце.");
        if (place["MonthlyRate"] == null) throw new BusinessException("Ця парковка не пропонує місячної оренди.");
        if (place.Bool("IsBlocked") || place["LastSeenAt"] == null || !place.Bool("IsEnabled")
            || place.Time("LastSeenAt") < DateTimeOffset.UtcNow.AddSeconds(-ParkingRules.SensorStaleSeconds))
            throw new BusinessException("Місце заблоковане або датчик недоступний. Оберіть інше.");
        if (period.StartAt <= DateTime.UtcNow &&
            (place.Bool("RawOccupied") || place.Bool("StableOccupied") || place.Text("Status") != "Free"
             || await db.Scalar<int>("SELECT COUNT(*) FROM dbo.ParkingSessions WHERE SpotId=@spot AND ExitAt IS NULL", new { spot }) > 0))
            throw new BusinessException("Для початку сьогодні місце має бути вільним. Можна обрати майбутню дату.");
        if (await db.Scalar<int>("""
            SELECT COUNT(*) FROM dbo.Leases WHERE SpotId=@spot AND Status='Active'
            AND StartAt<@EndAt AND EffectiveEndAt>@StartAt
            """, new { spot, period.StartAt, period.EndAt }) > 0)
            throw new BusinessException("Це місце вже орендоване на частину вибраного місяця.");
        if (await db.Scalar<int>("""
            SELECT COUNT(*) FROM dbo.Bookings WHERE SpotId=@spot AND Status='Active'
             AND ScheduledAt<@EndAt AND COALESCE(EndsAt,CASE WHEN IsOpenEnded=1 THEN CONVERT(datetime2,'9999-12-30') ELSE ExpiresAt END)>@StartAt
            """, new { spot, period.StartAt, period.EndAt }) > 0)
            throw new BusinessException("Період перетинається з чинною короткою бронею.");
        if (await MaintenanceOverlap(db, await db.Scalar<int>("SELECT ZoneId FROM dbo.Spots WHERE Id=@spot", new { spot }), period.StartAt, period.EndAt)) throw new BusinessException("Період оренди перетинається з плановими роботами.");
        return place;
    }

    public async Task ConfirmLeaseArrival(int user,int id,int? vehicle=null)
        => _ = await OpenParkingBarrier(user,null,id,Guid.NewGuid(),vehicle);

    public Task RevokeLeaseArrival(int user, int id) => Transaction(async db =>
    {
        var spot = await db.Scalar<int>("SELECT SpotId FROM dbo.Leases WHERE Id=@id AND UserId=@user", new { id, user });
        if (spot == 0) throw new BusinessException("Абонемент не знайдено.", 404);
        await LockSpot(db, spot); await LockUser(db, user);
        if (await db.Scalar<int>("SELECT COUNT(*) FROM dbo.ParkingSessions WHERE LeaseId=@id AND ExitAt IS NULL", new { id }) > 0)
            throw new BusinessException("Заїзд уже відбувся. Завершіть стоянку після виїзду.");
        await db.Execute("UPDATE dbo.Leases SET ArrivalConfirmedAt=NULL WHERE Id=@id;UPDATE dbo.BarrierCommands SET ValidUntil=CASE WHEN ValidUntil>DATEADD(MILLISECOND,-1,SYSUTCDATETIME()) THEN DATEADD(MILLISECOND,-1,SYSUTCDATETIME()) ELSE ValidUntil END WHERE LeaseId=@id AND ConsumedAt IS NULL AND Status='Executed';UPDATE dbo.BarrierCommands SET Status='Failed',CompletedAt=SYSUTCDATETIME(),Error=N'Дозвіл відкликано' WHERE LeaseId=@id AND Status='Pending'", new { id });
        await Audit(db, user, "RevokeLeaseArrival", "Lease", id, "Скасовано тільки намір заїхати; абонемент діє");
        return true;
    });

    private static async Task<Dictionary<string, object?>> LeaseForCancellation(SqlSession db, int id, int? owner)
    {
        var rows = await db.Query(LeaseSelect + " WHERE l.Id=@id AND (@owner IS NULL OR l.UserId=@owner)", new { id, owner });
        return rows.FirstOrDefault() ?? throw new BusinessException("Абонемент не знайдено.", 404);
    }

    private static async Task<decimal> RefundFor(SqlSession db, Dictionary<string, object?> lease, bool service)
    {
        var id = lease.Int("Id");
        var used = await db.Scalar<int>("SELECT COUNT(*) FROM dbo.ParkingSessions WHERE LeaseId=@id", new { id }) > 0;
        return LeaseRules.Refund(lease.Money("Price"),
            DateOnly.FromDateTime((DateTime)lease["StartDate"]!), DateOnly.FromDateTime((DateTime)lease["EndDate"]!),
            lease.Time("CreatedAt"), DateTimeOffset.UtcNow, used, service || lease.Bool("IsBlocked") || await MaintenanceOverlap(db, lease.Int("ZoneId"), lease.Time("StartAt").UtcDateTime, lease.Time("EndAt").UtcDateTime));
    }

    public async Task<object> LeaseCancellationQuote(int user, int id)
    {
        await using var db = await Open();
        var lease = await LeaseForCancellation(db, id, user);
        if (lease.Text("Status") != "Active" || lease.Time("EffectiveEndAt") <= DateTimeOffset.UtcNow)
            throw new BusinessException("Абонемент уже завершено.");
        return new
        {
            refundAmount = await RefundFor(db, lease, false),
            price = lease.Money("Price"),
            endsImmediately = true,
            isBlocked = lease.Bool("IsBlocked")
        };
    }

    public Task<object> CancelLease(int actor, int id, int? owner, string reason, bool service, decimal? expectedRefund = null) =>
        Transaction<object>(async db =>
        {
            var initial = await LeaseForCancellation(db, id, owner);
            await LockSpot(db, initial.Int("SpotId"));
            await LockUser(db, initial.Int("UserId"), true);
            var lease = await LeaseForCancellation(db, id, owner);
            if (lease.Text("Status") == "Cancelled")
                return new { refundAmount = lease.Money("RefundAmount"), reference = lease.Text("RefundReference") };
            if (lease.Text("Status") != "Active" || lease.Time("EffectiveEndAt") <= DateTimeOffset.UtcNow)
                throw new BusinessException("Абонемент уже завершився.");
            if (await db.Scalar<int>("SELECT COUNT(*) FROM dbo.ParkingSessions WHERE LeaseId=@id AND ExitAt IS NULL", new { id }) > 0)
                throw new BusinessException("Спочатку виїдьте й завершіть поточну стоянку.");
            var amount = await RefundFor(db, lease, service);
            if (expectedRefund.HasValue && expectedRefund.Value != amount)
                throw new BusinessException("Сума повернення змінилася. Перегляньте актуальний розрахунок.");
            var now = DateTime.UtcNow;
            var effective = now < lease.Time("StartAt").UtcDateTime ? lease.Time("StartAt").UtcDateTime : now > lease.Time("EndAt").UtcDateTime ? lease.Time("EndAt").UtcDateTime : now;
            var reference = "REFUND-" + Guid.NewGuid().ToString("N")[..16].ToUpperInvariant();
            await db.Execute("""
                UPDATE dbo.Leases SET Status='Cancelled',CancelledAt=SYSUTCDATETIME(),
                    EffectiveEndAt=@effective,CancelReason=@reason,ArrivalConfirmedAt=NULL WHERE Id=@id;
                INSERT dbo.LeaseRefunds(ReceiptId,Amount,Reference) VALUES(@payment,@amount,@reference);
                """, new { id, effective, reason, payment = lease.Int("ReceiptId"), amount, reference });
            await RefundLeaseBalance(db, lease.Int("UserId"), id, amount);
            await Audit(db, actor, "CancelLease", "Lease", id, reason);
            return new { refundAmount = amount, reference };
        });

    public async Task ExpireLeases()
    {
        await using var db = await Open();
        await db.Execute("UPDATE dbo.Leases SET Status='Expired',ArrivalConfirmedAt=NULL WHERE Status='Active' AND EndAt<=SYSUTCDATETIME()");
    }
}
