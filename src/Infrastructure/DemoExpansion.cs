namespace Infrastructure;

/// <summary>One-time illustrative city dataset. Prices and sensor states are not municipal live data.</summary>
public static class DemoExpansion
{
    private sealed record Place(string City, string Name, string Address, string District, double Lat, double Lng,
        decimal Rate, decimal Monthly, bool Covered, int Capacity, int Occupied, int Blocked, int Offline);
    private static readonly Place[] Places =
    [
        new("kyiv","Золоті ворота","вул. Ярославів Вал, 7","Шевченківський",50.4505,30.5134,40,2800,false,18,7,1,1),
        new("kyiv","Контрактова площа","вул. Костянтинівська, 2","Подільський",50.4653,30.5163,30,2000,false,24,15,2,0),
        new("kyiv","Хрещатик","вул. Хрещатик, 19","Печерський",50.4464,30.5225,50,4200,true,20,17,1,0),
        new("kyiv","Кампус КПІ","просп. Берестейський, 37","Солом’янський",50.4491,30.4607,20,1100,false,28,6,1,1),
        new("kyiv","Львівська площа","вул. Велика Житомирська, 33","Шевченківський",50.4548,30.5068,35,2400,false,16,11,1,0),
        new("kyiv","Либідська","вул. Антоновича, 176","Голосіївський",50.4137,30.5231,25,1800,true,22,8,0,1),
        new("kyiv","Позняки","просп. Петра Григоренка, 26","Дарницький",50.4019,30.6339,18,1200,false,30,11,1,1),
        new("kyiv","Осокорки","вул. Срібнокільська, 22","Дарницький",50.3958,30.6153,22,1600,true,26,20,1,0),
        new("kyiv","Лівобережна","вул. Євгена Сверстюка, 6","Дніпровський",50.4518,30.5985,28,2100,true,24,8,2,1),
        new("kyiv","Дарниця","вул. Будівельників, 25","Дніпровський",50.4557,30.6127,20,1400,false,18,15,0,1),
        new("kyiv","Троєщина","просп. Червоної Калини, 26","Деснянський",50.5097,30.6041,12,900,false,32,9,1,0),
        new("kyiv","Русанівка","вул. Ентузіастів, 11","Дніпровський",50.4401,30.5933,15,1000,false,20,18,1,1),
        new("lviv","Площа Ринок","вул. Валова, 15","Галицький",49.8396,24.0338,60,4500,true,14,10,1,0),
        new("lviv","Головний вокзал","пл. Двірцева, 1","Залізничний",49.8395,23.9957,35,2300,false,24,8,1,1),
        new("lviv","Стрийський парк","вул. Уласа Самчука, 14","Галицький",49.8243,24.0306,25,1700,false,28,20,2,0),
        new("lviv","Сихів","просп. Червоної Калини, 62","Сихівський",49.7958,24.0551,15,1000,false,16,4,0,1),
        new("lviv","Підзамче","вул. Під Дубом, 7","Шевченківський",49.8504,24.0234,30,2100,true,22,19,1,1)
    ];

    public static Task Apply(SqlStore store) => store.Transaction(async db =>
    {
        var locked = await db.Scalar<int>("""
            DECLARE @result int;
            EXEC @result=sys.sp_getapplock @Resource='RUSH.DemoCities.v1',
                @LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000;
            SELECT @result;
            """);
        if (locked < 0) throw new InvalidOperationException("Не вдалося заблокувати початкове наповнення.");
        if (await db.Scalar<int>("SELECT COUNT(*) FROM dbo.DemoSeedHistory WHERE Name='cities-and-capacities-v1'") > 0)
            return true;
        var index = 0;
        foreach (var place in Places)
        {
            var city = await db.Scalar<int>("SELECT Id FROM dbo.Cities WHERE Code=@code", new { code = place.City });
            var zone = await db.Scalar<int>("SELECT TOP(1) Id FROM dbo.Zones WHERE Name=@Name AND Address=@Address AND CityId=@city ORDER BY Id",
                new { place.Name, place.Address, city });
            if (zone == 0)
            {
                zone = await db.Scalar<int>("""
                    INSERT dbo.Zones(Name,Address,District,Description,Location,IsCovered,CityId,MonthlyRate)
                    VALUES(@Name,@Address,@District,@description,geography::Point(@Lat,@Lng,4326),@Covered,@city,@Monthly);
                    SELECT CAST(SCOPE_IDENTITY() AS int);
                    """, new
                {
                    place.Name,
                    place.Address,
                    place.District,
                    place.Lat,
                    place.Lng,
                    place.Covered,
                    city,
                    place.Monthly,
                    description = "Демонстраційна локація. В’їзд із прилеглого проїзду; орієнтуйтеся на позначку карти."
                });
                await db.Execute("INSERT dbo.Tariffs(ZoneId,HourlyRate) VALUES(@zone,@Rate)", new { zone, place.Rate });
            }
            else
                await db.Execute("UPDATE dbo.Zones SET MonthlyRate=COALESCE(MonthlyRate,@Monthly) WHERE Id=@zone", new { zone, place.Monthly });
            for (var i = 1; i <= place.Capacity; i++)
            {
                var number = $"A{i:00}";
                var spot = await db.Scalar<int>("SELECT Id FROM dbo.Spots WHERE ZoneId=@zone AND Number=@number", new { zone, number });
                if (spot == 0)
                    spot = await db.Scalar<int>("INSERT dbo.Spots(ZoneId,Number,TypeCode) VALUES(@zone,@number,'Standard'); SELECT CAST(SCOPE_IDENTITY() AS int);", new { zone, number });
                var editable = await db.Scalar<int>("""
                    SELECT COUNT(*) FROM dbo.Spots s WHERE s.Id=@spot AND s.IsActive=1
                    AND NOT EXISTS(SELECT 1 FROM dbo.Bookings WHERE SpotId=@spot AND Status='Active')
                    AND NOT EXISTS(SELECT 1 FROM dbo.ParkingSessions WHERE SpotId=@spot AND ExitAt IS NULL)
                    AND NOT EXISTS(SELECT 1 FROM dbo.Sensors WHERE SpotId=@spot AND IsSimulated=0)
                    AND (s.IsBlocked=0 OR s.BlockReason IN(N'Планове обслуговування',N'Демонстраційне обслуговування'))
                    """, new { spot });
                if (editable == 0) continue;
                var occupied = i <= place.Occupied;
                var blocked = i > place.Occupied && i <= place.Occupied + place.Blocked;
                var offline = i > place.Occupied + place.Blocked && i <= place.Occupied + place.Blocked + place.Offline;
                var type = i == place.Capacity ? "Accessible" : index % 3 != 1 && i >= place.Capacity - 2 ? "Charging" : "Standard";
                await db.Execute("UPDATE dbo.Spots SET TypeCode=@type,IsBlocked=@blocked,BlockReason=@reason WHERE Id=@spot",
                    new { spot, type, blocked, reason = blocked ? "Демонстраційне обслуговування" : null });
                if (await db.Scalar<int>("SELECT COUNT(*) FROM dbo.Sensors WHERE SpotId=@spot", new { spot }) == 0)
                    await db.Execute("""
                        INSERT dbo.Sensors(SpotId,SerialNumber,LastSeenAt,RawOccupied,StableOccupied,IsEnabled)
                        VALUES(@spot,@serial,SYSUTCDATETIME(),@occupied,@occupied,@enabled)
                        """, new { spot, serial = $"DEMO-{spot:00000}", occupied, enabled = !offline });
                else
                    await db.Execute("""
                        UPDATE dbo.Sensors SET RawOccupied=@occupied,StableOccupied=@occupied,IsEnabled=@enabled,
                            LastSeenAt=SYSUTCDATETIME(),PendingSince=SYSUTCDATETIME() WHERE SpotId=@spot AND IsSimulated=1
                        """, new { spot, occupied, enabled = !offline });
            }
            index++;
        }
        await db.Execute("INSERT dbo.DemoSeedHistory(Name) VALUES('cities-and-capacities-v1')");
        await SqlStore.Audit(db, null, "DemoExpansion", "Dataset", null, "Київ і Львів: різна місткість, ціни та початкова доступність; навчальні дані");
        return true;
    });
}
