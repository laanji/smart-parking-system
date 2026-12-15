using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Domain;
using Infrastructure;

Console.OutputEncoding = new System.Text.UTF8Encoding(false);

if (IsolatedSuite.Requested(args) && Environment.GetEnvironmentVariable("RUSH_TEST_ACTIVE") != "1") { await IsolatedSuite.Run(args); return; }
var passed = 0;
void Check(bool condition, string name) { if (!condition) throw new Exception("FAILED: " + name); Console.WriteLine("PASS " + name); passed++; }
var entry = DateTimeOffset.Parse("2026-12-08T10:00:59Z");
Check(ParkingRules.BillableMinutes(entry, entry.AddSeconds(1)) == 1, "a second across a minute boundary is one started minute");
Check(ParkingRules.BillableMinutes(entry, entry.AddSeconds(61)) == 2, "61 elapsed seconds are two started minutes");
Check(ParkingRules.Cost(entry, entry.AddSeconds(61), 40m) == 1.33m, "money uses decimal arithmetic and specified rounding");
Check(ParkingRules.Cost(entry, entry.AddHours(1), 40m) == 40m, "one hour costs the hourly rate");
Check(ParkingRules.Cost(entry, entry, 0) == 0, "zero-rate parking remains free");
Check(ParkingRules.Availability(true, true, true, true) == "Blocked", "administrative blocking takes precedence");
Check(ParkingRules.Availability(false, true, true, true) == "Occupied", "physical occupancy is distinct from a reserve");
Check(ParkingRules.Availability(false, false, false, false) == "Unknown", "stale sensor is not offered for booking");
Check(!ParkingRules.CanArrive(entry, entry), "arrival exactly at deadline is late");
try { ParkingRules.BillableMinutes(entry, entry.AddSeconds(-1)); throw new Exception("negative interval accepted"); } catch (ArgumentException) { passed++; Console.WriteLine("PASS negative duration rejected"); }
UpgradeChecks.Dates(Check);
FeatureChecks.Rules(Check);
AccessChecks.Rules(Check);
if (args.Contains("--bootstrap"))
{
    await BootstrapChecks.Run(Check);
    Console.WriteLine($"{passed} rule and clean-install checks passed.");
    return;
}

if (!args.Contains("--integration") && !args.Contains("--journey") && !args.Contains("--completion") && !args.Contains("--backup") && !args.Contains("--observability") && !args.Contains("--hardening") && !args.Contains("--model") && !args.Contains("--access") && !args.Contains("--consistency")) { Console.WriteLine($"{passed} checks passed. Add --integration to test the running local SQL-backed API."); return; }

var root = Directory.GetCurrentDirectory();
while (!Directory.Exists(Path.Combine(root, "database"))) root = Directory.GetParent(root)?.FullName ?? throw new Exception("Run from the project directory");
root = Environment.GetEnvironmentVariable("RUSH_DATA_ROOT") ?? throw new Exception("Missing isolated test root.");
IsolatedSuite.Guard(root);
var origin = args.FirstOrDefault(x => x.StartsWith("http")) ?? "http://localhost:5080";
if(args.Contains("--consistency")){await ConsistencyChecks.Run(root,origin,Check);Console.WriteLine($"{passed} rule and consistency checks passed.");return;}
if(args.Contains("--access")){await AccessChecks.Run(root,origin,Check);Console.WriteLine($"{passed} rule and parking access checks passed.");return;}
if(args.Contains("--model")){await ModelChecks.Run(root,origin,Check);Console.WriteLine($"{passed} rule and data-model checks passed.");return;}
if(args.Contains("--hardening")){await HardeningChecks.Run(root,origin,Check);Console.WriteLine($"{passed} rule and hardening checks passed.");return;}
if(args.Contains("--observability")){await ObservabilityChecks.Run(root,origin,Check);Console.WriteLine($"{passed} rule and observability checks passed.");return;}
if(args.Contains("--backup")){await BackupChecks.Run(root,Check);Console.WriteLine($"{passed} rule and restore checks passed.");return;}
if(args.Contains("--completion")){await CompletionChecks.Run(root,origin,Check);Console.WriteLine($"{passed} rule and completion checks passed.");return;}
if (args.Contains("--journey")) { await JourneyChecks.Run(root, origin, Check); Console.WriteLine($"{passed} rule and journey checks passed."); return; }
var anonymous = new Client(origin);
Check((await anonymous.Get("/activity")).StatusCode == HttpStatusCode.Unauthorized, "anonymous user cannot read trips");
Check((await anonymous.RawPost("/auth/register", new { firstName="Автотест",lastName="Перевірка", email = "no-csrf@example.test", password = "TestPassword123" })).StatusCode == HttpStatusCode.BadRequest, "mutation requires CSRF token");
var filtered = await anonymous.Read("/zones?maxRate=25");
Check(filtered.EnumerateArray().All(z => z.GetProperty("hourlyRate").GetDecimal() <= 25), "price filtering runs against database data");
Check((await anonymous.Get("/zones?lat=91&lng=30")).StatusCode == HttpStatusCode.BadRequest, "invalid coordinates rejected");
Check((await anonymous.Read("/zones?q=%27%20OR%201%3D1--")).GetArrayLength() == 0, "search input remains data, not SQL");

var clients = new List<Client>(); var accounts = new List<(string Email, string Password, int User, int Vehicle)>();
for (var i = 0; i < 3; i++)
{
    var c = new Client(origin); await c.Csrf();
    var email = "api-" + Guid.NewGuid().ToString("N") + "@parking.test"; var password = "Local-Test-2026-A1";
    Check((await c.Post("/auth/register", new { firstName="Автотест",lastName="Перевірка", email, password, role = "Administrator" })).IsSuccessStatusCode, "register test driver " + i);
    await c.Csrf();
    var me = await c.Read("/me"); var user = me.GetProperty("user");
    Check(user.GetProperty("roles").EnumerateArray().Select(x => x.GetString()).SequenceEqual(new[] { "Driver" }), "registration cannot choose a privileged role " + i);
    var v = await c.Post("/vehicles", new { plate = "TEST" + i + Guid.NewGuid().ToString("N")[..5], label = "Автотест" });
    var vehicle = (await Client.Json(v)).GetProperty("id").GetInt32();
    await c.PostReady("/wallet/top-up", new { amount = 10000, requestId = Guid.NewGuid() });
    clients.Add(c); accounts.Add((email, password, user.GetProperty("id").GetInt32(), vehicle));
}
var zones = await clients[0].Read("/zones");
var zoneId = zones.EnumerateArray().Last(z => z.GetProperty("freeSpots").GetInt32() >= 3).GetProperty("id").GetInt32();
var detail = await clients[0].Read("/zones/" + zoneId);
var spots = detail.GetProperty("spots").EnumerateArray().Where(s => s.GetProperty("status").GetString() == "Free").Select(s => s.GetProperty("id").GetInt32()).Take(3).ToArray();
Check((await clients[0].Post("/bookings", new { spotId = spots[0], vehicleId = accounts[1].Vehicle })).StatusCode == HttpStatusCode.BadRequest, "cannot book with another user's car");
var attempts = await Task.WhenAll(clients.Select((c, i) => c.Post("/bookings", new { spotId = spots[0], vehicleId = accounts[i].Vehicle })));
Check(attempts.Count(r => r.IsSuccessStatusCode) == 1 && attempts.Count(r => r.StatusCode == HttpStatusCode.Conflict) == 2, "concurrent requests produce exactly one reservation");
var winner = Array.FindIndex(attempts, r => r.IsSuccessStatusCode); var owner = clients[winner]; var other = clients[(winner + 1) % 3]; var booking = (await Client.Json(attempts[winner])).GetProperty("id").GetInt32();
Check((await other.Post("/bookings/" + booking + "/cancel", new { })).StatusCode == HttpStatusCode.NotFound, "changing booking ID does not expose another user's reserve");
Check((await owner.Post("/bookings", new { spotId = spots[1], vehicleId = accounts[winner].Vehicle })).StatusCode == HttpStatusCode.Conflict, "one active reservation per driver");
Check((await owner.Post("/bookings/" + booking + "/arrival", new { })).IsSuccessStatusCode, "owner confirms arrival");
Check((await owner.Post("/demo/sensor", new { occupied = true })).IsSuccessStatusCode, "own demo sensor accepts arrival");
var early = await owner.Read("/activity");
Check(early.GetProperty("session").ValueKind == JsonValueKind.Null, "raw signal does not skip five-second debounce");
var active = await Wait(owner, a => a.GetProperty("session").ValueKind != JsonValueKind.Null);
var s = active.GetProperty("session"); var sessionId = s.GetProperty("id").GetInt32(); var frozen = s.GetProperty("hourlyRate").GetDecimal();
Check((await owner.Post("/bookings", new { spotId = spots[1], vehicleId = accounts[winner].Vehicle })).StatusCode == HttpStatusCode.Conflict, "cannot book while an existing session is open");
Check((await owner.Post("/sessions/" + sessionId + "/pay", new { amount = 0 })).StatusCode == HttpStatusCode.Conflict, "open session cannot be paid");
Check((await other.Post("/sessions/" + sessionId + "/pay", new { })).StatusCode == HttpStatusCode.NotFound, "another user's session cannot be paid or read by guessing ID");

var adminLine = File.ReadAllLines(Path.Combine(root, ".local", "demo-credentials.txt")).Single(x => x.StartsWith("Administrator:"));
var login = adminLine[(adminLine.IndexOf(':') + 1)..].Split('|', StringSplitOptions.TrimEntries);
var admin = new Client(origin); await admin.Csrf(); Check((await admin.Post("/auth/login", new { email = login[0], password = login[1] })).IsSuccessStatusCode, "administrator login");
await admin.Csrf();
Check((await other.Get("/operator/overview")).StatusCode == HttpStatusCode.Forbidden, "driver cannot access operator endpoint");
Check((await admin.Post("/admin/zones/" + zoneId + "/tariff", new { rate = frozen + 1 })).IsSuccessStatusCode, "new tariff version created");
Check((await owner.Read("/activity")).GetProperty("session").GetProperty("hourlyRate").GetDecimal() == frozen, "open session retains original tariff");
await admin.Post("/admin/zones/" + zoneId + "/tariff", new { rate = frozen });
await admin.Post("/operator/spots/" + spots[0] + "/block", new { blocked = true, reason = "Автотест" });
Check((await owner.Read("/activity")).GetProperty("session").GetProperty("id").GetInt32() == sessionId, "blocking does not destroy an ongoing session");
await admin.Post("/operator/spots/" + spots[0] + "/block", new { blocked = false, reason = "" });
Check((await owner.Read("/zones/" + zoneId)).GetProperty("spots").EnumerateArray().Single(x => x.GetProperty("id").GetInt32() == spots[0]).GetProperty("status").GetString() == "Occupied", "unblocking does not incorrectly free an occupied spot");
var overview = await admin.Read("/operator/overview");
var sensor = overview.GetProperty("sensors").EnumerateArray().Single(x => x.GetProperty("id").GetInt32() == spots[0]).GetProperty("sensorId").GetInt32();
var key = File.ReadAllText(Path.Combine(root, ".local", "sensor-key.txt")).Trim();
var eventId = Guid.NewGuid(); var sequence = DateTime.UtcNow.Ticks;
var packet = new { sensorId = sensor, eventId, sequence, occupied = true, battery = 95 };
Check((await anonymous.Telemetry(packet, "invalid")).StatusCode == HttpStatusCode.Unauthorized, "sensor ingress requires its own key");
Check((await Client.Json(await anonymous.Telemetry(packet, key))).GetProperty("accepted").GetBoolean(), "valid packet accepted");
Check(!(await Client.Json(await anonymous.Telemetry(packet, key))).GetProperty("accepted").GetBoolean(), "duplicate event is idempotent");
Check(!(await Client.Json(await anonymous.Telemetry(new { sensorId = sensor, eventId = Guid.NewGuid(), sequence = sequence - 1, occupied = false, battery = 95 }, key))).GetProperty("accepted").GetBoolean(), "out-of-order signal cannot overwrite latest state");
(await owner.Post("/demo/sensor", new { occupied = false })).EnsureSuccessStatusCode();
var ended = await Wait(owner, a => a.GetProperty("session").ValueKind == JsonValueKind.Null && a.GetProperty("history").EnumerateArray().Any(x => x.GetProperty("sessionId").GetInt32() == sessionId));
var receipt = ended.GetProperty("history").EnumerateArray().Single(x => x.GetProperty("sessionId").GetInt32() == sessionId);
Check(receipt.GetProperty("hourlyRate").GetDecimal() == frozen, "closed receipt retains agreed rate");
var payments = await Task.WhenAll(owner.Post("/sessions/" + sessionId + "/pay", new { amount = 0 }), owner.Post("/sessions/" + sessionId + "/pay", new { amount = -100 }));
var p1 = await Client.Json(payments[0]); var p2 = await Client.Json(payments[1]);
Check(payments.All(x => x.IsSuccessStatusCode) && p1.GetProperty("reference").GetString() == p2.GetProperty("reference").GetString(), "repeated payment requests create one payment");
Check(p1.GetProperty("amount").GetDecimal() == receipt.GetProperty("totalCost").GetDecimal(), "client-supplied amount is ignored");

var reservation = await Client.Json(await owner.Post("/bookings", new { spotId = spots[1], vehicleId = accounts[winner].Vehicle }));
var reserveId = reservation.GetProperty("id").GetInt32();
var config = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "src", "Web", "appsettings.json")));
var sql = new SqlStore(config.RootElement.GetProperty("ConnectionStrings").GetProperty("Database").GetString()!);
await using (var db = await sql.Open())
{
    await db.Execute("UPDATE dbo.Bookings SET CreatedAt=DATEADD(MINUTE,-16,SYSUTCDATETIME()),ScheduledAt=DATEADD(MINUTE,-16,SYSUTCDATETIME()),ExpiresAt=DATEADD(SECOND,-1,SYSUTCDATETIME()) WHERE Id=@id AND UserId=@user", new { id = reserveId, user = accounts[winner].User });
}
var expired = await Wait(owner, a => a.GetProperty("bookings").EnumerateArray().Any(b => b.GetProperty("id").GetInt32() == reserveId && b.GetProperty("status").GetString() == "Expired"));
Check(expired.GetProperty("booking").ValueKind == JsonValueKind.Null, "server expires reservation without browser timer");
var next = await Client.Json(await owner.Post("/bookings", new { spotId = spots[1], vehicleId = accounts[winner].Vehicle }));
Check((await owner.Post("/bookings/" + next.GetProperty("id").GetInt32() + "/cancel", new { })).IsSuccessStatusCode, "cancelled reservation releases the spot");
await UpgradeChecks.Run(admin, clients[0], sql, accounts[0].User, accounts[0].Vehicle, accounts[1].Vehicle, Check);
await FeatureChecks.Run(admin, clients[0], clients[1], sql, accounts[0].User, accounts[0].Vehicle, accounts[1].Vehicle, Check);
Console.WriteLine($"{passed} checks passed. Integration fixtures remain labelled Автотест.");
static async Task<JsonElement> Wait(Client client, Func<JsonElement, bool> test)
{
    for (var i = 0; i < 30; i++) { var a = await client.Read("/activity"); if (test(a)) return a; await Task.Delay(500); }
    throw new Exception("State transition timed out");
}
sealed class Client
{
    readonly HttpClient http; string token = "";
    public Client(string origin) { http = new(new HttpClientHandler { CookieContainer = new CookieContainer() }) { BaseAddress = new Uri(origin + "/api/") }; }
    public Task<HttpResponseMessage> Get(string path) => http.GetAsync(path.TrimStart('/'));
    public async Task<JsonElement> Read(string path) { var r = await Get(path); r.EnsureSuccessStatusCode(); return await Json(r); }
    public async Task Csrf() => token = (await Read("/csrf")).GetProperty("token").GetString()!;
    public async Task<HttpResponseMessage> Post(string path, object value) { using var req = new HttpRequestMessage(HttpMethod.Post, path.TrimStart('/')) { Content = JsonContent.Create(value) }; req.Headers.Add("X-CSRF", token); var response=await http.SendAsync(req);
        // Legacy fixture calls wait for the controller; AccessChecks tests the asynchronous /open API explicitly.
        if(response.IsSuccessStatusCode&&path.EndsWith("/arrival"))
        {for(var i=0;i<50;i++){var access=await Read("/access");var commands=access.GetProperty("commands");if(commands.GetArrayLength()>0){var status=commands[0].GetProperty("status").GetString();if(status=="Executed")break;if(status is "Failed" or "TimedOut")throw new Exception("Fixture barrier opening failed: "+commands[0]);}await Task.Delay(250);}}
        if(response.IsSuccessStatusCode&&path.EndsWith("/arrival/revoke"))
        {var id=int.Parse(path.Split('/')[2]);for(var i=0;i<30;i++){var leases=await Read("/leases");if(leases.EnumerateArray().Single(l=>l.GetProperty("id").GetInt32()==id).GetProperty("barrierState").GetString()=="Raised")break;await Task.Delay(250);}}
        return response; }
    private readonly SemaphoreSlim readinessLock=new(1,1);
    public async Task<HttpResponseMessage> PostReady(string path,object value)
    {
        if(path is "/wallet/top-up" or "/bookings" or "/leases")
        {await readinessLock.WaitAsync();try{await AccessChecks.Prepare(this);}finally{readinessLock.Release();}}
        return await Post(path,value);
    }
    public Task<HttpResponseMessage> RawPost(string path, object value) => http.PostAsJsonAsync(path.TrimStart('/'), value);
    public async Task<HttpResponseMessage> Telemetry(object value, string key) { using var req = new HttpRequestMessage(HttpMethod.Post, "telemetry") { Content = JsonContent.Create(value) }; req.Headers.Add("X-Sensor-Key", key); return await http.SendAsync(req); }
    public static async Task<JsonElement> Json(HttpResponseMessage response) => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
}
