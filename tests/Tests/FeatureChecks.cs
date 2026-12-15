using System.Data;
using System.Net;
using System.Text;
using System.Text.Json;
using Domain;
using Infrastructure;
using Microsoft.Data.SqlClient;

static class FeatureChecks
{
    public static void Rules(Action<bool, string> check)
    {
        var period = LeasePeriod.Create(new(2027, 1, 31), DateTimeOffset.Parse("2027-01-30T12:00:00Z"));
        check(period.EndDate == new DateOnly(2027, 2, 28) && period.Days == 28, "calendar month handles January 31");
        var now = DateTimeOffset.Parse("2026-02-11T12:00:00Z");
        check(LeaseRules.Refund(2800, new(2026, 2, 1), new(2026, 3, 1), now.AddDays(-10), now, true, false) == 1700,
            "refund charges current day and returns unused full calendar days");
        check(LeaseRules.Refund(2800, new(2026, 2, 12), new(2026, 3, 12), now.AddDays(-1), now, false, false) == 2800,
            "future rental can be cancelled for full refund");
        check(LeaseRules.Refund(2800, new(2026, 2, 11), new(2026, 3, 11), now.AddMinutes(-5), now, false, false) == 2800,
            "unused purchase has ten-minute full-refund window");
        check(LeaseRules.Refund(2800, new(2026, 2, 1), new(2026, 3, 1), now.AddDays(-10), now, true, true) == 2800,
            "provider cancellation returns the whole price");
        check(LeaseRules.Refund(2800, new(2026, 1, 1), new(2026, 2, 1), now.AddMonths(-2), now, true, false) == 0,
            "refund never becomes negative after period end");
        var entry = DateTimeOffset.Parse("2026-02-11T10:00:00Z");
        var covered = LeaseRules.Charge(entry, entry.AddHours(1), 60, entry.AddDays(-1), entry.AddDays(1));
        check(covered.TotalCost == 0 && covered.BillableMinutes == 0 && covered.CoveredSeconds == 3600,
            "rental completely covers an in-period session");
        var overrun = LeaseRules.Charge(entry, entry.AddMinutes(5).AddSeconds(61), 60, entry.AddDays(-1), entry.AddMinutes(5));
        check(overrun.TotalCost == 2 && overrun.BillableMinutes == 2 && overrun.CoveredSeconds == 300,
            "only overstay outside rental is charged by started minute");
        check(LeaseRules.Charge(entry, entry.AddMinutes(5), 60, entry.AddDays(-1), entry.AddMinutes(5)).TotalCost == 0,
            "exit exactly at rental end has no overstay");
        check(ParkingRules.Availability(false, false, true, false, true) == "Leased", "rental is a distinct availability state");
        check(ParkingRules.Availability(false, true, true, false, true) == "Occupied", "physical occupancy precedes rental status");
        try { LeasePeriod.Create(ReportPeriod.Today.AddDays(61), DateTimeOffset.UtcNow); check(false, "long advance rejected"); }
        catch (BusinessException) { check(true, "rental start is limited to sixty days ahead"); }
    }

    public static async Task Run(Client admin, Client driver, Client other, SqlStore sql,
        int user, int vehicle, int foreignVehicle, Action<bool, string> check)
    {
        var cities = (await driver.Read("/cities")).EnumerateArray().ToArray();
        var kyiv = cities.Single(c => c.GetProperty("code").GetString() == "kyiv").GetProperty("id").GetInt32();
        var lviv = cities.Single(c => c.GetProperty("code").GetString() == "lviv").GetProperty("id").GetInt32();
        var kyivZones = (await driver.Read("/zones?cityId=" + kyiv)).EnumerateArray().ToArray();
        var lvivZones = (await driver.Read("/zones?cityId=" + lviv)).EnumerateArray().ToArray();
        check(kyivZones.Length >= 12 && lvivZones.Length >= 5, "Kyiv and Lviv have separate parking catalogs");
        check(kyivZones.Count(z => new[] { "Дарницький", "Дніпровський", "Деснянський" }.Contains(z.GetProperty("district").GetString())) >= 6,
            "Kyiv left bank contains multiple locations");
        check(kyivZones.Select(z => z.GetProperty("totalSpots").GetInt32()).Distinct().Count() > 3,
            "parking capacities vary instead of identical twelve-space lots");
        check(kyivZones.Select(z => z.GetProperty("freeSpots").GetInt32()).Distinct().Count() > 3,
            "availability is different across locations");
        var cheap = (await driver.Read("/zones?cityId=" + lviv + "&sort=price")).EnumerateArray().Select(z => z.GetProperty("hourlyRate").GetDecimal()).ToArray();
        check(cheap.SequenceEqual(cheap.Order()), "price sorting applies within chosen city");
        check((await driver.Read("/zones?cityId=" + kyiv + "&onlyFree=true")).EnumerateArray().All(z => z.GetProperty("freeSpots").GetInt32() > 0),
            "only-free filter removes full lots");
        check((await driver.Read("/zones?cityId=" + kyiv + "&covered=true")).EnumerateArray().All(z => z.GetProperty("isCovered").GetBoolean()),
            "covered filter uses stored parking attributes");
        var favorite = kyivZones[0].GetProperty("id").GetInt32();
        await driver.Post("/favorites/" + favorite, new { favorite = true });
        await driver.Post("/favorites/" + favorite, new { favorite = true });
        check((await driver.Read("/favorites")).GetArrayLength() == 1, "favorite addition is idempotent");
        check((await other.Read("/favorites")).GetArrayLength() == 0, "favorites are private to user");
        check((await driver.Read("/zones?cityId=" + kyiv + "&favorites=true")).GetArrayLength() == 1, "favorites filter selects saved locations");
        await driver.Post("/favorites/" + favorite, new { favorite = false });
        check((await driver.Read("/favorites")).GetArrayLength() == 0, "favorite can be removed");

        var input = new ZoneInput("Автотест абонементів " + Guid.NewGuid().ToString("N")[..8],
            "Тестова оренда, 1", "Автотест", "Перевірка життєвих сценаріїв", 50.45, 30.52, false, true, 60, kyiv, 1000);
        var zone = (await Client.Json(await admin.Post("/admin/zones", input))).GetProperty("id").GetInt32();
        async Task<int> MakeSpot(string number)
        {
            var id = (await Client.Json(await admin.Post($"/admin/zones/{zone}/spots", new SpotInput(number, "Standard")))).GetProperty("id").GetInt32();
            var sensor = (await Client.Json(await admin.Post($"/admin/spots/{id}/sensor", new SensorInput("LEASE-" + Guid.NewGuid().ToString("N")[..10])))).GetProperty("id").GetInt32();
            await admin.Post($"/operator/sensors/{sensor}/simulate", new { occupied = false });
            return id;
        }
        var spot = await MakeSpot("F01"); var second = await MakeSpot("F02");
        await Wait(async () => (await driver.Read("/zones/" + zone)).GetProperty("spots").EnumerateArray().All(s => s.GetProperty("status").GetString() == "Free"));
        var profile = await driver.Read("/profile");
        var plate = profile.GetProperty("vehicles").EnumerateArray().Single(v => v.GetProperty("id").GetInt32() == vehicle).GetProperty("plate").GetString()!;
        var anotherVehicle = (await Client.Json(await driver.Post("/vehicles", new { plate = "RENT" + Guid.NewGuid().ToString("N")[..6], label = "Друге авто для тесту" }))).GetProperty("id").GetInt32();
        var booking = (await Client.Json(await driver.Post("/bookings", new { spotId = spot, vehicleId = vehicle }))).GetProperty("id").GetInt32();
        var expiry = (await driver.Read("/activity")).GetProperty("booking").GetProperty("expiresAt").GetString();
        check((await driver.Post($"/bookings/{booking}/vehicle", new { vehicleId = foreignVehicle })).StatusCode == HttpStatusCode.BadRequest,
            "booking vehicle cannot be changed to another user's car");
        check((await driver.Post($"/bookings/{booking}/vehicle", new { vehicleId = anotherVehicle })).IsSuccessStatusCode,
            "own booking can switch to another owned car");
        check((await driver.Read("/activity")).GetProperty("booking").GetProperty("expiresAt").GetString() == expiry,
            "changing car does not extend reservation");
        var support = (await Client.Json(await driver.Post("/support", new { spotId = spot, message = "Автотест: місце зайняте стороннім авто" }))).GetProperty("id").GetInt32();
        var repeated = (await Client.Json(await driver.Post("/support", new { spotId = spot, message = "Повторне звернення" }))).GetProperty("id").GetInt32();
        check(support == repeated, "repeated open problem report does not create duplicates");
        check((await other.Post("/support", new { spotId = spot, message = "Чуже місце" })).StatusCode == HttpStatusCode.Forbidden,
            "problem reports require user's own reservation or visit");
        check((await other.Read("/support")).GetArrayLength() == 0, "support answers are not exposed to other users");
        await admin.Post($"/operator/incidents/{support}/resolve", new { resolution = "Автотест: місце перевірено оператором" });
        check((await driver.Read("/support")).EnumerateArray().Single(x => x.GetProperty("id").GetInt32() == support)
            .GetProperty("resolvedAt").ValueKind != JsonValueKind.Null, "driver can read operator resolution in profile");
        await driver.Post($"/bookings/{booking}/arrival", new { });
        check((await driver.Post($"/bookings/{booking}/vehicle", new { vehicleId = vehicle })).StatusCode == HttpStatusCode.Conflict,
            "car cannot change after arrival confirmation");
        await driver.Post("/demo/sensor", new { occupied = true });
        var session = 0;
        await Wait(async () => { var a = await driver.Read("/activity"); if (a.GetProperty("session").ValueKind == JsonValueKind.Null) return false; session = a.GetProperty("session").GetProperty("id").GetInt32(); return true; });
        // Simulate a long visit exceeding only this test driver's funds; automatic settlement must leave a debt.
        await using (var fixture = await sql.Open()) await fixture.Execute("UPDATE dbo.ParkingSessions SET EntryAt=DATEADD(HOUR,-200,SYSUTCDATETIME()) WHERE Id=@session AND UserId=@user AND ExitAt IS NULL", new { session, user });
        await driver.Post("/demo/sensor", new { occupied = false });
        await Wait(async () => (await driver.Read("/activity")).GetProperty("session").ValueKind == JsonValueKind.Null);
        check((await driver.Post("/bookings", new { spotId = second, vehicleId = vehicle })).StatusCode == HttpStatusCode.Conflict,
            "unpaid completed stay blocks another short booking");
        var today = ReportPeriod.Today;
        check((await driver.Post("/leases", new { spotId = second, vehicleId = vehicle, startDate = today })).StatusCode == HttpStatusCode.Conflict,
            "unpaid completed stay blocks rental purchase");
        await driver.PostReady("/wallet/top-up", new { amount = 10000, requestId = Guid.NewGuid() });
        await driver.Post($"/sessions/{session}/pay", new { });
        var cancelled = (await Client.Json(await driver.Post("/bookings", new { spotId = second, vehicleId = vehicle }))).GetProperty("id").GetInt32();
        await driver.Post($"/bookings/{cancelled}/cancel", new { });
        check((await driver.Read("/activity")).GetProperty("bookings").EnumerateArray().Single(b => b.GetProperty("id").GetInt32() == cancelled)
            .GetProperty("cancelReason").GetString()!.Length > 0, "cancellation remains visible in booking history");

        async Task<HttpResponseMessage> Buy(DateOnly date, decimal expected = 1000) =>
            await driver.Post("/leases", new { spotId = spot, vehicleId = vehicle, startDate = date, expectedPrice = expected, price = 1 });
        var quote = await driver.Read("/leases/quote?spotId=" + spot + "&startDate=" + today.ToString("yyyy-MM-dd"));
        check(quote.GetProperty("price").GetDecimal() == 1000, "monthly quote comes from server price");
        await admin.Post("/admin/zones/" + zone, input with { MonthlyRate = 1100 });
        check((await Buy(today)).StatusCode == HttpStatusCode.Conflict, "price change requires renewed confirmation");
        await admin.Post("/admin/zones/" + zone, input);
        check((await Buy(today, 0)).StatusCode == HttpStatusCode.Conflict, "fake client price cannot discount a rental");
        var duplicate = await Task.WhenAll(Buy(today), Buy(today));
        check(duplicate.Count(r => r.IsSuccessStatusCode) == 1 && duplicate.Count(r => r.StatusCode == HttpStatusCode.Conflict) == 1,
            "parallel rental purchases create one order and charge");
        var lease = (await Client.Json(duplicate.Single(r => r.IsSuccessStatusCode))).GetProperty("id").GetInt32();
        await admin.Post("/admin/zones/" + zone, input with { MonthlyRate = 1200 });
        check((await driver.Read("/leases")).EnumerateArray().Single(l => l.GetProperty("id").GetInt32() == lease).GetProperty("price").GetDecimal() == 1000,
            "purchased rental retains agreed monthly price");
        await admin.Post("/admin/zones/" + zone, input);
        check((await other.Post($"/leases/{lease}/arrival", new { })).StatusCode == HttpStatusCode.NotFound,
            "another user cannot confirm rental arrival");
        check((await other.Post($"/leases/{lease}/cancel", new { })).StatusCode == HttpStatusCode.NotFound,
            "another user cannot cancel rental by guessed ID");
        var refund = await driver.Read($"/leases/{lease}/cancellation");
        check(refund.GetProperty("refundAmount").GetDecimal() == 1000, "unused rental can be undone for full refund");
        check((await driver.Post($"/leases/{lease}/cancel", new { expectedRefund = 0 })).StatusCode == HttpStatusCode.Conflict,
            "changed refund quote cannot be silently accepted");
        var cancellations = await Task.WhenAll(driver.Post($"/leases/{lease}/cancel", new { expectedRefund = 1000 }),
            driver.Post($"/leases/{lease}/cancel", new { expectedRefund = 1000 }));
        var refund1 = await Client.Json(cancellations[0]); var refund2 = await Client.Json(cancellations[1]);
        check(cancellations.All(r => r.IsSuccessStatusCode) && refund1.GetProperty("reference").GetString() == refund2.GetProperty("reference").GetString(),
            "repeated cancellation creates one refund");

        var tomorrow = today.AddDays(1);
        var future = (await Client.Json(await Buy(tomorrow))).GetProperty("id").GetInt32();
        check((await driver.Post($"/leases/{future}/arrival", new { })).StatusCode == HttpStatusCode.Conflict,
            "future rental cannot start a session early");
        check((await other.Post("/leases", new { spotId = spot, vehicleId = foreignVehicle, startDate = tomorrow })).StatusCode == HttpStatusCode.Conflict,
            "rental intervals cannot overlap across users");
        var renewal = (await Client.Json(await Buy(tomorrow.AddMonths(1)))).GetProperty("id").GetInt32();
        check(renewal != future, "adjacent month can be purchased as explicit renewal");
        check((await admin.Post($"/admin/spots/{spot}", new SpotInput("F01", "Standard", false))).StatusCode == HttpStatusCode.Conflict,
            "future rental prevents archiving a free-looking spot");
        var shortBefore = (await driver.Post("/bookings", new { spotId = spot, vehicleId = vehicle, endsAt = new DateTimeOffset(LeasePeriod.Create(tomorrow, DateTimeOffset.UtcNow).StartAt) }));
        check(shortBefore.IsSuccessStatusCode, "short reserve may finish before tomorrow's rental");
        var shortId = (await Client.Json(shortBefore)).GetProperty("id").GetInt32();
        await driver.Post($"/bookings/{shortId}/cancel", new { });
        await driver.Post($"/leases/{future}/cancel", new { expectedRefund = 1000 });
        await driver.Post($"/leases/{renewal}/cancel", new { expectedRefund = 1000 });
        var active = (await Client.Json(await Buy(today))).GetProperty("id").GetInt32();
        await driver.Post($"/leases/{active}/arrival", new { });
        await driver.Post($"/leases/{active}/arrival/revoke", new { });
        check((await driver.Read("/leases")).EnumerateArray().Single(l => l.GetProperty("id").GetInt32() == active)
            .GetProperty("arrivalConfirmedAt").ValueKind == JsonValueKind.Null, "arrival intent can be revoked without cancelling monthly rental");
        await driver.Post($"/leases/{active}/arrival", new { });
        check((await driver.Post("/bookings", new { spotId = second, vehicleId = vehicle })).StatusCode == HttpStatusCode.Conflict,
            "pending rental arrival cannot race a second short booking");
        await driver.Post("/demo/sensor", new { occupied = true });
        var included = 0;
        await Wait(async () =>
        {
            var a = await driver.Read("/activity"); if (a.GetProperty("session").ValueKind == JsonValueKind.Null) return false;
            var s = a.GetProperty("session"); included = s.GetProperty("id").GetInt32(); return s.GetProperty("leaseId").GetInt32() == active;
        });
        check((await driver.Post($"/leases/{active}/cancel", new { })).StatusCode == HttpStatusCode.Conflict,
            "rental cannot be cancelled while its car is parked");
        check((await driver.Post($"/vehicles/{vehicle}/archive", new { })).StatusCode == HttpStatusCode.Conflict,
            "vehicle used by active rental cannot be archived");
        await driver.Post("/demo/sensor", new { occupied = false });
        await Wait(async () => (await driver.Read("/activity")).GetProperty("session").ValueKind == JsonValueKind.Null);
        var receipt = (await driver.Read("/activity")).GetProperty("history").EnumerateArray().Single(s => s.GetProperty("sessionId").GetInt32() == included);
        check(receipt.GetProperty("totalCost").GetDecimal() == 0 && receipt.GetProperty("billableMinutes").GetInt32() == 0 &&
            receipt.GetProperty("coveredSeconds").GetInt32() > 0, "monthly visit is covered without another hourly charge");
        check(receipt.GetProperty("paymentStatus").GetString() == "Paid", "covered zero-cost visit gets a receipt automatically");
        var paid = await Client.Json(await driver.Post($"/sessions/{included}/pay", new { amount = 9999 }));
        check(paid.GetProperty("amount").GetDecimal() == 0, "retry cannot charge covered session twice");
        var prorata = await driver.Read($"/leases/{active}/cancellation");
        check(prorata.GetProperty("refundAmount").GetDecimal() < 1000 && prorata.GetProperty("refundAmount").GetDecimal() > 0,
            "used rental refunds only unused calendar days");
        await driver.Post($"/leases/{active}/cancel", new { expectedRefund = prorata.GetProperty("refundAmount").GetDecimal() });
        check((await driver.Post($"/vehicles/{vehicle}/archive", new { })).IsSuccessStatusCode, "idle vehicle can be hidden while history remains");
        var restored = await Client.Json(await driver.Post("/vehicles", new { plate, label = "Відновлений автомобіль" }));
        check(restored.GetProperty("id").GetInt32() == vehicle, "re-adding archived plate restores original vehicle identity");
        var provider = (await Client.Json(await Buy(today))).GetProperty("id").GetInt32();
        await admin.Post($"/operator/spots/{spot}/block", new { blocked = true, reason = "Автотест: несправність місця" });
        check((await driver.Read($"/leases/{provider}/cancellation")).GetProperty("refundAmount").GetDecimal() == 1000,
            "blocked rental spot qualifies for full refund");
        check((await driver.Get("/operator/leases")).StatusCode == HttpStatusCode.Forbidden, "driver cannot access all rental contracts");
        var providerRefund = await Client.Json(await admin.Post($"/operator/leases/{provider}/cancel", new { reason = "Автотест: скасовано провайдером" }));
        check(providerRefund.GetProperty("refundAmount").GetDecimal() == 1000, "operator service cancellation returns full price");
        await admin.Post($"/operator/spots/{spot}/block", new { blocked = false, reason = "" });

        // An isolated historical contract probes server expiry without changing the machine clock.
        var pastStart = new DateOnly(today.Year, today.Month, 1).AddMonths(-2); var pastEnd = pastStart.AddMonths(1);
        DateTime Utc(DateOnly day) => TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(TimeOnly.MinValue), ReportPeriod.Kyiv);
        var expired = await sql.Transaction(async db =>
        {
            var id = await db.Scalar<int>("""
                INSERT dbo.Leases(UserId,VehicleId,SpotId,StartDate,EndDate,StartAt,EndAt,EffectiveEndAt,Price,Status)
                VALUES(@user,@vehicle,@second,@start,@end,@startUtc,@endUtc,@endUtc,333,'Pending');
                SELECT CAST(SCOPE_IDENTITY() AS int);
                """, new
            {
                user,
                vehicle,
                second,
                start = pastStart.ToDateTime(TimeOnly.MinValue),
                end = pastEnd.ToDateTime(TimeOnly.MinValue),
                startUtc = Utc(pastStart),
                endUtc = Utc(pastEnd)
            });
            await db.Execute("INSERT dbo.LeaseReceipts(LeaseId,Amount,Reference) VALUES(@id,333,@reference);UPDATE dbo.Leases SET Status='Active' WHERE Id=@id;",
                new { id, reference = "TEST-" + Guid.NewGuid().ToString("N") });
            return id;
        });
        await Wait(async () => { await using var db = await sql.Open(); return await db.Scalar<string>("SELECT Status FROM dbo.Leases WHERE Id=@expired", new { expired }) == "Expired"; });
        check(true, "server expires monthly contracts without browser timers");
        check((await driver.Post($"/leases/{expired}/arrival", new { })).StatusCode == HttpStatusCode.Conflict, "expired rental cannot confirm arrival");
        var currentPeriod = ReportPeriod.Create(ReportPeriod.Today, ReportPeriod.Today);
        await using var verify = await sql.Open();
        var sums = (await verify.Query("""
            SELECT (SELECT SUM(p.Amount) FROM dbo.LeaseReceipts p JOIN dbo.Leases l ON l.Id=p.LeaseId JOIN dbo.Spots s ON s.Id=l.SpotId
                WHERE s.ZoneId=@zone AND p.IssuedAt>=@from AND p.IssuedAt<@to) Gross,
            (SELECT SUM(r.Amount) FROM dbo.LeaseRefunds r JOIN dbo.LeaseReceipts p ON p.Id=r.ReceiptId
                JOIN dbo.Leases l ON l.Id=p.LeaseId JOIN dbo.Spots s ON s.Id=l.SpotId
                WHERE s.ZoneId=@zone AND r.RefundedAt>=@from AND r.RefundedAt<@to) Refunds
            """, new { zone, from = currentPeriod.StartUtc, to = currentPeriod.EndUtc }))[0];
        var report = (await admin.Read("/operator/reports?from=" + ReportPeriod.Today.ToString("yyyy-MM-dd") + "&to=" + ReportPeriod.Today.ToString("yyyy-MM-dd")))
            .GetProperty("zones").EnumerateArray().Single(z => z.GetProperty("id").GetInt32() == zone);
        check(report.GetProperty("leaseReceived").GetDecimal() == sums.Money("Gross") && report.GetProperty("refunded").GetDecimal() == sums.Money("Refunds"),
            "reports include rental sales and refunds by actual financial event dates");
        var csv = Encoding.UTF8.GetString(await (await admin.Get("/operator/reports.csv")).Content.ReadAsByteArrayAsync());
        check(csv.Contains("Оплата абонемента") && csv.Contains("Повернення"), "CSV includes rental payments and refund events");
        check((await admin.Post("/admin/zones/" + zone, input with { IsActive = false })).IsSuccessStatusCode,
            "completed rental history does not prevent archiving an idle test zone");
    }

    private static async Task Wait(Func<Task<bool>> condition)
    {
        for (var i = 0; i < 45; i++) { if (await condition()) return; await Task.Delay(500); }
        throw new Exception("Feature state transition timed out.");
    }
}
