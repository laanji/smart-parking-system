using Domain;
using Infrastructure;
using Microsoft.Data.SqlClient;

static class HardeningRecoveryChecks
{
    public static async Task Run(string parent,string sourceConnection,Action<bool,string> check)
    {
        await WithDatabase(parent,sourceConnection,"Recovery",async(store,root)=>
        {
            await DatabaseBootstrapper.Initialize(store,root,true);await using var db=await store.Open();
            var user=(await store.FindUser("driver@smartparking.local"))!.Id;var car=await db.Scalar<int>("SELECT TOP(1) VehicleId FROM dbo.VehicleAccess WHERE UserId=@user",new{user});
            var spot=await db.Scalar<int>("SELECT TOP(1) s.Id FROM dbo.Spots s JOIN dbo.Sensors se ON se.SpotId=s.Id WHERE s.IsBlocked=0 AND se.RawOccupied=0 AND se.StableOccupied=0 AND se.IsEnabled=1 AND se.IsSimulated=1 ORDER BY s.Id");
            var verification=await store.IssueEmailVerification(user);
            await store.VerifyEmail(user,verification);
            await store.VerifyDemoCard(user,"Success",Guid.NewGuid());
            await store.DemoHeartbeat();await store.TopUp(user,1000,Guid.NewGuid());var run=await store.BeginServiceRun();
            var booking=System.Text.Json.JsonSerializer.SerializeToElement(await store.CreateBooking(user,spot,car,DateTimeOffset.UtcNow.AddHours(2))).GetProperty("id").GetInt32();
            await store.EndServiceRun(run);
            await db.Execute("UPDATE dbo.ServiceRuns SET StartedAt=DATEADD(HOUR,-3,SYSUTCDATETIME()),LastHeartbeatAt=DATEADD(HOUR,-2,SYSUTCDATETIME()),StoppedAt=DATEADD(HOUR,-2,SYSUTCDATETIME()) WHERE Id=@run;UPDATE dbo.Bookings SET CreatedAt=DATEADD(HOUR,-3,SYSUTCDATETIME()),ScheduledAt=DATEADD(HOUR,-1,SYSUTCDATETIME()),ExpiresAt=DATEADD(MINUTE,-45,SYSUTCDATETIME()) WHERE Id=@booking;UPDATE dbo.Sensors SET LastSeenAt=DATEADD(HOUR,-2,SYSUTCDATETIME()) WHERE SpotId=@spot",new{run,booking,spot});
            var restarted=await store.BeginServiceRun();await store.CheckJourneyContinuity(true);await store.DemoHeartbeat();await store.ExpireDueBookings();
            check(await db.Scalar<int>("SELECT COUNT(*) FROM dbo.BookingFees WHERE BookingId=@booking",new{booking})==0&&await db.Scalar<bool>("SELECT ServiceIssue FROM dbo.Bookings WHERE Id=@booking",new{booking}),"restart waives no-show for an arrival window entirely inside downtime even after fresh demo heartbeat");
            check(await db.Scalar<int>("SELECT COUNT(*) FROM dbo.ServiceInterruptions WHERE DetectedBy=@restarted",new{restarted})==1,"service restart records a persistent availability interval");
            var wallet=System.Text.Json.JsonSerializer.SerializeToElement(await store.Wallet(user));check(wallet.GetProperty("Balance").GetDecimal()==1000&&wallet.GetProperty("Held").GetDecimal()==0,"downtime expiry releases the guarantee without charging the driver");
            booking=System.Text.Json.JsonSerializer.SerializeToElement(await store.CreateBooking(user,spot,car,DateTimeOffset.UtcNow.AddHours(2))).GetProperty("id").GetInt32();
            await db.Execute("UPDATE dbo.ServiceRuns SET StartedAt=DATEADD(MINUTE,-30,SYSUTCDATETIME()),LastHeartbeatAt=DATEADD(MINUTE,-15,SYSUTCDATETIME()) WHERE Id=@restarted;UPDATE dbo.Bookings SET CreatedAt=DATEADD(MINUTE,-20,SYSUTCDATETIME()),ScheduledAt=DATEADD(MINUTE,-10,SYSUTCDATETIME()),ExpiresAt=DATEADD(MINUTE,-1,SYSUTCDATETIME()) WHERE Id=@booking",new{restarted,booking});
            await store.ServiceHeartbeat(restarted);await store.ExpireDueBookings();
            check(await db.Scalar<int>("SELECT COUNT(*) FROM dbo.BookingFees WHERE BookingId=@booking",new{booking})==0,"missing worker heartbeats waive affected no-shows without process restart");
        });
        await WithDatabase(parent,sourceConnection,"VehicleUpgrade",async(store,root)=>
        {
            var all=Directory.GetFiles(Path.Combine(root,"database"),"*.sql");foreach(var p in all.Where(p=>int.TryParse(Path.GetFileName(p).Split('_')[0],out var n)&&n>7))File.Move(p,p+".pending");
            await DatabaseBootstrapper.Initialize(store,root,false);await using var db=await store.Open();
            await db.Execute("""
                INSERT dbo.Users(FullName,Email,PasswordHash) VALUES(N'Перший власник','legacy-one@parking.test','fixture'),(N'Другий користувач','legacy-two@parking.test','fixture');
                INSERT dbo.UserRoles(UserId,RoleCode) SELECT Id,'Driver' FROM dbo.Users;
                INSERT dbo.Vehicles(UserId,Plate,Label) VALUES(1,N'AA1234BB',N'Основне авто'),(2,N'AA 1234 BB',N'Спільне авто');
                UPDATE dbo.Users SET DefaultVehicleId=Id;
                INSERT dbo.Zones(Name,Address,District,Description,Location,CityId) VALUES(N'Архівна парковка',N'Адреса',N'Район',N'Міграційна фікстура',geography::Point(50.46,30.51,4326),1);
                INSERT dbo.Spots(ZoneId,Number,TypeCode) VALUES(1,'L01','Standard');INSERT dbo.Tariffs(ZoneId,HourlyRate) VALUES(1,60);
                INSERT dbo.Bookings(UserId,SpotId,VehicleId,Status,CreatedAt,ScheduledAt,ExpiresAt,ClosedAt,Reference,TariffId,ReservedRate)
                VALUES(2,1,2,'Fulfilled',DATEADD(DAY,-3,SYSUTCDATETIME()),DATEADD(DAY,-3,SYSUTCDATETIME()),DATEADD(MINUTE,15,DATEADD(DAY,-3,SYSUTCDATETIME())),DATEADD(MINUTE,1,DATEADD(DAY,-3,SYSUTCDATETIME())),'LEGACY01',1,60);
                INSERT dbo.ParkingSessions(SpotId,BookingId,UserId,VehicleId,TariffId,HourlyRate,EntryAt,ExitAt,BillableMinutes,TotalCost)
                VALUES(1,1,2,2,1,60,DATEADD(DAY,-3,SYSUTCDATETIME()),DATEADD(MINUTE,10,DATEADD(DAY,-3,SYSUTCDATETIME())),10,10);
                INSERT dbo.WalletEntries(UserId,Kind,Amount,OperationKey) VALUES(2,'TopUp',50,'legacy-topup');
                INSERT dbo.WalletEntries(UserId,Kind,Amount,OperationKey,SessionId) VALUES(2,'SessionDebit',-10,'legacy-debit',1);
                INSERT dbo.Payments(SessionId,Amount,Reference) VALUES(1,10,'LEGACY-PAYMENT');
                """);
            foreach(var p in Directory.GetFiles(Path.Combine(root,"database"),"*.pending"))File.Move(p,p[..^8]);
            await DatabaseBootstrapper.Initialize(store,root,false);
            check(await db.Scalar<int>("SELECT COUNT(*) FROM dbo.Vehicles")==1&&await db.Scalar<int>("SELECT COUNT(*) FROM dbo.VehicleAccess")==2,"upgrade merges legacy plate duplicates while preserving both access relationships");
            check(await db.Scalar<int>("SELECT VehicleId FROM dbo.Bookings WHERE Id=1")==1&&await db.Scalar<int>("SELECT VehicleId FROM dbo.ParkingSessions WHERE Id=1")==1&&await db.Scalar<int>("SELECT DefaultVehicleId FROM dbo.Users WHERE Id=2")==1,"upgrade remaps historical booking, session and default-vehicle references consistently");
            check(await db.Scalar<decimal>("SELECT SUM(Amount) FROM dbo.WalletEntries WHERE UserId=2")==40&&await db.Scalar<decimal>("SELECT Amount FROM dbo.SessionReceipts WHERE Id=1")==10,"vehicle migration preserves wallet journal and original receipt amount");
            check(await db.Scalar<int>("SELECT COUNT(*) FROM sys.foreign_keys WHERE is_disabled=1 OR is_not_trusted=1")==0,"upgraded legacy relationships remain trusted and checked");
        });
    }
    internal static async Task WithDatabase(string parent,string source,string category,Func<SqlStore,string,Task> action)
    {
        var token=Guid.NewGuid().ToString("N");var name="RushHardening"+category+"_"+token;var root=Path.GetFullPath(Path.Combine(parent,".local","hardening-"+token));var cs=new SqlConnectionStringBuilder(source);var original=cs.InitialCatalog;cs.InitialCatalog=name;
        Directory.CreateDirectory(Path.Combine(root,"database"));foreach(var f in Directory.GetFiles(Path.Combine(parent,"database"),"*.sql"))File.Copy(f,Path.Combine(root,"database",Path.GetFileName(f)));
        try{await action(new SqlStore(cs.ConnectionString),root);}
        finally
        {
            SqlConnection.ClearAllPools();if(name=="RushHardening"+category+"_"+token&&name!=original){cs.InitialCatalog="master";await using var db=new SqlSession(new SqlConnection(cs.ConnectionString));await db.Connection.OpenAsync();await db.Execute($"IF DB_ID(@name) IS NOT NULL BEGIN ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;DROP DATABASE [{name}];END",new{name});}
            var expected=Path.GetFullPath(Path.Combine(parent,".local","hardening-"+token));if(root==expected&&root.StartsWith(Path.GetFullPath(Path.Combine(parent,".local"))+Path.DirectorySeparatorChar)&&Directory.Exists(root))Directory.Delete(root,true);
        }
    }
}
