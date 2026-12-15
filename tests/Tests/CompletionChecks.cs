using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Infrastructure;
using Domain;
using Microsoft.Data.SqlClient;

static class CompletionChecks
{
    public static async Task Run(string root,string origin,Action<bool,string> check)
    {
        IsolatedSuite.Guard(root);
        var store=new SqlStore(JsonDocument.Parse(File.ReadAllText(Path.Combine(root,"src/Web/appsettings.json"))).RootElement.GetProperty("ConnectionStrings").GetProperty("Database").GetString()!);
        async Task<Client> Login(string role){var line=File.ReadAllLines(Path.Combine(root,".local/demo-credentials.txt")).Single(x=>x.StartsWith(role+":"));var a=line[(line.IndexOf(':')+1)..].Split('|',StringSplitOptions.TrimEntries);var c=new Client(origin);await c.Csrf();await Good(c,"/auth/login",new{email=a[0],password=a[1]});await c.Csrf();return c;}
        var admin=await Login("Administrator");var op=await Login("Operator");
        var email="completion-"+Guid.NewGuid().ToString("N")+"@parking.test";const string password="Start8A1";
        var d=new Client(origin);await d.Csrf();await Good(d,"/auth/register",new{firstName="Автотест",lastName="Перевірка",email,password});await d.Csrf();
        var user=(await d.Read("/me")).GetProperty("user").GetProperty("id").GetInt32();
        var car=(await Good(d,"/vehicles",new{plate="TC"+Guid.NewGuid().ToString("N")[..8],label="Авто"})).GetProperty("id").GetInt32();
        var foreign=new Client(origin);await foreign.Csrf();await Good(foreign,"/auth/register",new{firstName="Автотест",lastName="Перевірка",email="other-"+Guid.NewGuid().ToString("N")+"@parking.test",password});await foreign.Csrf();
        var foreignCar=(await Good(foreign,"/vehicles",new{plate="TF"+Guid.NewGuid().ToString("N")[..8],label="Авто"})).GetProperty("id").GetInt32();
        await Good(d,"/wallet/top-up",new{amount=250,requestId=Guid.NewGuid()});await Good(foreign,"/wallet/top-up",new{amount=1000,requestId=Guid.NewGuid()});
        var zone=(await Good(admin,"/admin/zones",new ZoneInput("Автотест завершення "+Guid.NewGuid().ToString("N")[..8],"Тестова адреса","Тест","Функціональні перевірки",50.46,30.51,false,true,50,1,1000))).GetProperty("id").GetInt32();
        var spot=(await Good(admin,$"/admin/zones/{zone}/spots",new SpotInput("C01","Standard"))).GetProperty("id").GetInt32();
        var sensor=(await Good(admin,$"/admin/spots/{spot}/sensor",new SensorInput("COMPLETION-"+Guid.NewGuid().ToString("N")[..8]))).GetProperty("id").GetInt32();await Good(admin,$"/operator/sensors/{sensor}/simulate",new{occupied=false});
        var ready=false;
        for(var i=0;i<50;i++){
            var state=(await d.Read("/zones/"+zone)).GetProperty("spots").EnumerateArray().Single(s=>s.GetProperty("id").GetInt32()==spot);
            if(state.GetProperty("status").GetString()=="Free"){ready=true;break;}
            await Task.Delay(400);
        }
        if(!ready)throw new Exception("Completion fixture equipment did not become ready.");
        var at=DateTimeOffset.UtcNow.AddDays(3);var next=at.AddDays(1);
        var booking=(await Good(d,"/bookings",new{spotId=spot,vehicleId=car,arrivalAt=at,requestId=Guid.NewGuid()})).GetProperty("id").GetInt32();
        check((await foreign.Get($"/bookings/{booking}/reschedule/quote?arrivalAt={Uri.EscapeDataString(next.ToString("O"))}")).StatusCode==HttpStatusCode.NotFound,"reschedule quote is owner-only");
        var conflict=(await Good(foreign,"/bookings",new{spotId=spot,vehicleId=foreignCar,arrivalAt=next,requestId=Guid.NewGuid()})).GetProperty("id").GetInt32();
        check((await d.Post($"/bookings/{booking}/reschedule",new{arrivalAt=next,expectedArrivalAt=at,expectedRate=50,requestId=Guid.NewGuid()})).StatusCode==HttpStatusCode.Conflict,"reschedule rejects an occupied arrival window");
        await using var db=await store.Open();
        async Task<bool> Original()=>Math.Abs((await db.Scalar<DateTime>("SELECT ScheduledAt FROM dbo.Bookings WHERE Id=@booking",new{booking})-at.UtcDateTime).TotalMilliseconds)<5&&(await d.Read("/wallet")).GetProperty("held").GetDecimal()==200;
        check(await Original(),"failed reschedule retains original time and guarantee");await Good(foreign,$"/bookings/{conflict}/cancel",new{});
        await Good(admin,$"/admin/zones/{zone}/tariff",new{rate=100});
        var quote=await d.Read($"/bookings/{booking}/reschedule/quote?arrivalAt={Uri.EscapeDataString(next.ToString("O"))}");
        check(quote.GetProperty("additionalHold").GetDecimal()==200&&quote.GetProperty("hourlyRate").GetDecimal()==100,"reschedule quote discloses new tariff and hold difference");
        check((await d.Post($"/bookings/{booking}/reschedule",new{arrivalAt=next,expectedArrivalAt=at,expectedRate=100,requestId=Guid.NewGuid()})).StatusCode==HttpStatusCode.Conflict&&await Original(),"insufficient funds rolls back reschedule and old hold");
        await Good(d,"/wallet/top-up",new{amount=300,requestId=Guid.NewGuid()});var key=Guid.NewGuid();var move=new{arrivalAt=next,expectedArrivalAt=quote.GetProperty("oldArrivalAt").GetDateTimeOffset(),expectedRate=100,requestId=key};
        var responses=await Task.WhenAll(d.Post($"/bookings/{booking}/reschedule",move),d.Post($"/bookings/{booking}/reschedule",move));
        check(responses.All(r=>r.IsSuccessStatusCode)&&await db.Scalar<int>("SELECT COUNT(*) FROM dbo.BookingChanges WHERE BookingId=@booking",new{booking})==1,"concurrent reschedule retry writes one history record");
        check((await d.Read("/wallet")).GetProperty("held").GetDecimal()==400,"reschedule updates the existing hold once");
        check((await d.Post($"/bookings/{booking}/reschedule",new{arrivalAt=next.AddDays(1),expectedArrivalAt=at,expectedRate=100,requestId=Guid.NewGuid()})).StatusCode==HttpStatusCode.Conflict,"stale browser cannot overwrite a newer reschedule");
        check((await d.Post($"/bookings/{booking}/reschedule",new{arrivalAt=next.AddDays(1),expectedArrivalAt=next,expectedRate=100,requestId=key})).StatusCode==HttpStatusCode.BadRequest,"reschedule operation key cannot change payload");
        await Good(d,$"/bookings/{booking}/cancel",new{});
        check((await d.Post($"/bookings/{booking}/reschedule",new{arrivalAt=next.AddDays(1),expectedArrivalAt=next,expectedRate=100,requestId=Guid.NewGuid()})).StatusCode==HttpStatusCode.Conflict,"cancelled booking cannot be rescheduled");
        async Task<int> Fee(decimal amount)
        {
            var tariff=await db.Scalar<int>("SELECT Id FROM dbo.Tariffs WHERE ZoneId=@zone AND ValidTo IS NULL",new{zone});
            var id=await db.Scalar<int>("INSERT dbo.Bookings(UserId,SpotId,VehicleId,Status,CreatedAt,ScheduledAt,ExpiresAt,ClosedAt,Reference,TariffId,ReservedRate,NoShowFee,FinancialVersion) VALUES(@user,@spot,@car,'Expired',DATEADD(HOUR,-2,SYSUTCDATETIME()),DATEADD(HOUR,-1,SYSUTCDATETIME()),DATEADD(MINUTE,-45,SYSUTCDATETIME()),SYSUTCDATETIME(),@reference,@tariff,@amount,@amount,1);SELECT CAST(SCOPE_IDENTITY() AS int)",new{user,spot,car,reference=Guid.NewGuid().ToString("N")[..8],tariff,amount});
            return await db.Scalar<int>("INSERT dbo.BookingFees(BookingId,UserId,Amount) VALUES(@id,@user,@amount);SELECT CAST(SCOPE_IDENTITY() AS int)",new{id,user,amount});
        }
        var fee=await Fee(50);await Good(d,"/wallet/pay-debt",new{});var balance=(await d.Read("/wallet")).GetProperty("balance").GetDecimal();
        var ticket=(await Good(d,"/tickets",new{subject="Оскарження штрафу",message="Місце було недоступне при прибутті",feeId=fee})).GetProperty("id").GetInt32();
        check(ticket>0,"expired no-show booking can open an appeal without a parking visit");
        check((await foreign.Get("/tickets/"+ticket)).StatusCode==HttpStatusCode.NotFound,"another driver cannot read support conversation");
        check((await foreign.Post("/tickets",new{subject="Чужий штраф",message="Спроба доступу",feeId=fee})).StatusCode==HttpStatusCode.NotFound,"another driver cannot appeal someone else's fine");
        check((await Good(d,"/tickets",new{subject="Повтор звернення",message="Повторний запит",feeId=fee})).GetProperty("id").GetInt32()==ticket,"appeal retries reopen the same conversation");
        check((await d.Post($"/tickets/{ticket}/reply",new{message="Змінюю стан",status="Closed"})).StatusCode==HttpStatusCode.Forbidden,"driver cannot set support status");
        check((await op.Post($"/admin/tickets/{ticket}/refund",new{reason="Перевірено обставини"})).StatusCode==HttpStatusCode.Forbidden,"operator cannot approve financial refund");
        check((await admin.Post($"/admin/tickets/{ticket}/refund",new{reason="Передчасне погодження"})).StatusCode==HttpStatusCode.Conflict,"refund requires investigation and approval-ready state");
        await Good(op,$"/tickets/{ticket}/reply",new{message="Перевірили дані датчика, передано адміністратору",status="AwaitingApproval"});
        var refunds=await Task.WhenAll(admin.Post($"/admin/tickets/{ticket}/refund",new{reason="Підтверджено: ".PadRight(500,'а')}),admin.Post($"/admin/tickets/{ticket}/refund",new{reason="Підтверджено: ".PadRight(500,'а')}));
        check(refunds.All(r=>r.IsSuccessStatusCode)&&(await d.Read("/wallet")).GetProperty("balance").GetDecimal()==balance+50,"concurrent approval refunds the paid fine exactly once");
        check(await db.Scalar<int>("SELECT COUNT(*) FROM dbo.WalletEntries WHERE FeeId=@fee AND Kind='NoShowDebit'",new{fee})==1&&await db.Scalar<int>("SELECT COUNT(*) FROM dbo.WalletEntries WHERE FeeId=@fee AND Kind='NoShowRefund'",new{fee})==1,"original fine debit and separate compensating credit remain in ledger");
        check((await d.Read("/tickets/"+ticket)).GetProperty("messages").GetArrayLength()==3,"support preserves customer message, investigation and refund decision");
        var large=await Fee(1000);await Good(d,"/wallet/pay-debt",new{});var partial=await db.Scalar<decimal>("SELECT -SUM(Amount) FROM dbo.WalletEntries WHERE FeeId=@large",new{large});
        check(partial>0&&partial<1000&&(await d.Read("/wallet")).GetProperty("debt").GetDecimal()==1000-partial,"partially paid fine retains only outstanding debt");
        var t2=(await Good(d,"/tickets",new{subject="Оскаржую нарахування",message="Прошу перевірити запис",feeId=large})).GetProperty("id").GetInt32();await Good(op,$"/tickets/{t2}/reply",new{message="Обставини підтверджені",status="AwaitingApproval"});await Good(admin,$"/admin/tickets/{t2}/refund",new{reason="Помилкове нарахування штрафу"});
        check((await d.Read("/wallet")).GetProperty("balance").GetDecimal()==partial&&(await d.Read("/wallet")).GetProperty("debt").GetDecimal()==0,"partial refund returns only collected amount and waives unpaid remainder");await Good(d,"/wallet/pay-debt",new{});
        check((await d.Read("/wallet")).GetProperty("balance").GetDecimal()==partial,"waived fine is not collected again");
        async Task Reject(string sql,string name){try{await db.Execute(sql,new{ticket,fee,user,large});check(false,name);}catch(SqlException){check(true,name);}}
        await Reject("UPDATE dbo.SupportMessages SET Body=N'Зміна історії' WHERE TicketId=@ticket","SQL prevents support history edits");
        await Reject("DELETE dbo.FeeRefunds WHERE FeeId=@fee","SQL prevents refund decision deletion");
        await Reject("INSERT dbo.WalletEntries(UserId,Kind,Amount,OperationKey,FeeId) VALUES(@user,'NoShowDebit',-1,CONVERT(varchar(36),NEWID()),@large)","SQL prevents collecting a waived fine");

        var reportDay=TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow,TimeZoneInfo.FindSystemTimeZoneById("Europe/Kyiv")).ToString("yyyy-MM-dd");
        var report=await admin.Read("/operator/reports?from="+reportDay+"&to="+reportDay);
        var zoneReport=report.GetProperty("zones").EnumerateArray().Single(z=>z.GetProperty("id").GetInt32()==zone);
        check(zoneReport.GetProperty("refunded").GetDecimal()==50+partial,"financial report includes fine refunds in total returns");
        var zeroFee=await Fee(10);var zero=(await Good(d,"/tickets",new{subject="Неоплачений штраф",message="Помилкова неявка",feeId=zeroFee})).GetProperty("id").GetInt32();
        await Good(op,$"/tickets/{zero}/reply",new{message="Помилку підтверджено",status="AwaitingApproval"});
        check((await Good(admin,$"/admin/tickets/{zero}/refund",new{reason="Штраф не мав бути нарахований"})).GetProperty("amount").GetDecimal()==0&&(await d.Read("/wallet")).GetProperty("debt").GetDecimal()==0,"unpaid fine is waived without creating money");
        // Authentication: two devices and expired/used/reset-token races.
        var second=new Client(origin);await second.Csrf();await Good(second,"/auth/login",new{email,password});await second.Csrf();
        check((await d.Post("/auth/password/change",new{currentPassword="Wrong-Password-123",newPassword="New-Password-2026-A1"})).StatusCode==HttpStatusCode.BadRequest,"password change verifies current password");
        check((await d.Post("/auth/password/change",new{currentPassword=password,newPassword="ShortA1"})).StatusCode==HttpStatusCode.BadRequest,"password change enforces strength rules");
        const string changed="ChangeA1";await Good(d,"/auth/password/change",new{currentPassword=password,newPassword=changed});
        check((await second.Get("/profile")).StatusCode==HttpStatusCode.Unauthorized&&(await d.Get("/profile")).StatusCode==HttpStatusCode.Unauthorized,"password change revokes all previous device sessions");
        var anon=new Client(origin);await anon.Csrf();
        var known=await Good(anon,"/auth/password/forgot",new{email});var unknown=await Good(anon,"/auth/password/forgot",new{email="unknown-account@parking.test"});
        check(known.GetRawText()==unknown.GetRawText(),"recovery response does not reveal whether email exists");
        string ReadToken()=>Regex.Match(File.ReadAllText(Directory.GetFiles(Path.Combine(root,".local/mail")).Single(f=>File.ReadAllText(f).Contains("До: "+email))),"#reset=([A-F0-9]{64})").Groups[1].Value;
        var reset=ReadToken();check(reset.Length==64&&await db.Scalar<int>("SELECT COUNT(*) FROM dbo.PasswordResetTokens WHERE TokenHash=@reset",new{reset})==0,"recovery stores only a token hash and delivers link to local mailbox");
        await db.Execute("UPDATE dbo.PasswordResetTokens SET ExpiresAt=DATEADD(HOUR,-1,CreatedAt),CreatedAt=DATEADD(HOUR,-2,CreatedAt) WHERE UserId=@user",new{user});
        check((await anon.Post("/auth/password/reset",new{token=reset,newPassword="Reset9A1"})).StatusCode==HttpStatusCode.BadRequest,"expired password recovery link is rejected");
        foreach(var f in Directory.GetFiles(Path.Combine(root,".local/mail")))if(File.ReadAllText(f).Contains("До: "+email))File.Delete(f);
        await Good(anon,"/auth/password/forgot",new{email});reset=ReadToken();
        var device=new Client(origin);await device.Csrf();await Good(device,"/auth/login",new{email,password=changed});await device.Csrf();
        var resets=await Task.WhenAll(anon.Post("/auth/password/reset",new{token=reset,newPassword="Reset9A1"}),anon.Post("/auth/password/reset",new{token=reset,newPassword="Reset9A1"}));
        check(resets.Count(r=>r.IsSuccessStatusCode)==1&&resets.Count(r=>r.StatusCode==HttpStatusCode.BadRequest)==1,"concurrent password reset consumes one-use token once");
        check((await device.Get("/profile")).StatusCode==HttpStatusCode.Unauthorized,"recovery revokes previous logged-in devices");
        var fresh=new Client(origin);await fresh.Csrf();check((await fresh.Post("/auth/login",new{email,password=changed})).StatusCode==HttpStatusCode.Unauthorized,"old password no longer works after recovery");
        await Good(fresh,"/auth/login",new{email,password="Reset9A1"});await fresh.Csrf();check((await fresh.Get("/profile")).IsSuccessStatusCode,"new password signs in after recovery");
    }
    private static async Task<JsonElement> Good(Client c,string path,object body){var r=await c.PostReady(path,body);if(!r.IsSuccessStatusCode)throw new Exception(path+" "+r.StatusCode+" "+await r.Content.ReadAsStringAsync());return await Client.Json(r);}
}
