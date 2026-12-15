using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Domain;
using Infrastructure;
using Microsoft.Data.SqlClient;

static class ConsistencyChecks
{
    public static async Task Run(string root,string origin,Action<bool,string> check)
    {
        IsolatedSuite.Guard(root);
        var settings=JsonDocument.Parse(File.ReadAllText(Path.Combine(root,"src/Web/appsettings.json")));
        var store=new SqlStore(settings.RootElement.GetProperty("ConnectionStrings").GetProperty("Database").GetString()!);
        await using var db=await store.Open();
        async Task<JsonElement> Good(Client c,string path,object payload){var response=await c.PostReady(path,payload);if(!response.IsSuccessStatusCode)throw new Exception(path+": "+response.StatusCode+" "+await response.Content.ReadAsStringAsync());return await Client.Json(response);}
        var line=File.ReadAllLines(Path.Combine(root,".local/demo-credentials.txt")).Single(l=>l.StartsWith("Administrator:"));var creds=line[(line.IndexOf(':')+1)..].Split('|',StringSplitOptions.TrimEntries);
        var admin=new Client(origin);await admin.Csrf();await Good(admin,"/auth/login",new{email=creds[0],password=creds[1]});await admin.Csrf();
        var userClient=new Client(origin);await userClient.Csrf();await Good(userClient,"/auth/register",new{firstName="Тест",lastName="Узгодженості",email="consistent-"+Guid.NewGuid().ToString("N")+"@parking.test",password="Testing8"});await userClient.Csrf();
        var user=(await userClient.Read("/me")).GetProperty("user").GetProperty("id").GetInt32();
        var plate="CX"+Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();var car=(await Good(userClient,"/vehicles",new{plate})).GetProperty("id").GetInt32();
        await Good(userClient,"/wallet/top-up",new{amount=10000,requestId=Guid.NewGuid()});
        var zone=(await Good(admin,"/admin/zones",new ZoneInput("Узгодженість "+Guid.NewGuid().ToString("N")[..6],"Тестова адреса","Тест","Перевірки протоколу",50.46,30.51,true,true,60,1,1000,HasEntryCamera:true))).GetProperty("id").GetInt32();
        var slots=new List<(int Spot,int Sensor,int Barrier)>();
        foreach(var number in new[]{"C01","C02","C03"})
        {
            var spot=(await Good(admin,$"/admin/zones/{zone}/spots",new SpotInput(number,"Standard"))).GetProperty("id").GetInt32();
            var sensor=(await Good(admin,$"/admin/spots/{spot}/sensor",new SensorInput("CONS-"+Guid.NewGuid().ToString("N")[..8]))).GetProperty("id").GetInt32();
            await Good(admin,$"/operator/sensors/{sensor}/simulate",new{occupied=false});
            slots.Add((spot,sensor,await db.Scalar<int>("SELECT Id FROM dbo.ParkingBarriers WHERE SpotId=@spot",new{spot})));
        }
        await Wait(async()=> (await userClient.Read("/zones/"+zone)).GetProperty("spots").EnumerateArray().All(s=>s.GetProperty("status").GetString()=="Free"));
        check(await db.Scalar<int>("SELECT COUNT(*) FROM sys.columns WHERE object_id=OBJECT_ID('dbo.ParkingBarriers') AND name='BatteryPercent'")==0,"unused barrier battery field is absent");
        var first=slots[0];var booking=(await Good(userClient,"/bookings",new{spotId=first.Spot,vehicleId=car,endsAt=DateTimeOffset.UtcNow.AddHours(2)})).GetProperty("id").GetInt32();
        var camera=Guid.NewGuid();await Good(userClient,"/demo/camera",new{eventId=camera,zoneId=zone,plate});
        await Wait(async()=>await db.Scalar<int>("SELECT COUNT(*) FROM dbo.BarrierCommands WHERE RequestKey=@camera AND Status='Executed'",new{camera})==1);
        check(await db.Scalar<int>("SELECT COUNT(*) FROM dbo.CameraEvents WHERE EventId=@camera AND BookingId=@booking AND Accepted=1",new{camera,booking})==1,"camera finds a booking from plate and zone without a booking identifier");
        await Good(admin,$"/operator/barriers/{first.Barrier}/state",new{state="Fault",reason="Відмова контролера після відкриття до заїзду"});
        check(await db.Scalar<int>("SELECT COUNT(*) FROM dbo.Bookings WHERE Id=@booking AND ArrivalConfirmedAt IS NULL AND ServiceIssue=1",new{booking})==1,"empty failed place clears its unusable access confirmation");
        check(await db.Scalar<int>("SELECT COUNT(*) FROM dbo.BarrierCommands WHERE BookingId=@booking AND ConsumedAt IS NULL AND ValidUntil>SYSUTCDATETIME()",new{booking})==0,"failure revokes an unconsumed permit without creating a parking session");
        await store.CheckIntervalOperations();
        var offer=await db.Scalar<int>("SELECT TOP(1) Id FROM dbo.ServiceReplacements WHERE BookingId=@booking AND Status='Offered' ORDER BY Id",new{booking});
        check(offer>0,"automatic replacement remains available after failure following opening");
        var revokedUntil=await db.Scalar<DateTime>("SELECT ValidUntil FROM dbo.BarrierCommands WHERE RequestKey=@camera",new{camera});
        await Good(userClient,$"/replacements/{offer}/respond",new{accept=true});await Good(userClient,$"/bookings/{booking}/cancel",new{});
        check(await db.Scalar<DateTime>("SELECT ValidUntil FROM dbo.BarrierCommands WHERE RequestKey=@camera",new{camera})<=revokedUntil,"cancellation cannot revive a historical permit after replacement");
        await Good(admin,$"/operator/barriers/{first.Barrier}/state",new{state="Raised",reason="Контролер відновлено після сервісної перевірки"});
        booking=(await Good(userClient,"/bookings",new{spotId=first.Spot,vehicleId=car,endsAt=DateTimeOffset.UtcNow.AddHours(2)})).GetProperty("id").GetInt32();
        await Good(userClient,$"/bookings/{booking}/arrival",new{});await Good(userClient,"/demo/sensor",new{occupied=true});
        await Wait(async()=>(await userClient.Read("/activity")).GetProperty("session").ValueKind!=JsonValueKind.Null);
        var session=(await userClient.Read("/activity")).GetProperty("session");var sessionId=session.GetProperty("id").GetInt32();var oldEnd=session.GetProperty("plannedEndAt").GetDateTimeOffset();var newEnd=oldEnd.AddHours(1);var requestId=Guid.NewGuid();
        var payload=new{endsAt=newEnd,expectedEndAt=oldEnd,requestId};
        var retries=await Task.WhenAll(userClient.Post($"/sessions/{sessionId}/extend",payload),userClient.Post($"/sessions/{sessionId}/extend",payload));
        check(retries.All(r=>r.IsSuccessStatusCode)&&await db.Scalar<int>("SELECT COUNT(*) FROM dbo.BookingChanges WHERE BookingId=@booking AND ChangeKind='Extend' AND OldEndsAt=@oldEnd AND NewEndsAt=@newEnd",new{booking,oldEnd,newEnd})==1,"concurrent extension retry writes one structured agreement with both departure deadlines");
        var history=await userClient.Read($"/bookings/{booking}/changes");check(history.GetArrayLength()==1&&history[0].GetProperty("changeKind").GetString()=="Extend","customer can inspect the accepted extension history");
        var outsider=new Client(origin);await outsider.Csrf();check((await outsider.Get($"/bookings/{booking}/changes")).StatusCode==HttpStatusCode.Unauthorized,"extension history is unavailable to anonymous readers");
        check((await userClient.Post($"/sessions/{sessionId}/extend",new{endsAt=newEnd.AddMinutes(1),expectedEndAt=oldEnd,requestId})).StatusCode==HttpStatusCode.BadRequest,"extension key cannot be reused for another agreement");
        await Good(userClient,"/demo/sensor",new{occupied=false});await Wait(async()=>(await userClient.Read("/activity")).GetProperty("session").ValueKind==JsonValueKind.Null);
        check(await db.Scalar<int>("SELECT COUNT(*) FROM dbo.ParkingSessions WHERE Id=@sessionId AND BillingVersion=2 AND RegularMinutes+OvertimeMinutes=BillableMinutes",new{sessionId})==1,"settlement uses the new versioned minute grid and consistent charge parts");
        await Wait(async()=>await db.Scalar<int>("SELECT COUNT(*) FROM dbo.ParkingBarriers WHERE Id=@id AND State='Raised'",new{id=first.Barrier})==1);
        var lease=(await Good(userClient,"/leases",new{spotId=first.Spot,vehicleId=car,startDate=ReportPeriod.Today,expectedPrice=1000,requestId=Guid.NewGuid()})).GetProperty("id").GetInt32();
        var leaseCamera=Guid.NewGuid();var cam=await Good(userClient,"/demo/camera",new{eventId=leaseCamera,zoneId=zone,plate});
        check(cam.GetProperty("accepted").GetBoolean()&&cam.GetProperty("leaseId").GetInt32()==lease,"camera resolves a current monthly lease by the selected plate");
        await Wait(async()=>await db.Scalar<int>("SELECT COUNT(*) FROM dbo.BarrierCommands WHERE RequestKey=@leaseCamera AND Status='Executed'",new{leaseCamera})==1);
        var command=await db.Scalar<Guid>("SELECT Id FROM dbo.BarrierCommands WHERE RequestKey=@leaseCamera",new{leaseCamera});await Good(userClient,$"/leases/{lease}/arrival/revoke",new{});
        using var device=new HttpClient{BaseAddress=new Uri(origin)};device.DefaultRequestHeaders.Add("X-Sensor-Key",File.ReadAllText(Path.Combine(root,".local/sensor-key.txt")).Trim());
        async Task<JsonElement> Packet(string path,object body){var response=await device.PostAsJsonAsync("/api/"+path,body);if(!response.IsSuccessStatusCode)throw new Exception(path+": "+await response.Content.ReadAsStringAsync());return await Client.Json(response);}
        var second=slots[1];var bootA=Guid.NewGuid();var bootB=Guid.NewGuid();
        await Packet("device-sessions",new{sensorId=second.Sensor,barrierId=(int?)null,requestId=bootA});
        check((await Packet("telemetry",new{sensorId=second.Sensor,eventId=Guid.NewGuid(),sequence=1,occupied=false,deviceSessionId=bootA})).GetProperty("accepted").GetBoolean(),"first sensor boot accepts a counter starting at one");
        await Packet("device-sessions",new{sensorId=second.Sensor,barrierId=(int?)null,requestId=bootB});
        await store.DemoHeartbeat();
        check(await db.Scalar<int>("SELECT COUNT(*) FROM dbo.Sensors WHERE Id=@id AND LastSeenAt IS NULL AND StableOccupied IS NULL",new{id=second.Sensor})==1,"demo heartbeat cannot invent the first physical reading after a restart");
        check((await Packet("telemetry",new{sensorId=second.Sensor,eventId=Guid.NewGuid(),sequence=1,occupied=false,deviceSessionId=bootB})).GetProperty("accepted").GetBoolean(),"sensor restart accepts reset counter in a new session");
        check(!(await Packet("telemetry",new{sensorId=second.Sensor,eventId=Guid.NewGuid(),sequence=99999,occupied=true,deviceSessionId=bootA})).GetProperty("accepted").GetBoolean()&&!await db.Scalar<bool>("SELECT RawOccupied FROM dbo.Sensors WHERE Id=@id",new{id=second.Sensor}),"late packet from a previous boot cannot change occupancy");
        check(!(await Packet("device-sessions",new{sensorId=second.Sensor,barrierId=(int?)null,requestId=bootA})).GetProperty("active").GetBoolean(),"replaying an old handshake cannot reactivate a closed session");
        check((await userClient.Post("/device-sessions",new{sensorId=second.Sensor,requestId=Guid.NewGuid()})).StatusCode==HttpStatusCode.Unauthorized,"device restart requires the technical credential");
        await Wait(async()=>await db.Scalar<int>("SELECT COUNT(*) FROM dbo.Sensors WHERE Id=@id AND StableOccupied=0",new{id=second.Sensor})==1);
        var barrierA=Guid.NewGuid();var barrierB=Guid.NewGuid();
        await Packet("device-sessions",new{sensorId=(int?)null,barrierId=second.Barrier,requestId=barrierA});
        await Packet("barrier-telemetry",new{barrierId=second.Barrier,eventId=Guid.NewGuid(),sequence=1,state="Raised",deviceSessionId=barrierA});
        await Packet("device-sessions",new{sensorId=(int?)null,barrierId=second.Barrier,requestId=barrierB});
        await store.EnsureAccessHardware();await store.DemoHeartbeat();
        check(await db.Scalar<int>("SELECT COUNT(*) FROM dbo.ParkingBarriers WHERE Id=@id AND State='Unknown' AND LastSeenAt IS NULL",new{id=second.Barrier})==1,"startup and heartbeat cannot manufacture controller confirmation after a restart");
        check(!(await Packet("barrier-telemetry",new{barrierId=second.Barrier,eventId=Guid.NewGuid(),sequence=100,state="Lowered",deviceSessionId=barrierA})).GetProperty("accepted").GetBoolean(),"old controller session cannot reopen a restarted barrier");
        check((await Packet("barrier-telemetry",new{barrierId=second.Barrier,eventId=Guid.NewGuid(),sequence=1,state="Raised",deviceSessionId=barrierB})).GetProperty("accepted").GetBoolean(),"new controller session accepts sequence one after a safe empty reading");
        async Task Reject(string sql,object parameters,string label){try{await db.Execute(sql,parameters);check(false,label);}catch(SqlException e)when(e.Number is 547 or 51072 or 51073){check(true,label);}}
        await Reject("INSERT dbo.BarrierEvents(EventId,BarrierId,Sequence,CommandId,State,Accepted) VALUES(NEWID(),@barrier,@seq,@command,'Lowered',0)",new{barrier=second.Barrier,seq=DateTime.UtcNow.Ticks,command},"database rejects an event linked to another barrier's command");
        await Reject("INSERT dbo.CameraEvents(EventId,ZoneId,BookingId,UserId,Plate,Accepted,CommandId,Reason) VALUES(NEWID(),@zone,@booking,@user,@plate,1,@command,N'Неправильний контекст')",new{zone,booking,user,plate,command},"database rejects camera booking linked to a lease command");
        await Reject("UPDATE dbo.BarrierCommands SET UserId=1 WHERE Id=@command",new{command},"command owner cannot be rewritten after a camera event");
        check(await db.Scalar<int>("SELECT COUNT(*) FROM sys.foreign_keys WHERE is_disabled=1 OR is_not_trusted=1")==0,"new composite relationships remain enabled and trusted");
    }
    private static async Task Wait(Func<Task<bool>> condition){for(var i=0;i<80;i++){if(await condition())return;await Task.Delay(400);}throw new Exception("Consistency state transition timed out.");}
}
