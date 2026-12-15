using System.Net;
using System.Text.Json;
using Domain;
using Infrastructure;

static class ObservabilityChecks
{
    public static async Task Run(string root,string origin,Action<bool,string> check)
    {
        IsolatedSuite.Guard(root);
        var store=new SqlStore(JsonDocument.Parse(File.ReadAllText(Path.Combine(root,"src/Web/appsettings.json"))).RootElement.GetProperty("ConnectionStrings").GetProperty("Database").GetString()!);
        var login=File.ReadAllLines(Path.Combine(root,".local/demo-credentials.txt")).Single(x=>x.StartsWith("Administrator:"));var a=login[(login.IndexOf(':')+1)..].Split('|',StringSplitOptions.TrimEntries);
        var admin=new Client(origin);await admin.Csrf();await Good(admin,"/auth/login",new{email=a[0],password=a[1]});await admin.Csrf();
        async Task<(Client C,int User,int Car)> Driver(){var c=new Client(origin);await c.Csrf();await Good(c,"/auth/register",new{firstName="Автотест",lastName="Перевірка",email="timeline-"+Guid.NewGuid().ToString("N")+"@parking.test",password="Timeline-Test-2026-A1"});await c.Csrf();var user=(await c.Read("/me")).GetProperty("user").GetProperty("id").GetInt32();var car=(await Good(c,"/vehicles",new{plate="TL"+Guid.NewGuid().ToString("N")[..8],label="Автотест"})).GetProperty("id").GetInt32();return(c,user,car);}
        var (d,user,car)=await Driver();var(other,otherUser,otherCar)=await Driver();var anonymous=new Client(origin);
        var zone=(await Good(admin,"/admin/zones",new ZoneInput("Автотест хронології "+Guid.NewGuid().ToString("N")[..8],"Тестова адреса","Тест","Історія подій",50.46,30.51,false,true,40,1,1000))).GetProperty("id").GetInt32();
        var spot=(await Good(admin,$"/admin/zones/{zone}/spots",new SpotInput("H01","Standard"))).GetProperty("id").GetInt32();
        var sensor=(await Good(admin,$"/admin/spots/{spot}/sensor",new SensorInput("HISTORY-"+Guid.NewGuid().ToString("N")[..8]))).GetProperty("id").GetInt32();await Good(admin,$"/operator/sensors/{sensor}/simulate",new{occupied=false});
        check((await anonymous.Get($"/bookings/quote?spotId={spot}")).StatusCode==HttpStatusCode.Conflict,"first sensor reading must stabilize before immediate booking");
        await Wait(async()=>(await admin.Read("/zones/"+zone)).GetProperty("spots").EnumerateArray().Single(s=>s.GetProperty("id").GetInt32()==spot).GetProperty("status").GetString()=="Free");
        check((await anonymous.Get($"/operator/spots/{spot}/timeline")).StatusCode==HttpStatusCode.Unauthorized,"timeline requires authentication");
        check((await d.Get($"/operator/spots/{spot}/timeline")).StatusCode==HttpStatusCode.Forbidden,"timeline is restricted to parking staff");
        check((await admin.Get("/operator/spots/2147483647/timeline")).StatusCode==HttpStatusCode.NotFound,"timeline returns 404 for unknown spot");
        check((await admin.Get($"/operator/spots/{spot}/timeline?category=Invalid")).StatusCode==HttpStatusCode.BadRequest,"timeline rejects unknown event category");
        check((await admin.Get($"/operator/spots/{spot}/timeline?page=0")).StatusCode==HttpStatusCode.BadRequest,"timeline rejects invalid page");
        check((await admin.Get($"/operator/spots/{spot}/timeline?from=2026-12-10&to=2026-12-09")).StatusCode==HttpStatusCode.BadRequest,"timeline validates inclusive Kyiv date interval");
        await Good(d,"/wallet/top-up",new{amount=1000,requestId=Guid.NewGuid()});
        var at=DateTimeOffset.UtcNow.AddDays(2);
        var future=(await Good(d,"/bookings",new{spotId=spot,vehicleId=car,arrivalAt=at,requestId=Guid.NewGuid()})).GetProperty("id").GetInt32();
        var quote=await d.Read($"/bookings/{future}/reschedule/quote?arrivalAt={Uri.EscapeDataString(at.AddDays(1).ToString("O"))}");
        await Good(d,$"/bookings/{future}/reschedule",new{arrivalAt=quote.GetProperty("arrivalAt").GetDateTimeOffset(),expectedArrivalAt=quote.GetProperty("oldArrivalAt").GetDateTimeOffset(),expectedRate=40,requestId=Guid.NewGuid()});await Good(d,$"/bookings/{future}/cancel",new{});
        var booked=(await Good(d,"/bookings",new{spotId=spot,vehicleId=car,requestId=Guid.NewGuid()})).GetProperty("id").GetInt32();await Good(d,$"/bookings/{booked}/arrival",new{});await Good(d,"/demo/sensor",new{occupied=true});
        await Wait(async()=>(await d.Read("/activity")).GetProperty("session").ValueKind!=JsonValueKind.Null);
        await Good(admin,$"/operator/spots/{spot}/block",new{blocked=true,reason="Перевірка журналу блокування"});await Good(admin,$"/operator/spots/{spot}/block",new{blocked=false,reason=""});
        var deviceKey=File.ReadAllText(Path.Combine(root,".local/sensor-key.txt")).Trim();
        check((await Client.Json(await anonymous.Telemetry(new{sensorId=sensor,eventId=Guid.NewGuid(),sequence=1,occupied=false,battery=100},deviceKey))).GetProperty("accepted").GetBoolean()==false,"out-of-order sensor event is recorded without changing occupancy");
        await Good(d,"/demo/sensor",new{occupied=false});await Wait(async()=>(await d.Read("/activity")).GetProperty("session").ValueKind==JsonValueKind.Null);
        var timeline=await admin.Read($"/operator/spots/{spot}/timeline");var events=timeline.GetProperty("items").EnumerateArray().ToArray();
        check(events.Any(x=>x.GetProperty("eventKey").GetString()=="booking:"+future)&&events.Any(x=>x.GetProperty("eventKey").GetString()=="reschedule:1"||x.GetProperty("title").GetString()=="Бронювання перенесено"),"timeline includes booking creation and rescheduling");
        check(events.Any(x=>x.GetProperty("eventKey").GetString()=="arrival:"+booked)&&events.Any(x=>x.GetProperty("title").GetString()=="Стоянка почалася")&&events.Any(x=>x.GetProperty("title").GetString()=="Виїзд і розрахунок стоянки"),"timeline connects arrival confirmation, physical entry and departure");
        check(events.Any(x=>x.GetProperty("title").GetString()=="Сигнал відхилено")&&events.Any(x=>x.GetProperty("title").GetString()=="Сигнал стабілізовано"),"timeline distinguishes rejected, raw and stable sensor signals");
        check(events.Any(x=>x.GetProperty("title").GetString()=="Списання за стоянку"&&x.GetProperty("amount").GetDecimal()<0)&&events.Any(x=>x.GetProperty("title").GetString()=="Квитанція сформована"&&x.GetProperty("amount").ValueKind==JsonValueKind.Null),"timeline separates actual wallet debit from receipt confirmation");
        check(events.Any(x=>x.GetProperty("title").GetString()=="Місце заблоковано")&&events.Any(x=>x.GetProperty("title").GetString()=="Блокування знято"),"timeline retains administrative blocks and their reversal");
        var finance=await admin.Read($"/operator/spots/{spot}/timeline?category=Finance");check(finance.GetProperty("items").EnumerateArray().All(x=>x.GetProperty("category").GetString()=="Finance"),"timeline category filtering runs on server");
        await using var db=await store.Open();var period=ReportPeriod.Create(ReportPeriod.Today,ReportPeriod.Today);
        var boundary=await db.Scalar<long>("INSERT dbo.SensorEvents(EventId,SensorId,Sequence,Occupied,Accepted,ReceivedAt) VALUES(NEWID(),@sensor,101,0,0,@at); SELECT CAST(SCOPE_IDENTITY() AS bigint)",new{sensor,at=period.StartUtc});
        var before=await db.Scalar<long>("INSERT dbo.SensorEvents(EventId,SensorId,Sequence,Occupied,Accepted,ReceivedAt) VALUES(NEWID(),@sensor,102,0,0,DATEADD(MILLISECOND,-1,CONVERT(datetime2(3),@at))); SELECT CAST(SCOPE_IDENTITY() AS bigint)",new{sensor,at=period.StartUtc});
        var day=await admin.Read($"/operator/spots/{spot}/timeline?category=Sensor&from={ReportPeriod.Today:yyyy-MM-dd}&to={ReportPeriod.Today:yyyy-MM-dd}");var keys=day.GetProperty("items").EnumerateArray().Select(x=>x.GetProperty("eventKey").GetString()).ToArray();check(keys.Contains("signal:"+boundary)&&!keys.Contains("signal:"+before),"timeline honors Kyiv midnight with half-open UTC boundaries");
        await db.Execute("DECLARE @n int=0; WHILE @n<60 BEGIN INSERT dbo.SensorEvents(EventId,SensorId,Sequence,Occupied,Accepted) VALUES(NEWID(),@sensor,1000+@n,0,0); SET @n+=1; END",new{sensor});
        var p1=await admin.Read($"/operator/spots/{spot}/timeline?category=Sensor");var p2=await admin.Read($"/operator/spots/{spot}/timeline?category=Sensor&page=2");
        var first=p1.GetProperty("items").EnumerateArray().Select(x=>x.GetProperty("eventKey").GetString()).ToArray();var second=p2.GetProperty("items").EnumerateArray().Select(x=>x.GetProperty("eventKey").GetString()).ToArray();check(first.Length==50&&second.Length>0&&!first.Intersect(second).Any(),"timeline pagination uses deterministic event keys without duplicates");

        var prefix="Пошук-"+Guid.NewGuid().ToString("N")[..8];
        await db.Execute("DECLARE @n int=0; WHILE @n<121 BEGIN INSERT dbo.SupportTickets(UserId,Kind,Subject,Status) VALUES(@user,'General',@prefix+CONVERT(nvarchar(10),@n),'Closed');SET @n+=1; END",new{user,prefix});
        var own=(await Good(d,"/tickets",new{subject="Literal %_[\\",message="Перевірка буквальних символів",feeId=(int?)null})).GetProperty("id").GetInt32();
        var foreign=(await Good(other,"/tickets",new{subject="Чуже звернення",message="Приватне повідомлення",feeId=(int?)null})).GetProperty("id").GetInt32();
        check((await anonymous.Get("/tickets/search")).StatusCode==HttpStatusCode.Unauthorized,"ticket search requires authentication");
        check((await d.Get("/operator/tickets/search")).StatusCode==HttpStatusCode.Forbidden,"driver cannot search all customer tickets");
        check(!(await d.Read("/tickets/search?q="+foreign)).GetProperty("items").EnumerateArray().Any(x=>x.GetProperty("id").GetInt32()==foreign),"ticket search cannot reveal another customer's request");
        var literal=await d.Read("/tickets/search?q="+Uri.EscapeDataString("%_[\\"));check(literal.GetProperty("total").GetInt32()==1&&literal.GetProperty("items")[0].GetProperty("id").GetInt32()==own,"ticket search escapes LIKE wildcards as literal text");
        check((await d.Read("/tickets/search?q="+Uri.EscapeDataString("' OR 1=1--"))).GetProperty("total").GetInt32()==0,"ticket search remains parameterized against SQL injection");
        var last=await d.Read("/tickets/search?status=Closed&q="+Uri.EscapeDataString(prefix)+"&page=7");check(last.GetProperty("total").GetInt32()==121&&last.GetProperty("items").GetArrayLength()==1,"ticket search reaches history beyond old 100-ticket limit");
        check((await d.Read("/tickets/search?status=Closed&q="+Uri.EscapeDataString(prefix)+"&page=999")).GetProperty("page").GetInt32()==7,"ticket pagination clamps to last available page");
        await Good(admin,$"/tickets/{own}/reply",new{message="Прийнято в роботу",status="InProgress"});
        check((await admin.Read("/operator/tickets/search?status=InProgress&q="+own)).GetProperty("items").EnumerateArray().Any(x=>x.GetProperty("id").GetInt32()==own),"operator can combine status and ticket-number search");
        var tariff=await db.Scalar<int>("SELECT Id FROM dbo.Tariffs WHERE ZoneId=@zone AND ValidTo IS NULL",new{zone});var reference=Guid.NewGuid().ToString("N")[..8];
        var expired=await db.Scalar<int>("INSERT dbo.Bookings(UserId,SpotId,VehicleId,Status,CreatedAt,ScheduledAt,ExpiresAt,ClosedAt,Reference,TariffId,ReservedRate,NoShowFee,FinancialVersion) VALUES(@user,@spot,@car,'Expired',DATEADD(HOUR,-2,SYSUTCDATETIME()),DATEADD(HOUR,-1,SYSUTCDATETIME()),DATEADD(MINUTE,-45,SYSUTCDATETIME()),SYSUTCDATETIME(),@reference,@tariff,40,40,1);SELECT CAST(SCOPE_IDENTITY() AS int)",new{user,spot,car,reference,tariff});
        var fee=await db.Scalar<int>("INSERT dbo.BookingFees(BookingId,UserId,Amount) VALUES(@expired,@user,40);SELECT CAST(SCOPE_IDENTITY() AS int)",new{expired,user});
        var appeal=(await Good(d,"/tickets",new{subject="Пошук за бронюванням",message="Прошу перевірити обставини",feeId=fee})).GetProperty("id").GetInt32();await Good(admin,$"/tickets/{appeal}/reply",new{message="Передано на погодження",status="AwaitingApproval"});
        var found=await admin.Read("/operator/tickets/search?status=AwaitingApproval&kind=FineAppeal&q="+reference);
        check(found.GetProperty("total").GetInt32()==1&&found.GetProperty("items")[0].GetProperty("id").GetInt32()==appeal,"support combines booking reference, appeal type and approval status");
        check((await other.Read("/tickets/search?q="+reference)).GetProperty("total").GetInt32()==0,"booking-reference search retains ownership protection");
        check((await d.Get("/tickets/search?status=Unknown")).StatusCode==HttpStatusCode.BadRequest&&(await d.Get("/tickets/search?kind=Unknown")).StatusCode==HttpStatusCode.BadRequest,"support rejects invalid filter values");
    }
    private static async Task<JsonElement> Good(Client c,string path,object body){var r=await c.PostReady(path,body);if(!r.IsSuccessStatusCode)throw new Exception(path+" "+r.StatusCode+" "+await r.Content.ReadAsStringAsync());return await Client.Json(r);}
    private static async Task Wait(Func<Task<bool>> condition){for(var i=0;i<45;i++){if(await condition())return;await Task.Delay(500);}throw new Exception("Timeline transition timed out.");}
}
