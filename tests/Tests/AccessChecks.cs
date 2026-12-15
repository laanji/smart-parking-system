using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Domain;
using Infrastructure;

static class AccessChecks
{
    public static void Rules(Action<bool,string> check)
    {
        var entry=DateTimeOffset.Parse("2026-12-12T10:00:00Z");
        var normal=IntervalBilling.Calculate(entry,entry.AddMinutes(194),60,null);
        check(normal.RegularMinutes==194 && normal.TotalCost==194,"12:00–15:14 open-ended stay costs 194 minutes at 60/hour");
        var late=IntervalBilling.Calculate(entry,entry.AddMinutes(194),60,entry.AddHours(3));
        check(late.RegularMinutes==180 && late.OvertimeMinutes==14 && late.RegularCost==180 && late.OvertimeCost==56 && late.TotalCost==236,"180 ordinary and 14 overtime minutes cost 236 at multiplier four");
        check(IntervalBilling.Calculate(entry,entry.AddHours(3),60,entry.AddHours(3)).OvertimeMinutes==0,"exact departure deadline has no overtime");
        check(IntervalBilling.Calculate(entry,entry.AddHours(3).AddSeconds(1),60,entry.AddHours(3)).OvertimeMinutes==1,"one overdue second starts one overtime minute");
        var precise=entry.AddTicks(1234567);
        check(IntervalBilling.Calculate(precise,precise.AddMinutes(194),60,precise.AddMinutes(180)).TotalCost==236,"transport precision cannot add a minute at a database timestamp boundary");
        check(IntervalBilling.Calculate(entry,entry.AddMinutes(194),60,entry.AddHours(3),true).TotalCost==56,"monthly coverage is free until its deadline, then multiplier four");
        check(IntervalBilling.Calculate(entry,entry,60,null).TotalCost==1,"zero-duration ordinary stay charges one started minute");
        check(IntervalBilling.Calculate(entry,entry.AddHours(5),0,entry.AddHours(1)).TotalCost==0,"zero tariff stays zero during overtime");
        var edge=entry.AddSeconds(59);
        var single=IntervalBilling.Calculate(edge,edge.AddSeconds(2),60,edge.AddSeconds(1));
        check(single.BillableMinutes==1&&single.TotalCost==1,"two seconds across tariff boundary are one ordinary started minute");
        check(IntervalBilling.Calculate(edge,edge.AddSeconds(2),60,edge.AddSeconds(1),false,false).TotalCost==5,"legacy policy remains reproducible for historical receipts");
        check(IntervalBilling.Calculate(edge,edge.AddSeconds(61),60,edge.AddSeconds(1)).TotalCost==5,"next minute after boundary uses multiplier four");
        try{IntervalBilling.End(entry.AddHours(1),null,true,entry);check(false,"future open-ended booking rejected");}catch(BusinessException){check(true,"future open-ended booking rejected");}
        try{IntervalBilling.Calculate(entry,entry.AddSeconds(-1),60,null);check(false,"negative duration rejected");}catch(ArgumentException){check(true,"negative duration rejected");}
    }

    public static async Task Prepare(Client c)
    {
        var ready=await c.Read("/account/readiness");
        if(!ready.GetProperty("emailVerified").GetBoolean())
        {
            var send=await c.Post("/account/verification/send",new{});
            if(!send.IsSuccessStatusCode && send.StatusCode!=HttpStatusCode.Conflict)throw new Exception(await send.Content.ReadAsStringAsync());
            var letter=await c.Read("/account/verification/message");
            (await c.Post("/account/verification/confirm",new{token=letter.GetProperty("token").GetString()})).EnsureSuccessStatusCode();
        }
        ready=await c.Read("/account/readiness");
        if(ready.GetProperty("methods").GetArrayLength()==0)(await c.Post("/account/payment-methods/demo",new{scenario="Success",requestId=Guid.NewGuid()})).EnsureSuccessStatusCode();
    }

    public static async Task Run(string root,string origin,Action<bool,string> check)
    {
        var config=JsonDocument.Parse(File.ReadAllText(Path.Combine(root,"src/Web/appsettings.json")));
        var store=new SqlStore(config.RootElement.GetProperty("ConnectionStrings").GetProperty("Database").GetString()!);
        await using var db=await store.Open();
        var guest=new Client(origin);check((await guest.Get("/access")).StatusCode==HttpStatusCode.Unauthorized,"anonymous access and guest parking are unavailable");
        var users=new List<Client>();
        for(var i=0;i<2;i++)
        {
            var c=new Client(origin);await c.Csrf();
            (await c.Post("/auth/register",new{firstName="Перевірка",lastName="Доступу",email="access-"+Guid.NewGuid().ToString("N")+"@parking.test",password="Access8A1"})).EnsureSuccessStatusCode();await c.Csrf();users.Add(c);
        }
        var a=users[0];var b=users[1];
        check((await a.Post("/account/payment-methods/demo",new{scenario="Success",requestId=Guid.NewGuid()})).StatusCode==HttpStatusCode.Conflict,"card cannot be attached before contact verification");
        check((await a.Post("/wallet/top-up",new{amount=100,requestId=Guid.NewGuid()})).StatusCode==HttpStatusCode.Conflict,"unverified contact cannot fund parking");
        (await a.Post("/account/verification/send",new{})).EnsureSuccessStatusCode();var token=(await a.Read("/account/verification/message")).GetProperty("token").GetString();
        check((await b.Post("/account/verification/confirm",new{token})).StatusCode==HttpStatusCode.Conflict,"another account cannot consume a contact token");
        (await a.Post("/account/verification/confirm",new{token})).EnsureSuccessStatusCode();
        check((await a.Post("/account/verification/confirm",new{token})).StatusCode==HttpStatusCode.Conflict,"contact token is single use");
        check((await a.Post("/account/payment-methods/demo",new{scenario="Declined",requestId=Guid.NewGuid()})).IsSuccessStatusCode && !(await a.Read("/account/readiness")).GetProperty("ready").GetBoolean(),"declined card does not enable parking");
        var cardKey=Guid.NewGuid();(await a.Post("/account/payment-methods/demo",new{scenario="Success",requestId=cardKey})).EnsureSuccessStatusCode();
        check((await a.Post("/account/payment-methods/demo",new{scenario="Success",requestId=cardKey})).IsSuccessStatusCode,"card verification is retry-safe");
        check((await a.Post("/account/payment-methods/demo",new{scenario="Declined",requestId=cardKey})).StatusCode==HttpStatusCode.BadRequest,"verification request cannot change its scenario");
        var readiness=await a.Read("/account/readiness");check(readiness.GetProperty("ready").GetBoolean()&&!readiness.GetRawText().Contains("providerToken"),"only masked card information is exposed to the browser");
        await Prepare(b);
        foreach(var c in users)(await c.Post("/wallet/top-up",new{amount=10000,requestId=Guid.NewGuid()})).EnsureSuccessStatusCode();
        var wallet=await a.Read("/wallet");check(wallet.GetProperty("balance").GetDecimal()==10000,"test card verification does not create wallet credit");
        var login=File.ReadAllLines(Path.Combine(root,".local/demo-credentials.txt")).Single(x=>x.StartsWith("Administrator:"));var parts=login[(login.IndexOf(':')+1)..].Split('|',StringSplitOptions.TrimEntries);
        var admin=new Client(origin);await admin.Csrf();(await admin.Post("/auth/login",new{email=parts[0],password=parts[1]})).EnsureSuccessStatusCode();await admin.Csrf();
        var zone=(await Good(admin,"/admin/zones",new ZoneInput("Доступ "+Guid.NewGuid().ToString("N")[..6],"Тестова кишеня","Тест","Заїзд і очікування поза основним потоком",50.45,30.51,false,true,60,1,1200))).GetProperty("id").GetInt32();
        var spots=new List<int>();for(var i=0;i<7;i++)
        {
            var spot=(await Good(admin,"/admin/zones/"+zone+"/spots",new SpotInput("T"+i,"Standard"))).GetProperty("id").GetInt32();spots.Add(spot);
            await db.Execute("INSERT dbo.Sensors(SpotId,SerialNumber,RawOccupied,StableOccupied,LastSeenAt) VALUES(@spot,@serial,0,0,SYSUTCDATETIME())",new{spot,serial="TEST-ACCESS-"+spot});
        }
        check(await db.Scalar<int>("SELECT COUNT(*) FROM dbo.ParkingBarriers WHERE SpotId IN(SELECT Id FROM dbo.Spots WHERE ZoneId=@zone)",new{zone})==7,"every new parking place receives its own barrier");
        check((await a.Get("/operator/barriers")).StatusCode==HttpStatusCode.Forbidden,"drivers cannot operate service controls");
        var start=DateTimeOffset.UtcNow.AddHours(1);var end=start.AddHours(2);
        var planned=(await Good(a,"/bookings",new{spotId=spots[0],arrivalAt=start,endsAt=end,requestId=Guid.NewGuid()})).GetProperty("id").GetInt32();
        check((await b.Post("/bookings",new{spotId=spots[0],arrivalAt=start.AddMinutes(30),endsAt=end.AddHours(1)})).StatusCode==HttpStatusCode.Conflict,"full booking intervals cannot overlap after arrival windows end");
        var adjacent=(await Good(b,"/bookings",new{spotId=spots[0],arrivalAt=end,endsAt=end.AddHours(1)})).GetProperty("id").GetInt32();check(adjacent>0,"adjacent intervals can share the same place");
        (await a.Post("/bookings/"+planned+"/cancel",new{})).EnsureSuccessStatusCode();(await b.Post("/bookings/"+adjacent+"/cancel",new{})).EnsureSuccessStatusCode();
        var open=(await Good(a,"/bookings",new{spotId=spots[0],openEnded=true})).GetProperty("id").GetInt32();
        check((await b.Post("/bookings",new{spotId=spots[0],arrivalAt=start,endsAt=end})).StatusCode==HttpStatusCode.Conflict,"open-ended occupation is not sold as future guaranteed availability");
        (await a.Post("/bookings/"+open+"/cancel",new{})).EnsureSuccessStatusCode();
        var now=DateTimeOffset.UtcNow;var booking=(await Good(a,"/bookings",new{spotId=spots[0],endsAt=now.AddHours(1)})).GetProperty("id").GetInt32();
        var barrier=await db.Scalar<int>("SELECT Id FROM dbo.ParkingBarriers WHERE SpotId=@spot",new{spot=spots[0]});
        await db.Execute("UPDATE dbo.ParkingBarriers SET IsSimulated=0 WHERE Id=@barrier",new{barrier});
        var key=Guid.NewGuid();var command=await Good(a,"/bookings/"+booking+"/open",new{requestId=key});var commandId=command.GetProperty("commandId").GetGuid();
        check((await Good(a,"/bookings/"+booking+"/open",new{requestId=key})).GetProperty("repeated").GetBoolean(),"repeated open request creates one command");
        check((await b.Post("/bookings/"+booking+"/open",new{requestId=Guid.NewGuid()})).StatusCode==HttpStatusCode.NotFound,"one account cannot open another account's place");
        check(await db.Scalar<int>("SELECT COUNT(*) FROM dbo.Bookings WHERE Id=@booking AND ArrivalConfirmedAt IS NULL",new{booking})==1,"queued command does not confirm physical opening");
        check((await a.Post("/demo/sensor",new{occupied=true})).StatusCode==HttpStatusCode.Conflict,"simulated entry cannot bypass an unconfirmed barrier");
        using var device=new HttpClient{BaseAddress=new Uri(origin)};var deviceKey=File.ReadAllText(Path.Combine(root,".local/sensor-key.txt")).Trim();
        async Task<HttpResponseMessage> Event(Guid eventId,long sequence,string state,Guid? commandRef,string secret)
        {using var req=new HttpRequestMessage(HttpMethod.Post,"/api/barrier-telemetry"){Content=JsonContent.Create(new{barrierId=barrier,eventId,sequence,commandId=commandRef,state})};req.Headers.Add("X-Sensor-Key",secret);return await device.SendAsync(req);}
        check((await Event(Guid.NewGuid(),1,"Lowered",commandId,"wrong-key")).StatusCode==HttpStatusCode.Unauthorized,"untrusted device cannot acknowledge a barrier command");
        var eventId=Guid.NewGuid();check((await Event(eventId,1,"Lowered",commandId,deviceKey)).IsSuccessStatusCode,"registered controller confirms opening");
        check(!(await Client.Json(await Event(eventId,1,"Lowered",commandId,deviceKey))).GetProperty("accepted").GetBoolean(),"duplicate device event is ignored");
        (await a.Post("/demo/sensor",new{occupied=true})).EnsureSuccessStatusCode();
        var activity=await Wait(a,x=>x.GetProperty("session").ValueKind!=JsonValueKind.Null);var session=activity.GetProperty("session").GetProperty("id").GetInt32();
        check(activity.GetProperty("session").GetProperty("plate").ValueKind==JsonValueKind.Null,"account-based parking works without a car profile");
        check(await db.Scalar<int>("SELECT COUNT(*) FROM dbo.ParkingSessions WHERE Id=@session AND AccessCommandId=@commandId AND BillingVersion=2",new{session,commandId})==1,"session records its executed personal access command");
        check(!(await Client.Json(await Event(Guid.NewGuid(),2,"Raised",null,deviceKey))).GetProperty("accepted").GetBoolean(),"controller cannot raise a barrier under an occupied place");
        check((await Client.Json(await Event(Guid.NewGuid(),3,"Lowered",null,deviceKey))).GetProperty("accepted").GetBoolean(),"safe physical feedback does not need a new access grant");
        var oldEnd=activity.GetProperty("session").GetProperty("plannedEndAt").GetDateTimeOffset();var extended=oldEnd.AddHours(1);
        check((await a.Post("/sessions/"+session+"/extend",new{endsAt=extended,expectedEndAt=oldEnd})).IsSuccessStatusCode,"unoccupied future interval can extend an active contract");
        var next=(await Good(b,"/bookings",new{spotId=spots[0],arrivalAt=extended,endsAt=extended.AddHours(1)})).GetProperty("id").GetInt32();
        check((await a.Post("/sessions/"+session+"/extend",new{endsAt=extended.AddMinutes(30),expectedEndAt=extended})).StatusCode==HttpStatusCode.Conflict,"extension cannot consume the next driver's interval");
        (await b.Post("/bookings/"+next+"/cancel",new{})).EnsureSuccessStatusCode();
        var method=readiness.GetProperty("methods")[0].GetProperty("id").GetInt32();check((await a.Post("/account/payment-methods/"+method+"/remove",new{})).StatusCode==HttpStatusCode.Conflict,"payment method cannot be removed during an active contract");
        var exit=DateTimeOffset.UtcNow.AddMinutes(-1);var entry=exit.AddMinutes(-194);var deadline=entry.AddMinutes(180);
        await db.Execute("UPDATE dbo.Bookings SET CreatedAt=DATEADD(MINUTE,-1,@entry),ScheduledAt=@entry,ExpiresAt=DATEADD(MINUTE,15,@entry),EndsAt=@deadline WHERE Id=@booking;UPDATE dbo.ParkingSessions SET EntryAt=@entry,PlannedEndAt=@deadline WHERE Id=@session",new{entry=entry.UtcDateTime,deadline=deadline.UtcDateTime,booking,session});
        check((await a.Post("/sessions/"+session+"/extend",new{endsAt=DateTimeOffset.UtcNow.AddHours(1),expectedEndAt=deadline})).StatusCode==HttpStatusCode.Conflict,"extension cannot erase already incurred overtime");
        var impacted=(await Good(b,"/bookings",new{spotId=spots[0],arrivalAt=DateTimeOffset.UtcNow.AddSeconds(30),endsAt=DateTimeOffset.UtcNow.AddHours(1)})).GetProperty("id").GetInt32();
        await store.CheckIntervalOperations();
        var offers=(await b.Read("/service")).GetProperty("replacements");check(offers.EnumerateArray().Any(o=>o.GetProperty("bookingId").GetInt32()==impacted&&o.GetProperty("isAutomatic").GetBoolean()),"overstay triggers automatic equivalent place proposals");
        var offer=offers.EnumerateArray().First(o=>o.GetProperty("bookingId").GetInt32()==impacted);
        check(offer.GetProperty("offeredRate").GetDecimal()<=60,"replacement price never exceeds agreed price");
        var nearby=(await Good(admin,"/admin/zones",new ZoneInput("Поруч "+Guid.NewGuid().ToString("N")[..6],"Сусідня кишеня","Тест","Окремий безпечний заїзд",50.4505,30.51,false,true,100,1,1200))).GetProperty("id").GetInt32();
        var nearbySpot=(await Good(admin,"/admin/zones/"+nearby+"/spots",new SpotInput("N1","Standard"))).GetProperty("id").GetInt32();
        await db.Execute("INSERT dbo.Sensors(SpotId,SerialNumber,RawOccupied,StableOccupied,LastSeenAt) VALUES(@spot,@serial,0,0,SYSUTCDATETIME())",new{spot=nearbySpot,serial="TEST-NEARBY-"+nearbySpot});
        var nearbyOffer=(await Good(admin,"/operator/replacements",new{bookingId=impacted,newSpotId=nearbySpot,reason="Сусідня локація зі знижкою за незручність"})).GetProperty("id").GetInt32();
        offer=(await b.Read("/service")).GetProperty("replacements").EnumerateArray().Single(o=>o.GetProperty("id").GetInt32()==nearbyOffer);
        check(offer.GetProperty("offeredRate").GetDecimal()==54,"nearby replacement caps rate at original 60 then discounts ten percent");
        (await b.Post("/replacements/"+offer.GetProperty("id").GetInt32()+"/respond",new{accept=true})).EnsureSuccessStatusCode();
        check(await db.Scalar<int>("SELECT SpotId FROM dbo.Bookings WHERE Id=@impacted",new{impacted})!=spots[0],"replacement changes only after customer accepts");
        check((await b.Post("/replacements/"+nearbyOffer+"/respond",new{accept=true})).IsSuccessStatusCode,"same replacement decision retry is idempotent");
        check((await b.Post("/replacements/"+nearbyOffer+"/respond",new{accept=false})).StatusCode==HttpStatusCode.Conflict,"opposite replacement retry cannot report a false success");
        (await b.Post("/bookings/"+impacted+"/cancel",new{})).EnsureSuccessStatusCode();
        await db.Execute("UPDATE dbo.ParkingSessions SET NeedsReview=1 WHERE Id=@session",new{session});
        (await admin.Post("/operator/sessions/"+session+"/review",new{exitAt=exit,reason="Підтверджений час виїзду в ізольованій фікстурі"})).EnsureSuccessStatusCode();
        var receipt=(await a.Read("/activity")).GetProperty("history").EnumerateArray().Single(r=>r.GetProperty("sessionId").GetInt32()==session);
        check(receipt.GetProperty("regularMinutes").GetInt32()==180&&receipt.GetProperty("overtimeMinutes").GetInt32()==14&&receipt.GetProperty("totalCost").GetDecimal()==236,"SQL-backed receipt splits 180 normal and 14 overtime minutes into 236 hryvnias");
        check((await a.Read("/wallet")).GetProperty("balance").GetDecimal()==9764,"wallet settles exactly the confirmed interval charge");
        await db.Execute("UPDATE dbo.ParkingBarriers SET IsSimulated=1 WHERE Id=@barrier;UPDATE dbo.Sensors SET RawOccupied=0,StableOccupied=0,PendingSince=SYSUTCDATETIME(),LastSeenAt=SYSUTCDATETIME() WHERE SpotId=@spot",new{barrier,spot=spots[0]});
        await store.ProcessBarrierCommands(true);await Task.Delay(1200);await store.ProcessBarrierCommands(true);
        check(await db.Scalar<string>("SELECT State FROM dbo.ParkingBarriers WHERE Id=@barrier",new{barrier})=="Raised","empty place is protected again after departure");
        var fault=await db.Scalar<int>("SELECT Id FROM dbo.ParkingBarriers WHERE SpotId=@spot",new{spot=spots[4]});
        (await admin.Post("/operator/barriers/"+fault+"/state",new{state="Fault",reason="Перевірка несправності контролера"})).EnsureSuccessStatusCode();
        check((await a.Get("/bookings/quote?spotId="+spots[4])).StatusCode==HttpStatusCode.Conflict,"failed barrier cannot be sold as an available place");
        (await admin.Post("/operator/barriers/"+fault+"/state",new{state="Raised",reason="Контролер відновлено після перевірки"})).EnsureSuccessStatusCode();
        var missed=(await Good(a,"/bookings",new{spotId=spots[5],endsAt=DateTimeOffset.UtcNow.AddHours(1)})).GetProperty("id").GetInt32();
        // Accelerate a healthy arrival window after the latest recorded interruption.
        var liveRun=await db.Scalar<Guid>("SELECT TOP(1) Id FROM dbo.ServiceRuns WHERE StoppedAt IS NULL ORDER BY StartedAt DESC");
        await store.ServiceHeartbeat(liveRun);var healthyWindow=DateTimeOffset.UtcNow;
        await db.Execute("UPDATE dbo.Bookings SET ServiceIssue=0,ScheduledAt=@at,ExpiresAt=@until WHERE Id=@missed",new{missed,at=healthyWindow.UtcDateTime,until=healthyWindow.AddMilliseconds(600).UtcDateTime});
        await Task.Delay(850);
        await store.ExpireDueBookings();await store.ExpireDueBookings();
        check(await db.Scalar<int>("SELECT COUNT(*) FROM dbo.BookingFees WHERE BookingId=@missed",new{missed})==1,"no-show charges one hourly rate once");
        var broken=(await Good(a,"/bookings",new{spotId=spots[6],endsAt=DateTimeOffset.UtcNow.AddHours(1)})).GetProperty("id").GetInt32();
        var brokenBarrier=await db.Scalar<int>("SELECT Id FROM dbo.ParkingBarriers WHERE SpotId=@spot",new{spot=spots[6]});
        (await admin.Post("/operator/barriers/"+brokenBarrier+"/state",new{state="Fault",reason="Відмова пристрою у вікно прибуття"})).EnsureSuccessStatusCode();
        await db.Execute("UPDATE dbo.Bookings SET CreatedAt=DATEADD(MINUTE,-17,SYSUTCDATETIME()),ScheduledAt=DATEADD(MINUTE,-16,SYSUTCDATETIME()),ExpiresAt=DATEADD(MINUTE,-1,SYSUTCDATETIME()) WHERE Id=@broken",new{broken});await store.ExpireDueBookings();
        check(await db.Scalar<int>("SELECT COUNT(*) FROM dbo.BookingFees WHERE BookingId=@broken",new{broken})==0,"device failure never produces a no-show penalty");
        var timed=(await Good(a,"/bookings",new{spotId=spots[3],endsAt=DateTimeOffset.UtcNow.AddHours(1)})).GetProperty("id").GetInt32();
        var timedBarrier=await db.Scalar<int>("SELECT Id FROM dbo.ParkingBarriers WHERE SpotId=@spot",new{spot=spots[3]});
        await db.Execute("UPDATE dbo.ParkingBarriers SET IsSimulated=0 WHERE Id=@timedBarrier",new{timedBarrier});
        var timedCommand=(await Good(a,"/bookings/"+timed+"/open",new{requestId=Guid.NewGuid()})).GetProperty("commandId").GetGuid();
        await Task.Delay(1200);
        await db.Execute("UPDATE dbo.BarrierCommands SET ExpiresAt=DATEADD(MILLISECOND,-1,SYSUTCDATETIME()) WHERE Id=@timedCommand",new{timedCommand});
        await store.ProcessBarrierCommands(true);
        check(await db.Scalar<string>("SELECT Status FROM dbo.BarrierCommands WHERE Id=@timedCommand",new{timedCommand})=="TimedOut"&&await db.Scalar<int>("SELECT COUNT(*) FROM dbo.ParkingSessions WHERE BookingId=@timed",new{timed})==0,"missing controller acknowledgement times out without a charged session");
        (await a.Post("/bookings/"+timed+"/cancel",new{})).EnsureSuccessStatusCode();
        await store.BarrierTelemetry(timedBarrier,Guid.NewGuid(),DateTime.UtcNow.Ticks,timedCommand,"Lowered");
        check(await db.Scalar<string>("SELECT State FROM dbo.ParkingBarriers WHERE Id=@timedBarrier",new{timedBarrier})=="Lowered"&&await db.Scalar<string>("SELECT Status FROM dbo.BarrierCommands WHERE Id=@timedCommand",new{timedCommand})=="TimedOut","late ACK records physical opening without resurrecting an expired grant");
        check(await db.Scalar<int>("SELECT COUNT(*) FROM dbo.Bookings WHERE Id=@timed AND ArrivalConfirmedAt IS NOT NULL",new{timed})==0,"late acknowledgement cannot confirm a cancelled booking");
        var cameraZone=(await Good(admin,"/admin/zones",new ZoneInput("Камера "+Guid.NewGuid().ToString("N")[..6],"Тестовий в’їзд","Тест","Камера та запасний код доступу",50.45,30.51,true,true,60,1,1200,true,true))).GetProperty("id").GetInt32();
        var cameraSpot=(await Good(admin,"/admin/zones/"+cameraZone+"/spots",new SpotInput("C1","Standard"))).GetProperty("id").GetInt32();
        await db.Execute("INSERT dbo.Sensors(SpotId,SerialNumber,RawOccupied,StableOccupied,LastSeenAt) VALUES(@spot,@serial,0,0,SYSUTCDATETIME())",new{spot=cameraSpot,serial="TEST-CAMERA-"+cameraSpot});
        check((await a.Post("/bookings",new{spotId=cameraSpot})).StatusCode==HttpStatusCode.BadRequest,"camera parking requires a selected registered plate");
        var plate="AA"+Random.Shared.Next(1000,9999)+"TT";
        var vehicle=(await Good(a,"/vehicles",new{plate})).GetProperty("id").GetInt32();check(vehicle>0,"vehicle nickname is optional");
        var cameraBooking=(await Good(a,"/bookings",new{spotId=cameraSpot,vehicleId=vehicle})).GetProperty("id").GetInt32();
        check(!(await Good(a,"/demo/camera",new{eventId=Guid.NewGuid(),zoneId=cameraZone,bookingId=cameraBooking,plate="AA0000XX"})).GetProperty("accepted").GetBoolean(),"wrong camera plate does not unlock a reserved place");
        var cameraEvent=Guid.NewGuid();
        check((await Good(a,"/demo/camera",new{eventId=cameraEvent,zoneId=cameraZone,bookingId=cameraBooking,plate})).GetProperty("accepted").GetBoolean(),"matching camera plate requests personal access without starting billing");
        check((await Good(a,"/demo/camera",new{eventId=cameraEvent,zoneId=cameraZone,bookingId=cameraBooking,plate})).GetProperty("repeated").GetBoolean(),"camera event replay is idempotent");
        check((await a.Post("/demo/camera",new{eventId=cameraEvent,zoneId=cameraZone,bookingId=cameraBooking,plate="AA0000XX"})).StatusCode==HttpStatusCode.BadRequest,"camera replay cannot replace its plate payload");
        check((await b.Post("/demo/camera",new{eventId=Guid.NewGuid(),zoneId=cameraZone,bookingId=cameraBooking,plate})).StatusCode==HttpStatusCode.NotFound,"driver cannot impersonate another reservation in camera simulator");
        (await a.Post("/bookings/"+cameraBooking+"/cancel",new{})).EnsureSuccessStatusCode();
        check(await db.Scalar<int>("SELECT COUNT(*) FROM sys.foreign_keys WHERE is_disabled=1 OR is_not_trusted=1")==0,"new schema retains trusted foreign keys");
        check(await db.Scalar<int>("SELECT COUNT(*) FROM sys.check_constraints WHERE is_disabled=1 OR is_not_trusted=1")==0,"new schema retains trusted check constraints");
    }
    private static async Task<JsonElement> Good(Client c,string path,object body){var r=await c.Post(path,body);if(!r.IsSuccessStatusCode)throw new Exception(path+": "+await r.Content.ReadAsStringAsync());return await Client.Json(r);}
    private static async Task<JsonElement> Wait(Client c,Func<JsonElement,bool> predicate){for(var i=0;i<50;i++){var a=await c.Read("/activity");if(predicate(a))return a;await Task.Delay(300);}throw new Exception("Timed out waiting for access session.");}
}
