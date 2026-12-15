using Domain;

namespace Infrastructure;

public sealed partial class SqlStore
{
    public async Task<object> OperatorData()
    {
        await using var db = await Open();
        var sensors = await db.Query("SELECT a.*,z.Name ZoneName,z.CityId,c.Name CityName FROM dbo.vw_SpotAvailability a JOIN dbo.Zones z ON z.Id=a.ZoneId JOIN dbo.Cities c ON c.Id=z.CityId WHERE z.IsActive=1 ORDER BY z.Id,a.Number");
        var incidents = await db.Query("SELECT TOP(100) i.*,s.Number SpotNumber,z.Name ZoneName,u.FullName ResolvedByName FROM dbo.Incidents i JOIN dbo.Spots s ON s.Id=i.SpotId JOIN dbo.Zones z ON z.Id=s.ZoneId LEFT JOIN dbo.Users u ON u.Id=i.ResolvedBy ORDER BY CASE WHEN i.ResolvedAt IS NULL THEN 0 ELSE 1 END,i.Id DESC");
        var audit = await db.Query("SELECT TOP(60) a.Id,a.Action,a.EntityType,a.EntityId,a.Detail,a.CreatedAt,u.FullName Actor FROM dbo.AuditLog a LEFT JOIN dbo.Users u ON u.Id=a.UserId ORDER BY a.Id DESC");
        return new { sensors, incidents, audit };
    }

    public Task SetBlocked(int actor, int spot, bool blocked, string reason) => Transaction(async db =>
    {
        await LockSpot(db, spot);
        await db.Execute("UPDATE dbo.Spots SET IsBlocked=@blocked,BlockReason=@reason WHERE Id=@spot", new { spot, blocked, reason = blocked ? reason : null });
        // Existing sessions remain intact. A reserve is cancelled when the spot is withdrawn.
        if (blocked)
        {
            foreach (var b in await db.Query("SELECT Id,UserId FROM dbo.Bookings WHERE SpotId=@spot AND Status='Active' ORDER BY UserId,Id", new { spot }))
            {
                await LockUser(db, b.Int("UserId"), true); await ReleaseBookingHold(db, b.Int("Id")); await Notify(db, b.Int("UserId"), "block-booking:" + b.Int("Id"), "Оператор скасував бронювання. Штрафу немає, кошти розблоковано.");
            }
        }
        if (blocked) await db.Execute("UPDATE dbo.Bookings SET Status='Cancelled',ClosedAt=SYSUTCDATETIME(),CancelReason=N'Місце заблоковане оператором' WHERE SpotId=@spot AND Status='Active'", new { spot });
        await Audit(db, actor, blocked ? "BlockSpot" : "UnblockSpot", "Spot", spot, blocked ? reason : "Повернуто до обслуговування"); return true;
    });

    public Task SetSensorEnabled(int actor, int sensor, bool enabled) => Transaction(async db =>
    {
        var spot = await db.Scalar<int>("SELECT SpotId FROM dbo.Sensors WHERE Id=@sensor", new { sensor });
        await LockSpot(db, spot);
        await db.Execute("UPDATE dbo.Sensors SET IsEnabled=@enabled,LastSeenAt=CASE WHEN @enabled=1 AND IsSimulated=1 THEN SYSUTCDATETIME() ELSE LastSeenAt END WHERE Id=@sensor", new { sensor, enabled });
        if (!enabled) await db.Execute("UPDATE dbo.Bookings SET ServiceIssue=1 WHERE SpotId=@spot AND Status='Active' AND ScheduledAt<=SYSUTCDATETIME() AND ExpiresAt>SYSUTCDATETIME()", new { spot });
        await Audit(db, actor, "SensorEnabled", "Sensor", sensor, enabled ? "Зв’язок відновлено" : "Імітація втрати зв’язку"); return true;
    });

    public Task ResolveIncident(int actor, int id, string resolution) => Transaction(async db =>
    {
        if (await db.Execute("UPDATE dbo.Incidents SET ResolvedAt=SYSUTCDATETIME(),ResolvedBy=@actor,Resolution=@resolution WHERE Id=@id AND ResolvedAt IS NULL", new { actor, id, resolution }) == 0)
            throw new BusinessException("Інцидент уже закрито або не знайдено.");
        var author = await db.Scalar<int>("SELECT COALESCE(ReportedBy,0) FROM dbo.Incidents WHERE Id=@id", new { id });
        if (author > 0) { await LockUser(db, author, true); await Notify(db, author, "support-reply:" + id, "Оператор відповів на звернення.", "#profile"); }
        await Audit(db, actor, "ResolveIncident", "Incident", id, resolution); return true;
    });

    public async Task<object> Users()
    {
        await using var db = await Open();
        return await db.Query("SELECT u.Id,u.FullName,u.Email,u.IsBlocked,STRING_AGG(r.RoleCode,',') Roles FROM dbo.Users u JOIN dbo.UserRoles r ON r.UserId=u.Id GROUP BY u.Id,u.FullName,u.Email,u.IsBlocked ORDER BY u.Id");
    }

    public Task UpdateUser(int actor, int id, bool blocked, string role, bool grant) => Transaction(async db =>
    {
        if (actor == id) throw new BusinessException("Власні службові права та блокування змінити не можна.", 400);
        await LockUser(db, actor);
        if (await db.Scalar<int>("SELECT COUNT(*) FROM dbo.Users WHERE Id=@id", new { id }) == 0) throw new BusinessException("Користувача не знайдено.", 404);
        await db.Execute("UPDATE dbo.Users SET IsBlocked=@blocked WHERE Id=@id", new { id, blocked });
        if (role is "Operator" or "Administrator")
        {
            if (grant) await db.Execute("IF NOT EXISTS(SELECT 1 FROM dbo.UserRoles WHERE UserId=@id AND RoleCode=@role) INSERT dbo.UserRoles VALUES(@id,@role)", new { id, role });
            else await db.Execute("DELETE dbo.UserRoles WHERE UserId=@id AND RoleCode=@role", new { id, role });
        }
        await Audit(db, actor, "UpdateUserAccess", "User", id, "Оновлено блокування та службові права"); return true;
    });

    public Task UpdateTariff(int actor, int zone, decimal rate) => Transaction(async db =>
    {
        CatalogRules.ValidateRate(rate);
        await LockZone(db, zone);
        var spots = await db.Query("SELECT Id FROM dbo.Spots WHERE ZoneId=@zone ORDER BY Id", new { zone });
        foreach (var spot in spots) await LockSpot(db, spot.Int("Id"));
        if (await db.Scalar<decimal>("SELECT HourlyRate FROM dbo.Tariffs WHERE ZoneId=@zone AND ValidTo IS NULL", new { zone }) == rate)
            return true;
        await db.Execute("""
            DECLARE @now datetime2(3)=SYSUTCDATETIME();
            SELECT @now=CASE WHEN @now<=ValidFrom THEN DATEADD(MILLISECOND,1,ValidFrom) ELSE @now END
            FROM dbo.Tariffs WHERE ZoneId=@zone AND ValidTo IS NULL;
            UPDATE dbo.Tariffs SET ValidTo=@now WHERE ZoneId=@zone AND ValidTo IS NULL;
            INSERT dbo.Tariffs(ZoneId,HourlyRate,ValidFrom) VALUES(@zone,@rate,@now);
            """, new { zone, rate });
        await Audit(db, actor, "UpdateTariff", "Zone", zone, "Створено нову версію тарифу");
        return true;
    });
}
