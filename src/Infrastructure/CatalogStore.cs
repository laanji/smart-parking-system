using Domain;

namespace Infrastructure;

public sealed partial class SqlStore
{
    public async Task<object> Catalog()
    {
        await using var db = await Open();
        var zones = await db.Query("""
            SELECT z.Id,z.Name,z.Address,z.District,z.Description,
                z.Location.Lat Latitude,z.Location.Long Longitude,z.IsCovered,z.IsActive,z.CityId,z.MonthlyRate,z.HasEntryCamera,z.HasArrivalPocket,
                t.HourlyRate
            FROM dbo.Zones z JOIN dbo.Tariffs t ON t.ZoneId=z.Id AND t.ValidTo IS NULL
            ORDER BY z.IsActive DESC,z.Name
            """);
        var spots = await db.Query("""
            SELECT s.Id,s.ZoneId,s.Number,s.TypeCode,s.IsActive,s.IsBlocked,
                se.Id SensorId,se.SerialNumber,se.IsSimulated,se.IsEnabled,
                COALESCE(a.Status,'Archived') Status
            FROM dbo.Spots s LEFT JOIN dbo.Sensors se ON se.SpotId=s.Id
            LEFT JOIN dbo.vw_SpotAvailability a ON a.Id=s.Id
            ORDER BY s.ZoneId,s.Number
            """);
        var cities = await db.Query("SELECT Id,Code,Name,Latitude,Longitude FROM dbo.Cities ORDER BY Id");
        return new { zones, spots, cities };
    }

    public Task<int> CreateZone(int actor, ZoneInput input) => Transaction(async db =>
    {
        var value = CatalogRules.Normalize(input);
        var id = await db.Scalar<int>("""
            INSERT dbo.Zones(Name,Address,District,Description,Location,IsCovered,IsActive,CityId,MonthlyRate,HasEntryCamera,HasArrivalPocket)
            VALUES(@Name,@Address,@District,@Description,
                geography::Point(@Latitude,@Longitude,4326),@IsCovered,@IsActive,@CityId,@MonthlyRate,@HasEntryCamera,@HasArrivalPocket);
            SELECT CAST(SCOPE_IDENTITY() AS int);
            """, value);
        await db.Execute("INSERT dbo.Tariffs(ZoneId,HourlyRate) VALUES(@id,@rate)",
            new { id, rate = value.HourlyRate });
        await Audit(db, actor, "CreateZone", "Zone", id, value.Name);
        return id;
    });

    public Task UpdateZone(int actor, int id, ZoneInput input) => Transaction(async db =>
    {
        var value = CatalogRules.Normalize(input);
        await LockZone(db, id);
        // Lock the same spot rows used by booking and telemetry transactions.
        var spots = await db.Query("SELECT Id FROM dbo.Spots WHERE ZoneId=@id ORDER BY Id", new { id });
        foreach (var spot in spots) await LockSpot(db, spot.Int("Id"));
        if (!value.IsActive)
            foreach (var spot in spots) await EnsureIdle(db, spot.Int("Id"));
        await db.Execute("""
            UPDATE dbo.Zones SET Name=@Name,Address=@Address,District=@District,
                Description=@Description,Location=geography::Point(@Latitude,@Longitude,4326),
                IsCovered=@IsCovered,IsActive=@IsActive,CityId=@CityId,MonthlyRate=@MonthlyRate,HasEntryCamera=@HasEntryCamera,HasArrivalPocket=@HasArrivalPocket WHERE Id=@Id
            """, new
        {
            Id = id,
            value.Name,
            value.Address,
            value.District,
            value.Description,
            value.Latitude,
            value.Longitude,
            value.IsCovered,
            value.IsActive,
            value.CityId,
            value.MonthlyRate,
            value.HasEntryCamera,
            value.HasArrivalPocket
        });
        await Audit(db, actor, "UpdateZone", "Zone", id,
            value.IsActive ? "Оновлено дані парковки" : "Парковку архівовано");
        return true;
    });

    public Task<int> CreateSpot(int actor, int zone, SpotInput input) => Transaction(async db =>
    {
        var value = CatalogRules.Normalize(input);
        await LockZone(db, zone);
        var id = await db.Scalar<int>("""
            INSERT dbo.Spots(ZoneId,Number,TypeCode,IsActive)
            VALUES(@zone,@Number,@TypeCode,@IsActive); SELECT CAST(SCOPE_IDENTITY() AS int);
            """, new { zone, value.Number, value.TypeCode, value.IsActive });
        await Audit(db, actor, "CreateSpot", "Spot", id, value.Number);
        return id;
    });

    public Task UpdateSpot(int actor, int id, SpotInput input) => Transaction(async db =>
    {
        var value = CatalogRules.Normalize(input);
        await LockSpot(db, id);
        if (!value.IsActive) await EnsureIdle(db, id);
        await db.Execute("UPDATE dbo.Spots SET Number=@Number,TypeCode=@TypeCode,IsActive=@IsActive WHERE Id=@id",
            new { id, value.Number, value.TypeCode, value.IsActive });
        await Audit(db, actor, "UpdateSpot", "Spot", id,
            value.IsActive ? "Оновлено параметри місця" : "Місце архівовано");
        return true;
    });

    public Task<int> ConfigureSensor(int actor, int spot, SensorInput input) => Transaction(async db =>
    {
        var value = CatalogRules.Normalize(input);
        await LockSpot(db, spot);
        var sensors = await db.Query("SELECT Id,SerialNumber FROM dbo.Sensors WHERE SpotId=@spot", new { spot });
        int id;
        if (sensors.Count == 0)
        {
            id = await db.Scalar<int>("""
                INSERT dbo.Sensors(SpotId,SerialNumber,IsSimulated,IsEnabled,
                    StableOccupied,LastSeenAt)
                VALUES(@spot,@SerialNumber,@IsSimulated,@IsEnabled,NULL,NULL);
                SELECT CAST(SCOPE_IDENTITY() AS int);
                """, new { spot, value.SerialNumber, value.IsSimulated, value.IsEnabled });
        }
        else
        {
            id = sensors[0].Int("Id");
            if (sensors[0].Text("SerialNumber") != value.SerialNumber)
                throw new BusinessException("Для збереження історії серійний номер прив’язаного датчика незмінний.", 400);
            await db.Execute("""
                UPDATE dbo.Sensors SET IsSimulated=@IsSimulated,IsEnabled=@IsEnabled
                WHERE Id=@id
                """, new { id, value.IsSimulated, value.IsEnabled });
        }
        await Audit(db, actor, "ConfigureSensor", "Sensor", id,
            "Параметри датчика; новий датчик очікує першого сигналу");
        return id;
    });

    private static async Task LockZone(SqlSession db, int id)
    {
        if (await db.Scalar<int>("SELECT Id FROM dbo.Zones WITH(UPDLOCK,HOLDLOCK) WHERE Id=@id", new { id }) == 0)
            throw new BusinessException("Парковку не знайдено.", 404);
    }

    private static async Task EnsureIdle(SqlSession db, int spot)
    {
        var busy = await db.Scalar<int>("""
            SELECT CASE WHEN
                EXISTS(SELECT 1 FROM dbo.Bookings WHERE SpotId=@spot AND Status='Active')
                OR EXISTS(SELECT 1 FROM dbo.ParkingSessions WHERE SpotId=@spot AND ExitAt IS NULL)
                OR EXISTS(SELECT 1 FROM dbo.Leases WHERE SpotId=@spot AND Status='Active' AND EffectiveEndAt>SYSUTCDATETIME())
                OR EXISTS(SELECT 1 FROM dbo.Sensors WHERE SpotId=@spot AND
                    (RawOccupied=1 OR StableOccupied=1))
                THEN 1 ELSE 0 END
            """, new { spot });
        if (busy != 0)
            throw new BusinessException("Спочатку завершіть бронювання, абонементи та стоянку й звільніть місце. Історію не буде видалено.");
    }
}
