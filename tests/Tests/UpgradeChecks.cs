using System.Data;
using System.Net;
using System.Text;
using System.Text.Json;
using Domain;
using Infrastructure;
using Microsoft.Data.SqlClient;

static class UpgradeChecks
{
    public static void Dates(Action<bool, string> check)
    {
        var spring = ReportPeriod.Create(new(2026, 3, 29), new(2026, 3, 29));
        var autumn = ReportPeriod.Create(new(2026, 10, 25), new(2026, 10, 25));
        check((spring.EndUtc - spring.StartUtc).TotalHours == 23, "Kyiv spring report day has 23 real hours");
        check((autumn.EndUtc - autumn.StartUtc).TotalHours == 25, "Kyiv autumn report day has 25 real hours");
        check(ReportPeriod.Create(new(2026, 2, 11), new(2026, 2, 11)).StartUtc ==
            new DateTime(2026, 2, 10, 22, 0, 0, DateTimeKind.Utc), "Kyiv midnight becomes previous UTC date");
        try { ReportPeriod.Create(new(2026, 2, 12), new(2026, 2, 11)); check(false, "reverse range rejected"); }
        catch (BusinessException) { check(true, "reverse report range rejected"); }
        try { ReportPeriod.Create(new(2025, 1, 1), new(2026, 1, 2)); check(false, "long range rejected"); }
        catch (BusinessException) { check(true, "report range longer than 366 dates rejected"); }
    }

    public static async Task Run(Client admin, Client driver, SqlStore sql, int user, int vehicle,
        int foreignVehicle, Action<bool, string> check)
    {
        check((await driver.Get("/admin/catalog")).StatusCode == HttpStatusCode.Forbidden,
            "driver cannot administer parking catalog");
        var input = new ZoneInput("=Автотест " + Guid.NewGuid().ToString("N")[..8],
            "Тестова адреса, 1", "Автотест", "Навчальна перевірка", 50.45, 30.52, false, true, 30);
        check((await admin.Post("/admin/zones", input with { Latitude = 91 })).StatusCode == HttpStatusCode.BadRequest,
            "catalog rejects invalid coordinates");
        var created = await admin.Post("/admin/zones", input);
        check(created.IsSuccessStatusCode, "administrator creates parking zone");
        var zone = (await Client.Json(created)).GetProperty("id").GetInt32();
        var response = await admin.Post($"/admin/zones/{zone}/spots", new SpotInput("T01", "Standard"));
        var spot = (await Client.Json(response)).GetProperty("id").GetInt32();
        check(response.IsSuccessStatusCode, "administrator creates spot");
        check((await admin.Post($"/admin/zones/{zone}/spots", new SpotInput("T01", "Charging")))
            .StatusCode == HttpStatusCode.Conflict, "spot number is unique within zone");
        var second = (await Client.Json(await admin.Post($"/admin/zones/{zone}/spots",
            new SpotInput("T02", "Accessible")))).GetProperty("id").GetInt32();
        var detail = await driver.Read($"/zones/{zone}");
        check(detail.GetProperty("spots").EnumerateArray().Single(s => s.GetProperty("id").GetInt32() == spot)
            .GetProperty("status").GetString() == "Unknown", "spot without sensor is not shown free");
        check((await driver.Post("/bookings", new { spotId = spot, vehicleId = vehicle }))
            .StatusCode == HttpStatusCode.Conflict, "spot without sensor cannot be booked");
        var device = await admin.Post($"/admin/spots/{spot}/sensor",
            new SensorInput("TEST-" + Guid.NewGuid().ToString("N")[..12], false));
        var sensor = (await Client.Json(device)).GetProperty("id").GetInt32();
        check(device.IsSuccessStatusCode, "administrator binds sensor to spot");
        await admin.Post($"/operator/sensors/{sensor}/simulate", new { occupied = false });
        await Wait(async () => (await driver.Read($"/zones/{zone}")).GetProperty("spots")
            .EnumerateArray().Single(s => s.GetProperty("id").GetInt32() == spot)
            .GetProperty("status").GetString() == "Free");
        check(true, "first stable reading enables new sensor spot");
        var booking = (await Client.Json(await driver.Post("/bookings",
            new { spotId = spot, vehicleId = vehicle }))).GetProperty("id").GetInt32();
        check((await admin.Post($"/admin/spots/{spot}", new SpotInput("T01", "Standard", false)))
            .StatusCode == HttpStatusCode.Conflict, "reserved spot cannot be archived");
        check((await admin.Post($"/admin/zones/{zone}", input with { IsActive = false }))
            .StatusCode == HttpStatusCode.Conflict, "zone with reserve cannot be archived");
        await using var read = await sql.Open();
        var tariff = await read.Scalar<int>("SELECT Id FROM dbo.Tariffs WHERE ZoneId=@zone AND ValidTo IS NULL", new { zone });
        var anotherTariff = await read.Scalar<int>("SELECT TOP(1) Id FROM dbo.Tariffs WHERE ZoneId<>@zone AND ValidTo IS NULL", new { zone });
        var parameters = new { user, vehicle, foreignVehicle, spot, second, booking, tariff, anotherTariff, zone };
        check(await Reject(sql, """
            INSERT dbo.Bookings(UserId,VehicleId,SpotId,ScheduledAt,ExpiresAt,Reference,Status,ClosedAt)
            VALUES(@user,@foreignVehicle,@second,SYSUTCDATETIME(),DATEADD(MINUTE,15,SYSUTCDATETIME()),'WRONG-OWNER','Cancelled',SYSUTCDATETIME())
            """, parameters, 547), "database rejects booking with another owner's vehicle");
        check(await Reject(sql, """
            INSERT dbo.ParkingSessions(SpotId,BookingId,UserId,VehicleId,TariffId,HourlyRate)
            VALUES(@second,@booking,@user,@vehicle,@tariff,30)
            """, parameters, 547), "database rejects session inconsistent with its booking");
        check(await Reject(sql, """
            INSERT dbo.ParkingSessions(SpotId,TariffId,HourlyRate,ExitAt)
            VALUES(@second,@tariff,30,SYSUTCDATETIME())
            """, parameters, 547), "database rejects NULL duration and amount in closed session");
        check(await Reject(sql, """
            INSERT dbo.ParkingSessions(SpotId,TariffId,HourlyRate)
            SELECT @second,Id,HourlyRate FROM dbo.Tariffs WHERE Id=@anotherTariff
            """, parameters, 51001), "database rejects tariff belonging to another parking zone");
        check(await Reject(sql, "UPDATE dbo.Tariffs SET HourlyRate=HourlyRate+1 WHERE Id=@tariff",
            parameters, 51004), "historical tariff rate is immutable");
        check(await Reject(sql, """
            INSERT dbo.Tariffs(ZoneId,HourlyRate,ValidFrom,ValidTo)
            VALUES(@zone,30,DATEADD(HOUR,1,SYSUTCDATETIME()),DATEADD(DAY,1,SYSUTCDATETIME()))
            """, parameters, 51005), "overlapping tariff intervals rejected");

        await driver.Post($"/bookings/{booking}/arrival", new { });
        await admin.Post($"/operator/sensors/{sensor}/simulate", new { occupied = true });
        var session = 0;
        await Wait(async () =>
        {
            var activity = await driver.Read("/activity");
            if (activity.GetProperty("session").ValueKind == JsonValueKind.Null) return false;
            session = activity.GetProperty("session").GetProperty("id").GetInt32();
            return true;
        });
        check((await admin.Post($"/admin/zones/{zone}", input with { IsActive = false }))
            .StatusCode == HttpStatusCode.Conflict, "occupied zone cannot be archived");
        await admin.Post($"/operator/sensors/{sensor}/simulate", new { occupied = false });
        await Wait(async () => (await driver.Read("/activity")).GetProperty("session").ValueKind == JsonValueKind.Null);
        check(await Reject(sql, "UPDATE dbo.SessionReceipts SET Amount=999 WHERE SessionId=@session",
            new { session }, 51051), "final settlement receipt cannot be altered");
        check((await driver.Post($"/sessions/{session}/pay", new { })).IsSuccessStatusCode,
            "valid payment still succeeds with database trigger");
        check(await Reject(sql, "UPDATE dbo.ParkingSessions SET TotalCost=TotalCost+1 WHERE Id=@session",
            new { session }, 547), "paid session cost cannot be changed");
        check((await admin.Post($"/admin/spots/{spot}", new SpotInput("T01", "Charging", false))).IsSuccessStatusCode,
            "idle spot can be edited and archived");
        check((await admin.Post($"/admin/zones/{zone}", input with { IsActive = false })).IsSuccessStatusCode,
            "idle parking zone can be archived");
        check((await driver.Get($"/zones/{zone}")).StatusCode == HttpStatusCode.NotFound,
            "archived zone disappears from public catalog");
        check((await driver.Read("/activity")).GetProperty("history").EnumerateArray()
            .Any(s => s.GetProperty("sessionId").GetInt32() == session), "archiving preserves driver receipt history");
        await admin.Post($"/admin/zones/{zone}", input);
        await admin.Post($"/admin/spots/{spot}", new SpotInput("T01", "Standard"));
        check((await driver.Get($"/zones/{zone}")).IsSuccessStatusCode, "archived zone can be restored");

        // Only this test's rows receive synthetic dates, to probe independent event periods.
        await using (var db = await sql.Open())
        {
            db.Transaction = (SqlTransaction)await db.Connection.BeginTransactionAsync();
            await db.Execute("""
                DECLARE @entry datetime2(3)='2026-02-10T21:59:00';
                DECLARE @exit datetime2(3)='2026-02-10T22:01:00';
                INSERT dbo.Tariffs(ZoneId,HourlyRate,ValidFrom,ValidTo)
                VALUES(@zone,60,'2026-01-01','2026-03-01');
                DECLARE @historical int=CAST(SCOPE_IDENTITY() AS int);
                INSERT dbo.Bookings(UserId,VehicleId,SpotId,CreatedAt,ScheduledAt,ExpiresAt,ArrivalConfirmedAt,Status,ClosedAt,Reference)
                VALUES(@user,@vehicle,@second,DATEADD(MINUTE,-15,@entry),DATEADD(MINUTE,-15,@entry),DATEADD(MINUTE,15,@entry),
                    @entry,'Fulfilled',@entry,LEFT(REPLACE(CONVERT(varchar(36),NEWID()),'-',''),12));
                DECLARE @booking int=CAST(SCOPE_IDENTITY() AS int);
                INSERT dbo.ParkingSessions(SpotId,BookingId,UserId,VehicleId,TariffId,HourlyRate,EntryAt,ExitAt,BillableMinutes,TotalCost,IdentityState)
                VALUES(@second,@booking,@user,@vehicle,@historical,60,@entry,@exit,2,2,'Confirmed');
                DECLARE @session int=CAST(SCOPE_IDENTITY() AS int);
                INSERT dbo.SessionReceipts(SessionId,Amount,IssuedAt,Reference)
                VALUES(@session,2,'2026-02-11T22:05:00',LEFT(CONVERT(varchar(36),NEWID()),30));
                """, new { zone, second, user, vehicle });
            await db.Transaction.CommitAsync();
        }
        JsonElement ZoneRow(JsonElement r) => r.GetProperty("zones").EnumerateArray()
            .Single(z => z.GetProperty("id").GetInt32() == zone);
        var day1 = ZoneRow(await admin.Read("/operator/reports?from=2026-02-10&to=2026-02-10"));
        var day2 = ZoneRow(await admin.Read("/operator/reports?from=2026-02-11&to=2026-02-11"));
        var day3 = ZoneRow(await admin.Read("/operator/reports?from=2026-02-12&to=2026-02-12"));
        check(day1.GetProperty("sessions").GetInt32() == 1 && day1.GetProperty("assessed").GetDecimal() == 0,
            "arrival counted on Kyiv entry date only");
        check(day2.GetProperty("sessions").GetInt32() == 0 && day2.GetProperty("assessed").GetDecimal() == 2
            && day2.GetProperty("received").GetDecimal() == 0, "charge counted on Kyiv exit date independently");
        check(day3.GetProperty("received").GetDecimal() == 2 && day3.GetProperty("assessed").GetDecimal() == 0,
            "payment counted by payment date even for an older session");
        check((await admin.Get("/operator/reports?from=2026-02-12&to=2026-02-10"))
            .StatusCode == HttpStatusCode.BadRequest, "report API rejects reversed dates");
        var csv = await admin.Get("/operator/reports.csv?from=2026-02-12&to=2026-02-12");
        var bytes = await csv.Content.ReadAsByteArrayAsync();
        var text = Encoding.UTF8.GetString(bytes);
        check(bytes.Take(3).SequenceEqual(Encoding.UTF8.GetPreamble()), "CSV has UTF8 BOM for Ukrainian Excel");
        check(text.Contains("\"'=Автотест"), "CSV escapes spreadsheet formulas in parking names");
        check(text.Contains("Платіж") && !text.Contains("Заїзд\""), "CSV applies the selected event period");
        await admin.Post($"/admin/zones/{zone}", input with { IsActive = false });
    }

    private static async Task<bool> Reject(SqlStore store, string statement, object parameters, int expected)
    {
        await using var db = await store.Open();
        db.Transaction = (SqlTransaction)await db.Connection.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        try
        {
            await db.Execute(statement, parameters);
            return false;
        }
        catch (SqlException error) when (error.Number == expected) { return true; }
        finally
        {
            if (db.Transaction.Connection != null) await db.Transaction.RollbackAsync();
        }
    }

    private static async Task Wait(Func<Task<bool>> condition)
    {
        for (var attempt = 0; attempt < 30; attempt++)
        {
            if (await condition()) return;
            await Task.Delay(500);
        }
        throw new Exception("Catalog fixture transition timed out.");
    }
}
