using System.Net;
using System.Text.Json;
using Domain;
using Infrastructure;
using Microsoft.Data.SqlClient;

static class HardeningChecks
{
    public static async Task Run(string root,string origin,Action<bool,string> check)
    {
        IsolatedSuite.Guard(root);
        var cs=JsonDocument.Parse(File.ReadAllText(Path.Combine(root,"src/Web/appsettings.json"))).RootElement.GetProperty("ConnectionStrings").GetProperty("Database").GetString()!;
        var store=new SqlStore(cs);await using var db=await store.Open();
        async Task<Client> Login(string role){var l=File.ReadAllLines(Path.Combine(root,".local/demo-credentials.txt")).Single(x=>x.StartsWith(role+":"));var a=l[(l.IndexOf(':')+1)..].Split('|',StringSplitOptions.TrimEntries);var c=new Client(origin);await c.Csrf();await Good(c,"/auth/login",new{email=a[0],password=a[1]});await c.Csrf();return c;}
        var admin=await Login("Administrator");var op=await Login("Operator");
        async Task<(Client C,int User,string Email)> Driver(){var c=new Client(origin);await c.Csrf();var email="hardening-"+Guid.NewGuid().ToString("N")+"@parking.test";await Good(c,"/auth/register",new{firstName="Автотест",lastName="Перевірка",email,password="Hardening-Test-2026-A1"});await c.Csrf();return(c,(await c.Read("/me")).GetProperty("user").GetProperty("id").GetInt32(),email);}
        var (d,user,email)=await Driver();var(other,otherUser,otherEmail)=await Driver();var(third,thirdUser,thirdEmail)=await Driver();
        var car=(await Good(d,"/vehicles",new{plate="АА 1234 ВВ",label="Власне авто"})).GetProperty("id").GetInt32();
        check((await d.Read("/profile")).GetProperty("vehicles")[0].GetProperty("plate").GetString()=="AA1234BB","physical vehicle identity normalizes Cyrillic lookalikes, spaces and case");
        check((await other.Post("/vehicles",new{plate="AA-1234-BB",label="Спроба дубля"})).StatusCode==HttpStatusCode.Conflict,"another account cannot create a duplicate physical vehicle or gain access implicitly");
        var invitation=(await Good(d,$"/vehicles/{car}/invite",new{email=otherEmail})).GetProperty("id").GetInt32();
        check((await third.Post($"/vehicles/invitations/{invitation}/respond",new{accept=true})).StatusCode==HttpStatusCode.NotFound,"vehicle invitation is restricted to its recipient");
        await Good(other,$"/vehicles/invitations/{invitation}/respond",new{accept=true});await Good(other,$"/vehicles/invitations/{invitation}/respond",new{accept=true});
        var shared=(await other.Read("/profile")).GetProperty("vehicles")[0];
        check(shared.GetProperty("id").GetInt32()==car&&shared.GetProperty("accessRole").GetString()=="Member","shared accounts reference the same physical vehicle through separate access rows");
        check((await other.Post($"/vehicles/{car}/invite",new{email=thirdEmail})).StatusCode==HttpStatusCode.Forbidden,"a member cannot share the vehicle on behalf of its owner");
        var ownOther=(await Good(other,"/vehicles",new{plate="HB"+Guid.NewGuid().ToString("N")[..8],label="Інше авто"})).GetProperty("id").GetInt32();
        await Good(d,"/wallet/top-up",new{amount=2000,requestId=Guid.NewGuid()});await Good(other,"/wallet/top-up",new{amount=2000,requestId=Guid.NewGuid()});
        var zone=(await Good(admin,"/admin/zones",new ZoneInput("Автотест надійності "+Guid.NewGuid().ToString("N")[..8],"Тестова адреса","Тест","Виправлення крайових сценаріїв",50.46,30.51,false,true,40,1,1000))).GetProperty("id").GetInt32();
        var slots=new List<(int Spot,int Sensor)>();foreach(var number in new[]{"R01","R02","R03"}){var spot=(await Good(admin,$"/admin/zones/{zone}/spots",new SpotInput(number,"Standard"))).GetProperty("id").GetInt32();var sensor=(await Good(admin,$"/admin/spots/{spot}/sensor",new SensorInput("HARDEN-"+Guid.NewGuid().ToString("N")[..8]))).GetProperty("id").GetInt32();await Good(admin,$"/operator/sensors/{sensor}/simulate",new{occupied=false});slots.Add((spot,sensor));}
        await Wait(async()=>(await d.Read("/zones/"+zone)).GetProperty("spots").EnumerateArray().All(s=>s.GetProperty("status").GetString()=="Free"));
        var at=DateTimeOffset.UtcNow.AddDays(2);var planned=(await Good(d,"/bookings",new{spotId=slots[0].Spot,vehicleId=car,arrivalAt=at,requestId=Guid.NewGuid()})).GetProperty("id").GetInt32();
        check((await other.Post("/bookings",new{spotId=slots[1].Spot,vehicleId=car,arrivalAt=at,requestId=Guid.NewGuid()})).StatusCode==HttpStatusCode.Conflict,"one shared physical vehicle cannot reserve overlapping arrival windows across accounts");
        await Good(d,$"/bookings/{planned}/cancel",new{});
        var memberBooking=(await Good(other,"/bookings",new{spotId=slots[0].Spot,vehicleId=car,arrivalAt=at,requestId=Guid.NewGuid()})).GetProperty("id").GetInt32();
        check((await d.Post($"/vehicles/{car}/access/{otherUser}/revoke",new{})).StatusCode==HttpStatusCode.Conflict,"shared access cannot be revoked during that user's active booking");
        await Good(other,$"/bookings/{memberBooking}/cancel",new{});await Good(d,$"/vehicles/{car}/access/{otherUser}/revoke",new{});
        check((await other.Post("/vehicles",new{plate="AA1234BB",label="Спроба відновлення"})).StatusCode==HttpStatusCode.Conflict,"revoked access cannot be restored by re-adding the plate");
        check(await db.Scalar<int>("SELECT COUNT(*) FROM dbo.Vehicles WHERE Plate='AA1234BB'")==1&&await db.Scalar<int>("SELECT COUNT(*) FROM dbo.VehicleAccess WHERE VehicleId=@car",new{car})==2,"revocation preserves access and financial history without duplicating physical identity");

        async Task<int> Book(int index=0){return(await Good(d,"/bookings",new{spotId=slots[index].Spot,vehicleId=car,requestId=Guid.NewGuid()})).GetProperty("id").GetInt32();}
        var booking=await Book();await Good(d,$"/bookings/{booking}/arrival",new{});await Good(d,"/demo/sensor",new{occupied=true});
        var physicalAt=await db.Scalar<DateTime>("SELECT PendingSince FROM dbo.Sensors WHERE Id=@sensor",new{sensor=slots[0].Sensor});
        await db.Execute("UPDATE dbo.Sensors SET PendingSince=DATEADD(MINUTE,1,SYSUTCDATETIME()) WHERE Id=@sensor",new{sensor=slots[0].Sensor});
        check((await d.Post($"/bookings/{booking}/cancel",new{})).StatusCode==HttpStatusCode.Conflict,"free cancellation is rejected after confirmed arrival and raw physical presence");
        var review=(await Good(d,"/identity-reviews",new{bookingId=booking,sessionId=(int?)null,reason="Під час заїзду з’явилося інше авто"})).GetProperty("id").GetInt32();
        check((await Good(d,"/identity-reviews",new{bookingId=booking,sessionId=(int?)null,reason="Повторний запит"})).GetProperty("id").GetInt32()==review,"pre-stabilization review requests are idempotent");
        await db.Execute("UPDATE dbo.Sensors SET PendingSince=@physicalAt WHERE Id=@sensor",new{physicalAt,sensor=slots[0].Sensor});
        await Wait(async()=>(await d.Read("/activity")).GetProperty("session").ValueKind!=JsonValueKind.Null);
        var session=(await d.Read("/activity")).GetProperty("session").GetProperty("id").GetInt32();
        check(await db.Scalar<int>("SELECT COUNT(*) FROM dbo.ParkingSessions WHERE Id=@session AND BookingId=@booking AND UserId=@user AND IdentityState='Disputed'",new{session,booking,user})==1,"entry keeps its booking/user link and carries pre-entry dispute into the physical session");
        var balance=(await d.Read("/wallet")).GetProperty("balance").GetDecimal();await Good(d,"/demo/sensor",new{occupied=false});await Wait(async()=>(await d.Read("/activity")).GetProperty("session").ValueKind==JsonValueKind.Null);
        check((await d.Read("/wallet")).GetProperty("balance").GetDecimal()==balance&&await db.Scalar<int>("SELECT COUNT(*) FROM dbo.SessionReceipts WHERE SessionId=@session",new{session})==0,"departure during a dispute does not perform final charging");
        check((await other.Post("/identity-reviews",new{bookingId=(int?)null,sessionId=session,reason="Спроба чужого звернення"})).StatusCode==HttpStatusCode.NotFound,"another driver cannot dispute someone else's parking session");
        await Good(op,$"/operator/identity-reviews/{review}/resolve",new{outcome="Confirmed",reason="Підтверджено за журналом і поясненням водія",newUserId=(int?)null,newVehicleId=(int?)null});
        var paid=await db.Scalar<decimal>("SELECT Amount FROM dbo.SessionReceipts WHERE SessionId=@session",new{session});check(paid>0&&(await d.Read("/wallet")).GetProperty("balance").GetDecimal()==balance-paid,"confirmed responsibility settles the actual completed stay once");
        var refundCase=(await Good(d,"/identity-reviews",new{bookingId=(int?)null,sessionId=session,reason="Після оплати виявлено помилкову прив’язку"})).GetProperty("id").GetInt32();
        check((await op.Post($"/operator/identity-reviews/{refundCase}/resolve",new{outcome="Released",reason="Підтверджена помилка",newUserId=(int?)null,newVehicleId=(int?)null})).StatusCode==HttpStatusCode.Forbidden,"operator cannot refund already collected session funds");
        var refunds=await Task.WhenAll(admin.Post($"/operator/identity-reviews/{refundCase}/resolve",new{outcome="Released",reason="Підтверджена помилкова ідентифікація",newUserId=(int?)null,newVehicleId=(int?)null}),admin.Post($"/operator/identity-reviews/{refundCase}/resolve",new{outcome="Released",reason="Підтверджена помилкова ідентифікація",newUserId=(int?)null,newVehicleId=(int?)null}));
        check(refunds.All(r=>r.IsSuccessStatusCode)&&(await d.Read("/wallet")).GetProperty("balance").GetDecimal()==balance,"concurrent administrator approval returns collected session funds exactly once");
        check(await db.Scalar<int>("SELECT COUNT(*) FROM dbo.WalletEntries WHERE SessionId=@session AND Kind='SessionDebit'",new{session})==1&&await db.Scalar<int>("SELECT COUNT(*) FROM dbo.WalletEntries WHERE SessionId=@session AND Kind='SessionRefund'",new{session})==1,"original debit, receipt and compensating refund remain in financial history");
        check((await d.Read("/activity")).GetProperty("history").EnumerateArray().Single(s=>s.GetProperty("sessionId").GetInt32()==session).GetProperty("paymentStatus").GetString()=="Refunded","driver receipt clearly shows refunded attribution");

        booking=await Book(1);await Good(d,$"/bookings/{booking}/arrival",new{});await Good(d,"/demo/sensor",new{occupied=true});await Wait(async()=>(await d.Read("/activity")).GetProperty("session").ValueKind!=JsonValueKind.Null);session=(await d.Read("/activity")).GetProperty("session").GetProperty("id").GetInt32();
        review=(await Good(d,"/identity-reviews",new{bookingId=(int?)null,sessionId=session,reason="Оператор встановив іншого фактичного водія"})).GetProperty("id").GetInt32();
        await Good(op,$"/operator/identity-reviews/{review}/resolve",new{outcome="Reassigned",reason="Перевірено авто і згоду на запропоновану прив’язку",newUserId=otherUser,newVehicleId=ownOther});
        var assigned=(await other.Read("/activity")).GetProperty("pendingIdentity")[0].GetProperty("id").GetInt32();
        check(await db.Scalar<bool>("SELECT BillingWaived FROM dbo.ParkingSessions WHERE Id=@session",new{session})&&await db.Scalar<int>("SELECT ReplacesSessionId FROM dbo.ParkingSessions WHERE Id=@assigned",new{assigned})==session,"reassignment appends a corrective session instead of rewriting original identity");
        check((await d.Post($"/sessions/{assigned}/identity/confirm",new{})).StatusCode==HttpStatusCode.NotFound,"only proposed driver can consent to reassigned liability");
        var otherBalance=(await other.Read("/wallet")).GetProperty("balance").GetDecimal();await Good(other,"/demo/sensor",new{occupied=false});await Wait(async()=>(await other.Read("/activity")).GetProperty("session").ValueKind==JsonValueKind.Null);
        check((await other.Read("/wallet")).GetProperty("balance").GetDecimal()==otherBalance,"reassigned completed stay is not charged before recipient consent");
        await Good(other,$"/sessions/{assigned}/identity/confirm",new{});await Good(other,$"/sessions/{assigned}/identity/confirm",new{});
        check(await db.Scalar<int>("SELECT COUNT(*) FROM dbo.SessionReceipts WHERE SessionId=@assigned",new{assigned})==1,"recipient consent settles a completed reassignment idempotently");
        await Good(admin,$"/operator/sensors/{slots[2].Sensor}/simulate",new{occupied=true});await Wait(async()=>await db.Scalar<int>("SELECT COUNT(*) FROM dbo.ParkingSessions WHERE SpotId=@spot AND ExitAt IS NULL AND UserId IS NULL",new{spot=slots[2].Spot})==1);
        var anonymous=await db.Scalar<int>("SELECT Id FROM dbo.ParkingSessions WHERE SpotId=@spot AND ExitAt IS NULL",new{spot=slots[2].Spot});
        await Good(op,$"/operator/sessions/{anonymous}/assign",new{userId=otherUser,vehicleId=ownOther,reason="Встановлено водія невідомого заїзду"});
        assigned=(await other.Read("/activity")).GetProperty("pendingIdentity")[0].GetProperty("id").GetInt32();await Good(other,$"/sessions/{assigned}/identity/confirm",new{});await Good(other,"/demo/sensor",new{occupied=false});await Wait(async()=>(await other.Read("/activity")).GetProperty("session").ValueKind==JsonValueKind.Null);
        check(await db.Scalar<int>("SELECT COUNT(*) FROM dbo.ParkingSessions WHERE Id=@assigned AND ManualIdentified=1 AND IdentityState='Confirmed' AND ReplacesSessionId=@anonymous",new{assigned,anonymous})==1,"operator can identify an anonymous arrival with explicit driver consent");

        // Enter the precheck window only after establishing the physical risk. Otherwise the
        // independent background worker may correctly record Available before the test signal.
        var precheckBooking=(await Good(d,"/bookings",new{spotId=slots[0].Spot,vehicleId=car,arrivalAt=DateTimeOffset.UtcNow.AddMinutes(20),requestId=Guid.NewGuid()})).GetProperty("id").GetInt32();
        await Good(admin,$"/operator/sensors/{slots[0].Sensor}/simulate",new{occupied=true});
        await db.Execute("UPDATE dbo.Bookings SET ScheduledAt=DATEADD(MINUTE,-10,ScheduledAt),ExpiresAt=DATEADD(MINUTE,-10,ExpiresAt) WHERE Id=@precheckBooking",new{precheckBooking});
        await store.CheckUpcomingBookings();await store.CheckUpcomingBookings();
        check(await db.Scalar<int>("SELECT COUNT(*) FROM dbo.BookingAvailabilityChecks WHERE BookingId=@precheckBooking AND Result='Risk'",new{precheckBooking})==1,"pre-arrival risk check is persistent and not duplicated by worker retry");
        check((await d.Read("/notifications")).EnumerateArray().Any(n=>n.GetProperty("message").GetString()!.Contains("попереднім авто")),"driver is warned about occupied place before arrival");await Good(d,$"/bookings/{precheckBooking}/cancel",new{});
        var period=ReportPeriod.Create(ReportPeriod.Today,ReportPeriod.Today);
        var report=(await admin.Read($"/operator/reports?from={period.From:yyyy-MM-dd}&to={period.To:yyyy-MM-dd}")).GetProperty("zones").EnumerateArray().Single(z=>z.GetProperty("id").GetInt32()==zone);
        var assessed=await db.Scalar<decimal>("SELECT COALESCE(SUM(ps.TotalCost),0) FROM dbo.ParkingSessions ps JOIN dbo.Spots s ON s.Id=ps.SpotId WHERE s.ZoneId=@zone AND ps.ExitAt>=@start AND ps.ExitAt<@end AND ps.UserId IS NOT NULL AND ps.NeedsReview=0 AND ps.BillingWaived=0 AND ps.IdentityState='Confirmed'",new{zone,start=period.StartUtc,end=period.EndUtc});
        check(report.GetProperty("assessed").GetDecimal()==assessed,"reports exclude waived and disputed attribution from assessed charges");
        var superseded=await db.Query("SELECT ps.ReplacesSessionId Id FROM dbo.ParkingSessions ps JOIN dbo.Spots s ON s.Id=ps.SpotId WHERE s.ZoneId=@zone AND ps.ReplacesSessionId IS NOT NULL",new{zone});
        var events=await store.ReportEvents(period);
        check(superseded.Count>0&&!events.Any(e=>e.Text("EventType")=="Entry"&&e["SessionId"]!=null&&superseded.Any(r=>r.Int("Id")==e.Int("SessionId"))),"financial CSV does not count a corrective attribution as another physical arrival");
        var runtimeKey=File.ReadAllText(Path.Combine(root,".local/runtime-db-key.txt")).Trim();await using var restricted=await new SqlStore(cs,runtimeKey).Open();
        check(await restricted.Scalar<string>("SELECT USER_NAME()") =="rush_runtime","HTTP and worker database operations use a separate restricted application role");
        try{await restricted.Execute("UPDATE dbo.AuditLog SET Detail=N'Зміна' WHERE Id=(SELECT MIN(Id) FROM dbo.AuditLog)");check(false,"runtime audit update denied");}catch(SqlException){check(true,"runtime database principal cannot rewrite audit log");}
        try{await restricted.Execute("CREATE TABLE dbo.ForbiddenDdl(Id int)");check(false,"runtime DDL denied");}catch(SqlException){check(true,"runtime database principal cannot create schema objects");}
        try{await db.Execute("DELETE dbo.AuditLog WHERE Id=(SELECT MIN(Id) FROM dbo.AuditLog)");check(false,"audit delete guarded");}catch(SqlException){check(true,"audit guard also blocks ordinary direct privileged DML");}
        try{await db.Execute("INSERT dbo.Vehicles(Plate) VALUES('invalid plate')");check(false,"canonical identity guard");}catch(SqlException e)when(e.Number==547){check(true,"SQL rejects an unnormalized vehicle number");}
        await HardeningRecoveryChecks.Run(root,cs,check);
        await AuthCookieChecks.Run(root,origin,check);
    }
    internal static async Task<JsonElement> Good(Client c,string path,object body){var r=await c.PostReady(path,body);if(!r.IsSuccessStatusCode)throw new Exception(path+" "+r.StatusCode+" "+await r.Content.ReadAsStringAsync());return await Client.Json(r);}
    private static async Task Wait(Func<Task<bool>> condition){for(var i=0;i<50;i++){if(await condition())return;await Task.Delay(400);}throw new Exception("Hardening transition timed out.");}
}
