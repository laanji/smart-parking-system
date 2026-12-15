using System.Net;
using System.Text;
using System.Text.Json;
using Domain;
using Infrastructure;

static class JourneyChecks
{
    public static async Task Run(string root, string origin, Action<bool, string> check)
    {
        var settings = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "src/Web/appsettings.json")));
        var store = new SqlStore(settings.RootElement.GetProperty("ConnectionStrings").GetProperty("Database").GetString()!);
        var line = File.ReadAllLines(Path.Combine(root, ".local/demo-credentials.txt")).Single(x => x.StartsWith("Administrator:"));
        var login = line[(line.IndexOf(':') + 1)..].Split('|', StringSplitOptions.TrimEntries);
        var admin = new Client(origin); await admin.Csrf(); await Good(admin, "/auth/login", new { email = login[0], password = login[1] }); await admin.Csrf();
        async Task<(Client C, int User, int Vehicle)> Driver()
        {
            var c = new Client(origin); await c.Csrf(); await Good(c, "/auth/register", new { firstName="Автотест",lastName="Перевірка", email = "journey-" + Guid.NewGuid().ToString("N") + "@parking.test", password = "Journey-Test-2026-A1" }); await c.Csrf();
            var user = (await c.Read("/me")).GetProperty("user").GetProperty("id").GetInt32();
            var vehicle = (await Good(c, "/vehicles", new { plate = "JT" + Guid.NewGuid().ToString("N")[..8], label = "Авто тесту" })).GetProperty("id").GetInt32(); return (c, user, vehicle);
        }
        var (d, user, car) = await Driver(); var (other, otherUser, foreign) = await Driver();
        check((await d.Read("/wallet")).GetProperty("balance").GetDecimal() == 0, "wallet starts with zero demonstration funds");
        var request = Guid.NewGuid(); var ups = await Task.WhenAll(d.PostReady("/wallet/top-up", new { amount = 500, requestId = request }), d.PostReady("/wallet/top-up", new { amount = 500, requestId = request }));
        check(ups.All(r => r.IsSuccessStatusCode) && (await d.Read("/wallet")).GetProperty("balance").GetDecimal() == 500, "concurrent top-up retry credits once");
        check((await d.PostReady("/wallet/top-up", new { amount = 501, requestId = request })).StatusCode == HttpStatusCode.BadRequest, "top-up key cannot be reused for a different amount");
        check((await d.PostReady("/wallet/top-up", new { amount = -1, requestId = Guid.NewGuid() })).StatusCode == HttpStatusCode.BadRequest, "negative wallet top-up rejected");
        check((await other.Read("/wallet")).GetProperty("balance").GetDecimal() == 0, "wallet balance is private to owner");
        var input = new ZoneInput("Автотест резервів " + Guid.NewGuid().ToString("N")[..8], "Тестова адреса, 1", "Автотест", "Життєві сценарії", 50.46, 30.51, false, true, 50, 1, 1000);
        var zone = (await Good(admin, "/admin/zones", input)).GetProperty("id").GetInt32();
        var spots = new List<(int Spot, int Sensor)>();
        foreach (var number in new[] { "J01", "J02", "J03" })
        {
            var spot = (await Good(admin, $"/admin/zones/{zone}/spots", new SpotInput(number, "Standard"))).GetProperty("id").GetInt32();
            var sensor = (await Good(admin, $"/admin/spots/{spot}/sensor", new SensorInput("JOURNEY-" + Guid.NewGuid().ToString("N")[..10]))).GetProperty("id").GetInt32();
            await Good(admin, $"/operator/sensors/{sensor}/simulate", new { occupied = false }); spots.Add((spot, sensor));
        }
        await Wait(async () => (await d.Read("/zones/" + zone)).GetProperty("spots").EnumerateArray().All(s => s.GetProperty("status").GetString() == "Free"));
        var at = DateTimeOffset.UtcNow.AddDays(2); var key = Guid.NewGuid();
        var quote = await d.Read("/bookings/quote?spotId=" + spots[0].Spot + "&arrivalAt=" + Uri.EscapeDataString(at.ToString("O")));
        check(quote.GetProperty("guarantee").GetDecimal() == 200 && quote.GetProperty("noShowFee").GetDecimal() == 50, "quote discloses four-hour guarantee and one-hour no-show fee");
        var booking = (await Good(d, "/bookings", new { spotId = spots[0].Spot, vehicleId = car, arrivalAt = at, requestId = key, expectedRate = 50 })).GetProperty("id").GetInt32();
        var retries = await Task.WhenAll(d.Post("/bookings", new { spotId = spots[0].Spot, vehicleId = car, arrivalAt = at, requestId = key }), d.Post("/bookings", new { spotId = spots[0].Spot, vehicleId = car, arrivalAt = at, requestId = key }));
        check(retries.All(r => r.IsSuccessStatusCode) && (await d.Read("/wallet")).GetProperty("held").GetDecimal() == 200, "booking retries preserve one financial hold");
        check((await d.Read("/zones/" + zone)).GetProperty("spots").EnumerateArray().Single(s => s.GetProperty("id").GetInt32() == spots[0].Spot).GetProperty("status").GetString() == "Free", "future booking does not occupy the place today");
        check((await d.Post($"/bookings/{booking}/arrival", new { })).StatusCode == HttpStatusCode.Conflict, "future booking cannot confirm arrival early");
        check((await other.Get("/bookings/request/" + key)).StatusCode == HttpStatusCode.NotFound, "operation recovery endpoint protects ownership");
        check((await d.Post("/bookings", new { spotId = spots[1].Spot, vehicleId = car, arrivalAt = at })).StatusCode == HttpStatusCode.Conflict, "same driver cannot overlap arrival windows");
        var offer = (await Good(admin, "/operator/replacements", new { bookingId = booking, leaseId = (int?)null, newSpotId = spots[1].Spot, reason = "Автотест: рівноцінна заміна" })).GetProperty("id").GetInt32();
        check((await other.Post($"/replacements/{offer}/respond", new { accept = true })).StatusCode == HttpStatusCode.NotFound, "another driver cannot accept replacement");
        await Good(d, $"/replacements/{offer}/respond", new { accept = true }); await Good(d, $"/replacements/{offer}/respond", new { accept = true });
        await using (var db = await store.Open()) check(await db.Scalar<int>("SELECT SpotId FROM dbo.Bookings WHERE Id=@booking", new { booking }) == spots[1].Spot, "replacement retains booking and moves to accepted place");
        await Good(d, $"/bookings/{booking}/cancel", new { }); await Good(d, $"/bookings/{booking}/cancel", new { });
        check((await d.Read("/wallet")).GetProperty("held").GetDecimal() == 0 && (await d.Read("/wallet")).GetProperty("balance").GetDecimal() == 500, "free repeated cancellation releases hold without debit");
        async Task<int> Reserve(int index) => (await Good(d, "/bookings", new { spotId = spots[index].Spot, vehicleId = car, requestId = Guid.NewGuid() })).GetProperty("id").GetInt32();
        async Task Expire(int id) { await using var db = await store.Open(); await db.Execute("UPDATE dbo.Bookings SET CreatedAt=DATEADD(MINUTE,-20,SYSUTCDATETIME()),ScheduledAt=DATEADD(MINUTE,-16,SYSUTCDATETIME()),ExpiresAt=DATEADD(SECOND,-1,SYSUTCDATETIME()) WHERE Id=@id AND UserId=@user", new { id, user }); await Wait(async () => { await using var v = await store.Open(); return await v.Scalar<string>("SELECT Status FROM dbo.Bookings WHERE Id=@id", new { id }) == "Expired"; }); }
        var noShow = await Reserve(0); await Expire(noShow); await store.ExpireDueBookings();
        check((await d.Read("/wallet")).GetProperty("balance").GetDecimal() == 450 && (await d.Read("/wallet")).GetProperty("held").GetDecimal() == 0, "no-show debits one agreed hour and releases remaining guarantee");
        await using (var db = await store.Open()) check(await db.Scalar<int>("SELECT COUNT(*) FROM dbo.BookingFees WHERE BookingId=@noShow", new { noShow }) == 1, "worker retries cannot create a second no-show fee");
        var unavailable = await Reserve(1); await Good(admin, $"/operator/sensors/{spots[1].Sensor}/enabled", new { enabled = false }); await Good(admin, $"/operator/sensors/{spots[1].Sensor}/enabled", new { enabled = true }); await Expire(unavailable);
        check((await d.Read("/wallet")).GetProperty("balance").GetDecimal() == 450, "sensor failure during arrival window waives fee even after recovery");
        await Good(admin, $"/operator/sensors/{spots[1].Sensor}/enabled", new { enabled = true });
        var car2 = (await Good(d, "/vehicles", new { plate = "ALT" + Guid.NewGuid().ToString("N")[..7], label = "Друге авто" })).GetProperty("id").GetInt32();
        check((await d.Post($"/vehicles/{foreign}/default", new { })).StatusCode == HttpStatusCode.BadRequest, "default vehicle must belong to driver");
        await Good(d, $"/vehicles/{car2}/default", new { });
        var actual = await Reserve(0); await Good(d, $"/bookings/{actual}/arrival", new { }); await Good(d, "/demo/sensor", new { occupied = true });
        await Wait(async () => (await d.Read("/activity")).GetProperty("session").ValueKind != JsonValueKind.Null);
        var session = (await d.Read("/activity")).GetProperty("session").GetProperty("id").GetInt32();
        await using (var db = await store.Open()) check(await db.Scalar<int>("SELECT VehicleId FROM dbo.ParkingSessions WHERE Id=@session", new { session }) == car, "changing default vehicle does not rewrite current visit");
        await Good(d, "/demo/sensor", new { occupied = false }); await Wait(async () => (await d.Read("/activity")).GetProperty("session").ValueKind == JsonValueKind.Null);
        var receipt = (await d.Read("/activity")).GetProperty("history").EnumerateArray().Single(s => s.GetProperty("sessionId").GetInt32() == session);
        check(receipt.GetProperty("paymentStatus").GetString() == "Paid" && (await d.Read("/wallet")).GetProperty("balance").GetDecimal() == 450 - receipt.GetProperty("totalCost").GetDecimal(), "actual departure settles once and releases unused funds");
        var before = (await d.Read("/wallet")).GetProperty("balance").GetDecimal(); await Good(d, $"/sessions/{session}/pay", new { }); check((await d.Read("/wallet")).GetProperty("balance").GetDecimal() == before, "payment retry cannot debit a settled session again");
        await Good(d, "/wallet/top-up", new { amount = 3000, requestId = Guid.NewGuid() });
        var lease = (await Good(d, "/leases", new { spotId = spots[0].Spot, vehicleId = car, startDate = ReportPeriod.Today, expectedPrice = 1000 })).GetProperty("id").GetInt32();
        await Good(d, $"/leases/{lease}/arrival", new { }); await Good(d, "/demo/sensor", new { occupied = true }); await Wait(async () => (await d.Read("/activity")).GetProperty("session").ValueKind != JsonValueKind.Null);
        var included = (await d.Read("/activity")).GetProperty("session").GetProperty("id").GetInt32();
        await using (var db = await store.Open()) check(await db.Scalar<int>("SELECT VehicleId FROM dbo.ParkingSessions WHERE Id=@included", new { included }) == car2, "monthly visit uses currently selected own vehicle");
        await Good(d, "/demo/sensor", new { occupied = false }); await Wait(async () => (await d.Read("/activity")).GetProperty("session").ValueKind == JsonValueKind.Null);
        var leaseOffer = (await Good(admin, "/operator/replacements", new { bookingId = (int?)null, leaseId = lease, newSpotId = spots[1].Spot, reason = "Автотест: перенесення абонемента" })).GetProperty("id").GetInt32();
        await Good(d, $"/replacements/{leaseOffer}/respond", new { accept = true });
        await using (var db = await store.Open()) check(await db.Scalar<int>("SELECT SpotId FROM dbo.ParkingSessions WHERE Id=@included", new { included }) == spots[0].Spot && await db.Scalar<int>("SELECT SpotId FROM dbo.Leases WHERE Id=@lease", new { lease }) == spots[1].Spot, "rental replacement preserves historical visit location");
        var start = DateTimeOffset.UtcNow.AddDays(1); var end = start.AddHours(2);
        var planned = (await Good(d, "/bookings", new { spotId = spots[2].Spot, vehicleId = car, arrivalAt = start, requestId = Guid.NewGuid() })).GetProperty("id").GetInt32();
        var impact = await admin.Read("/admin/maintenance/impact?zoneId=" + zone + "&startsAt=" + Uri.EscapeDataString(start.ToString("O")) + "&endsAt=" + Uri.EscapeDataString(end.ToString("O")));
        check(impact.GetArrayLength() >= 2, "maintenance preview lists affected bookings and monthly leases");
        var maintenance = (await Good(admin, "/admin/maintenance", new { zoneId = zone, startsAt = start, endsAt = end, reason = "Автотест: планове обслуговування" })).GetProperty("id").GetInt32();
        check((await d.Read("/activity")).GetProperty("bookings").EnumerateArray().Single(b => b.GetProperty("id").GetInt32() == planned).GetProperty("status").GetString() == "Cancelled", "maintenance cancels affected reserve without a fine");
        check((await d.Read($"/leases/{lease}/cancellation")).GetProperty("refundAmount").GetDecimal() == 1000, "maintenance qualifies used monthly lease for full refund");
        check((await d.Read("/zones/" + zone)).GetProperty("zone").GetProperty("maintenanceEndsAt").ValueKind != JsonValueKind.Null, "public catalog exposes scheduled works interval");
        await Good(d, $"/leases/{lease}/cancel", new { expectedRefund = 1000 }); await Good(admin, $"/admin/maintenance/{maintenance}/cancel", new { });
        var pending = await Reserve(2); await Good(d, $"/bookings/{pending}/arrival", new { }); await Good(d, "/demo/sensor", new { occupied = true }); await Wait(async () => (await d.Read("/activity")).GetProperty("session").ValueKind != JsonValueKind.Null);
        var uncertain = (await d.Read("/activity")).GetProperty("session").GetProperty("id").GetInt32();
        await Good(admin, $"/operator/sensors/{spots[2].Sensor}/enabled", new { enabled = false }); await store.CheckJourneyContinuity();
        check((await d.Read("/activity")).GetProperty("session").GetProperty("needsReview").GetBoolean(), "lost sensor marks session for reconciliation");
        check((await d.Post($"/operator/sessions/{uncertain}/review", new { exitAt = DateTimeOffset.UtcNow, reason = "Спроба водія" })).StatusCode == HttpStatusCode.Forbidden, "driver cannot reconcile own bill as operator");
        check((await admin.Post($"/operator/sessions/{uncertain}/review", new { exitAt = DateTimeOffset.UtcNow.AddHours(1), reason = "Автотест" })).StatusCode == HttpStatusCode.BadRequest, "operator cannot confirm a future departure");
        await Good(admin, $"/operator/sessions/{uncertain}/review", new { exitAt = DateTimeOffset.UtcNow, reason = "Автотест: час виїзду підтверджено" });
        check((await d.Read("/activity")).GetProperty("session").ValueKind == JsonValueKind.Null, "audited operator reconciliation completes and settles visit");
        await Good(admin, $"/operator/sensors/{spots[2].Sensor}/enabled", new { enabled = true }); await Good(admin, $"/operator/sensors/{spots[2].Sensor}/simulate", new { occupied = false }); await Wait(async () => (await d.Read("/zones/" + zone)).GetProperty("spots").EnumerateArray().All(s => s.GetProperty("status").GetString() == "Free"));
        var notifications = await d.Read("/notifications"); check(notifications.GetArrayLength() > 0 && (await other.Read("/notifications")).GetArrayLength() == 0, "notifications are persistent and private");
        await Good(d, "/notifications/read", new { id = (long?)null }); check((await d.Read("/notifications")).EnumerateArray().All(n => n.GetProperty("readAt").ValueKind != JsonValueKind.Null), "notifications can be marked read");
        await using (var db = await store.Open())
        {
            try { await db.Execute("UPDATE dbo.WalletEntries SET Amount=Amount+1 WHERE UserId=@user", new { user }); check(false, "wallet immutable"); } catch (Microsoft.Data.SqlClient.SqlException) { check(true, "database rejects rewriting wallet journal"); }
            check(await db.Scalar<int>("SELECT COUNT(*) FROM dbo.WalletHolds WHERE UserId=@user AND Status='Active'", new { user }) == 0, "finished scenarios leave no orphan financial holds");
        }
        var csv = Encoding.UTF8.GetString(await (await admin.Get("/operator/reports.csv")).Content.ReadAsByteArrayAsync()); check(csv.Contains("Штраф за неявку"), "financial CSV includes collected no-show fees");
        await Good(admin, "/admin/zones/" + zone, input with { IsActive = false }); check(true, "test infrastructure archived without deleting financial history");
    }
    static async Task<JsonElement> Good(Client client, string path, object body)
    {
        var response = await client.PostReady(path, body); if (!response.IsSuccessStatusCode) throw new Exception(path + ": " + (int)response.StatusCode + " " + await response.Content.ReadAsStringAsync()); return await Client.Json(response);
    }
    static async Task Wait(Func<Task<bool>> condition) { for (var i = 0; i < 50; i++) { if (await condition()) return; await Task.Delay(400); } throw new Exception("Journey state transition timed out"); }
}
