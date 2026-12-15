using Domain;

namespace Infrastructure;

public sealed partial class SqlStore
{
    public async Task<object> Cities()
    {
        await using var db = await Open();
        return await db.Query("SELECT Id,Code,Name,Latitude,Longitude FROM dbo.Cities ORDER BY Id");
    }

    public async Task<object> Favorites(int user)
    {
        await using var db = await Open();
        return await db.Query("""
            SELECT f.ZoneId,z.Name,z.CityId,z.IsActive FROM dbo.Favorites f
            JOIN dbo.Zones z ON z.Id=f.ZoneId WHERE f.UserId=@user ORDER BY f.CreatedAt DESC
            """, new { user });
    }

    public Task SetFavorite(int user, int zone, bool favorite) => Transaction(async db =>
    {
        await LockUser(db, user);
        if (await db.Scalar<int>("SELECT COUNT(*) FROM dbo.Zones WHERE Id=@zone", new { zone }) == 0)
            throw new BusinessException("Парковку не знайдено.", 404);
        if (favorite)
            await db.Execute("IF NOT EXISTS(SELECT 1 FROM dbo.Favorites WHERE UserId=@user AND ZoneId=@zone) INSERT dbo.Favorites(UserId,ZoneId) VALUES(@user,@zone)", new { user, zone });
        else await db.Execute("DELETE dbo.Favorites WHERE UserId=@user AND ZoneId=@zone", new { user, zone });
        return true;
    });

    public Task ChangeBookingVehicle(int user, int id, int? vehicle) => Transaction(async db =>
    {
        var spot = await db.Scalar<int>("SELECT SpotId FROM dbo.Bookings WHERE Id=@id AND UserId=@user", new { id, user });
        if (spot == 0) throw new BusinessException("Бронювання не знайдено.", 404);
        await LockSpot(db, spot); await LockUser(db, user);
        await ValidateSelectedVehicle(db,user,spot,vehicle);
        if (await db.Execute("""
            UPDATE dbo.Bookings SET VehicleId=@vehicle WHERE Id=@id AND UserId=@user
            AND Status='Active' AND ExpiresAt>SYSUTCDATETIME() AND ArrivalConfirmedAt IS NULL AND NOT EXISTS(SELECT 1 FROM dbo.BarrierCommands c WHERE c.BookingId=@id AND(c.Status='Pending' OR(c.Status='Executed' AND c.ValidUntil>SYSUTCDATETIME() AND c.ConsumedAt IS NULL)))
            """, new { id, user, vehicle }) == 0)
            throw new BusinessException("Авто можна змінити до підтвердження прибуття в чинній броні.");
        await Audit(db, user, "ChangeBookingVehicle", "Booking", id, "Змінено автомобіль без продовження таймера");
        return true;
    });

    public Task ArchiveVehicle(int user, int vehicle) => Transaction(async db =>
    {
        await LockUser(db, user);
        if (await db.Scalar<int>("SELECT COUNT(*) FROM dbo.VehicleAccess WHERE VehicleId=@vehicle AND UserId=@user", new { vehicle, user }) == 0)
            throw new BusinessException("Автомобіль не знайдено.", 404);
        if (await db.Scalar<int>("""
            SELECT (SELECT COUNT(*) FROM dbo.Bookings WHERE VehicleId=@vehicle AND UserId=@user AND Status='Active')
                +(SELECT COUNT(*) FROM dbo.ParkingSessions WHERE VehicleId=@vehicle AND UserId=@user AND ExitAt IS NULL)
                
            """, new { vehicle, user }) > 0)
            throw new BusinessException("Авто використовується в бронюванні, стоянці або абонементі. Спочатку завершіть їх.");
        await db.Execute("UPDATE dbo.Users SET DefaultVehicleId=NULL WHERE Id=@user AND DefaultVehicleId=@vehicle", new { user, vehicle });
        await db.Execute("UPDATE dbo.VehicleAccess SET IsActive=0 WHERE VehicleId=@vehicle AND UserId=@user", new { vehicle, user });
        await Audit(db, user, "ArchiveVehicle", "Vehicle", vehicle, "Приховано з вибору; історію збережено");
        return true;
    });

    public async Task<object> SupportRequests(int user)
    {
        await using var db = await Open();
        return await db.Query("""
            SELECT i.Id,i.Description,i.CreatedAt,i.ResolvedAt,i.Resolution,z.Name ZoneName,s.Number SpotNumber
            FROM dbo.Incidents i JOIN dbo.Spots s ON s.Id=i.SpotId JOIN dbo.Zones z ON z.Id=s.ZoneId
            WHERE i.ReportedBy=@user AND i.Type='UserReport' ORDER BY i.Id DESC
            """, new { user });
    }

    public Task<int> ReportProblem(int user, int spot, string message) => Transaction(async db =>
    {
        await LockSpot(db, spot); await LockUser(db, user);
        if (await db.Scalar<int>("""
            SELECT (SELECT COUNT(*) FROM dbo.Bookings WHERE UserId=@user AND SpotId=@spot AND Status='Active')
             +(SELECT COUNT(*) FROM dbo.Leases WHERE UserId=@user AND SpotId=@spot AND Status='Active' AND EffectiveEndAt>SYSUTCDATETIME())
             +(SELECT COUNT(*) FROM dbo.ParkingSessions WHERE UserId=@user AND SpotId=@spot
                AND (ExitAt IS NULL OR ExitAt>DATEADD(DAY,-1,SYSUTCDATETIME())))
            """, new { user, spot }) == 0)
            throw new BusinessException("Звернення доступне для вашої чинної броні, абонемента або нещодавньої стоянки.", 403);
        var existing = await db.Query("SELECT Id,ReportedBy FROM dbo.Incidents WHERE SpotId=@spot AND Type='UserReport' AND ResolvedAt IS NULL", new { spot });
        if (existing.Count > 0)
        {
            if (existing[0].Int("ReportedBy") != user) throw new BusinessException("Оператор уже опрацьовує звернення щодо цього місця.");
            return existing[0].Int("Id");
        }
        if (await db.Scalar<int>("SELECT COUNT(*) FROM dbo.Incidents WHERE ReportedBy=@user AND Type='UserReport' AND ResolvedAt IS NULL", new { user }) >= 5)
            throw new BusinessException("Спочатку дочекайтеся відповіді на попередні звернення.");
        var id = await db.Scalar<int>("""
            INSERT dbo.Incidents(SpotId,Type,ReportedBy,Description) VALUES(@spot,'UserReport',@user,@message);
            SELECT CAST(SCOPE_IDENTITY() AS int);
            """, new { spot, user, message });
        await Audit(db, user, "ReportProblem", "Incident", id, "Звернення водія до оператора");
        return id;
    });
}
