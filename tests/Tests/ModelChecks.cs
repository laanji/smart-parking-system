using System.Net;
using System.Text.Json;
using Domain;
using Infrastructure;
using Microsoft.Data.SqlClient;

static class ModelChecks
{
    public static async Task Run(string root,string origin,Action<bool,string> check)
    {
        IsolatedSuite.Guard(root);
        var cs=JsonDocument.Parse(File.ReadAllText(Path.Combine(root,"src/Web/appsettings.json"))).RootElement.GetProperty("ConnectionStrings").GetProperty("Database").GetString()!;
        var store=new SqlStore(cs);await using var db=await store.Open();
        var normalized=PersonNameRules.Normalize(new("  Анна   Марія ","О’Ніл-Коваль","  "));
        check(normalized.FirstName=="Анна Марія"&&normalized.LastName=="О’Ніл-Коваль"&&normalized.Patronymic==null,"person names preserve compound words, apostrophes and hyphens; optional patronymic becomes NULL");
        foreach(var input in new[]{new PersonNameInput("","Коваль"),new("Анна",null),new("Анна123","Коваль"),new("<script>","Коваль"),new(new string('А',81),"Коваль")})
        {try{PersonNameRules.Normalize(input);check(false,"invalid name rejected");}catch(BusinessException){check(true,"person-name validation rejects absent, executable, numeric or oversized name part");}}
        var driver=new Client(origin);await driver.Csrf();var email="model-"+Guid.NewGuid().ToString("N")+"@parking.test";
        check((await driver.Post("/auth/register",new{firstName="Анна",email,password="Model-Test-2026-A1"})).StatusCode==HttpStatusCode.BadRequest,"registration requires an explicit surname");
        await HardeningChecks.Good(driver,"/auth/register",new{firstName="  Анна   Марія ",lastName="О’Ніл-Коваль",patronymic="",email,password="Model-Test-2026-A1"});await driver.Csrf();
        var user=(await driver.Read("/me")).GetProperty("user").GetProperty("id").GetInt32();var profile=(await driver.Read("/profile")).GetProperty("account");
        check(profile.GetProperty("firstName").GetString()=="Анна Марія"&&profile.GetProperty("lastName").GetString()=="О’Ніл-Коваль"&&profile.GetProperty("patronymic").ValueKind==JsonValueKind.Null,"registration stores separate normalized person-name attributes");
        check(!profile.GetProperty("nameNeedsReview").GetBoolean()&&profile.GetProperty("fullName").GetString()=="Анна Марія О’Ніл-Коваль","display name is computed from structured attributes without a second stored copy");
        check((await driver.Post("/profile/name",new{firstName="Анна",lastName=" "})).StatusCode==HttpStatusCode.BadRequest,"profile edit rejects an empty surname");
        await HardeningChecks.Good(driver,"/profile/name",new{firstName="Марко",lastName="Коваль",patronymic="Олексійович",userId=1});
        check((await driver.Read("/me")).GetProperty("user").GetProperty("name").GetString()=="Марко Коваль Олексійович","profile update refreshes the signed-in display name");
        check(await db.Scalar<string>("SELECT FirstName FROM dbo.Users WHERE Id=@user",new{user})=="Марко"&&await db.Scalar<string>("SELECT FirstName FROM dbo.Users WHERE Id=1")=="Олексій","profile edit is scoped to the authenticated account and ignores a supplied user ID");
        check(await db.Scalar<int>("SELECT COLUMNPROPERTY(OBJECT_ID('dbo.Users'),'FullName','IsComputed')")==1&&await db.Scalar<int>("SELECT COLUMNPROPERTY(OBJECT_ID('dbo.Users'),'NameNeedsReview','IsComputed')")==1,"SQL stores neither duplicate full-name text nor a mutable migration-review flag");
        try{await db.Execute("UPDATE dbo.Users SET LastName=N' ' WHERE Id=@user",new{user});check(false,"empty stored surname");}catch(SqlException e)when(e.Number==547){check(true,"SQL rejects blank structured names independently of the API");}
        try{await db.Execute("UPDATE dbo.Users SET LegacyDisplayName=N'Інший рядок' WHERE Id=@user",new{user});check(false,"parallel legacy and structured names");}catch(SqlException e)when(e.Number==547){check(true,"SQL prevents contradictory legacy and structured person-name values");}
        try{await db.Execute("INSERT dbo.Users(LegacyDisplayName,Email,PasswordHash) VALUES(N'Новий суцільний ПІБ','bypass-model@parking.test','fixture')");check(false,"new legacy profile");}catch(SqlException e)when(e.Number==51052){check(true,"legacy-name compatibility cannot be used to create a new unstructured profile");}
        check(await db.Scalar<int>("SELECT COUNT(*) FROM sys.columns WHERE object_id=OBJECT_ID('dbo.Vehicles') AND name='CanonicalPlate'")==0,"vehicle registration number has one stored representation");
        var car=(await HardeningChecks.Good(driver,"/vehicles",new{plate="ВВ-1234-АА",label="Тест моделі"})).GetProperty("id").GetInt32();
        check(await db.Scalar<string>("SELECT Plate FROM dbo.Vehicles WHERE Id=@car",new{car})=="BB1234AA","single stored vehicle number still normalizes Cyrillic lookalikes and punctuation");
        check(await db.Scalar<int>("SELECT COUNT(*) FROM sys.tables WHERE name IN('Payments','LeasePayments')")==0&&await db.Scalar<int>("SELECT COUNT(*) FROM sys.tables WHERE name IN('SessionReceipts','LeaseReceipts')")==2,"financial document tables use explicit receipt names");
        check(await db.Scalar<int>("SELECT COUNT(*) FROM sys.columns WHERE object_id IN(OBJECT_ID('dbo.SessionReceipts'),OBJECT_ID('dbo.LeaseReceipts')) AND name IN('IssuedAt','SettlementMethod')")==4,"receipt metadata uses issue time and settlement method");
        var line=File.ReadAllLines(Path.Combine(root,".local/demo-credentials.txt")).Single(x=>x.StartsWith("Administrator:"));var credentials=line[(line.IndexOf(':')+1)..].Split('|',StringSplitOptions.TrimEntries);var admin=new Client(origin);await admin.Csrf();await HardeningChecks.Good(admin,"/auth/login",new{email=credentials[0],password=credentials[1]});await admin.Csrf();
        var zone=(await HardeningChecks.Good(admin,"/admin/zones",new ZoneInput("Перевірка моделі "+Guid.NewGuid().ToString("N")[..8],"Тестова адреса","Тест","Власна фікстура моделі даних",50.46,30.51,false,true,40,1,1000))).GetProperty("id").GetInt32();
        var spot=(await HardeningChecks.Good(admin,$"/admin/zones/{zone}/spots",new SpotInput("M01","Standard"))).GetProperty("id").GetInt32();var sensor=(await HardeningChecks.Good(admin,$"/admin/spots/{spot}/sensor",new SensorInput("MODEL-"+Guid.NewGuid().ToString("N")[..8]))).GetProperty("id").GetInt32();
        await HardeningChecks.Good(admin,$"/operator/sensors/{sensor}/simulate",new{occupied=true});
        var session=0;for(var i=0;i<50;i++){session=await db.Scalar<int>("SELECT Id FROM dbo.ParkingSessions WHERE SpotId=@spot AND ExitAt IS NULL",new{spot});if(session>0)break;await Task.Delay(400);}if(session==0)throw new Exception("Model anonymous arrival timed out.");
        check(await db.Scalar<string>("SELECT IdentityState FROM dbo.ParkingSessions WHERE Id=@session",new{session})=="Unidentified","a physical arrival without a driver is stored as Unidentified");
        try{await db.Execute("UPDATE dbo.ParkingSessions SET IdentityState='Confirmed' WHERE Id=@session",new{session});check(false,"anonymous confirmed state");}catch(SqlException e)when(e.Number==547){check(true,"SQL rejects confirmed identity without an identified driver");}
        await HardeningChecks.Good(admin,$"/operator/sensors/{sensor}/simulate",new{occupied=false});
        await HardeningRecoveryChecks.WithDatabase(root,cs,"ModelUpgrade",async(legacy,legacyRoot)=>
        {
            foreach(var p in Directory.GetFiles(Path.Combine(legacyRoot,"database"),"*.sql").Where(p=>int.TryParse(Path.GetFileName(p).Split('_')[0],out var v)&&v>11))File.Move(p,p+".pending");
            await DatabaseBootstrapper.Initialize(legacy,legacyRoot,false);await using var old=await legacy.Open();
            const string oldName="Анна Марія де ла Крус";
            await old.Execute("""
                INSERT dbo.Users(FullName,Email,PasswordHash) VALUES(@oldName,'legacy-model@parking.test','fixture');INSERT dbo.UserRoles VALUES(1,'Driver');
                INSERT dbo.Vehicles(Plate,CanonicalPlate) VALUES('AA7654BB','AA7654BB');INSERT dbo.VehicleAccess(VehicleId,UserId,Label,AccessRole) VALUES(1,1,N'Авто','Owner');
                INSERT dbo.Zones(Name,Address,District,Description,Location,CityId) VALUES(N'Архівна зона',N'Адреса',N'Район',N'Фікстура',geography::Point(50.46,30.51,4326),1);
                INSERT dbo.Spots(ZoneId,Number,TypeCode) VALUES(1,'M01','Standard');INSERT dbo.Tariffs(ZoneId,HourlyRate) VALUES(1,60);
                INSERT dbo.ParkingSessions(SpotId,UserId,VehicleId,TariffId,HourlyRate,EntryAt,ExitAt,BillableMinutes,TotalCost,ManualIdentified,IdentityState)
                VALUES(1,1,1,1,60,DATEADD(MINUTE,-12,SYSUTCDATETIME()),SYSUTCDATETIME(),12,12,1,'Confirmed');
                INSERT dbo.WalletEntries(UserId,Kind,Amount,OperationKey) VALUES(1,'TopUp',100,'legacy-model-topup');INSERT dbo.WalletEntries(UserId,Kind,Amount,OperationKey,SessionId) VALUES(1,'SessionDebit',-12,'legacy-model-debit',1);
                INSERT dbo.Payments(SessionId,Amount,Reference) VALUES(1,12,'LEGACY-MODEL');
                """,new{oldName});
            var paidAt=await old.Scalar<DateTime>("SELECT PaidAt FROM dbo.Payments WHERE Id=1");
            foreach(var p in Directory.GetFiles(Path.Combine(legacyRoot,"database"),"*.pending"))File.Move(p,p[..^8]);
            await DatabaseBootstrapper.Initialize(legacy,legacyRoot,false);
            check(await old.Scalar<string>("SELECT FullName FROM dbo.Users WHERE Id=1")==oldName&&await old.Scalar<bool>("SELECT NameNeedsReview FROM dbo.Users WHERE Id=1"),"upgrade preserves ambiguous imported names exactly and requests user confirmation instead of guessing");
            check(await old.Scalar<string>("SELECT Plate FROM dbo.Vehicles WHERE Id=1")=="AA7654BB"&&await old.Scalar<int>("SELECT COUNT(*) FROM dbo.VehicleAccess")==1,"removing canonical-number duplication preserves physical identity and access");
            check(await old.Scalar<decimal>("SELECT Amount FROM dbo.SessionReceipts WHERE Id=1")==12&&await old.Scalar<DateTime>("SELECT IssuedAt FROM dbo.SessionReceipts WHERE Id=1")==paidAt&&await old.Scalar<decimal>("SELECT SUM(Amount) FROM dbo.WalletEntries WHERE UserId=1")==88,"receipt migration preserves amounts, issue timestamps and wallet balance");
            try{await old.Execute("UPDATE dbo.SessionReceipts SET IssuedAt=DATEADD(DAY,1,IssuedAt) WHERE Id=1");check(false,"receipt timestamp altered");}catch(SqlException e)when(e.Number==51051){check(true,"issued session-receipt timestamps cannot be rewritten");}
            try{await old.Execute("DELETE dbo.SessionReceipts WHERE Id=1");check(false,"receipt deleted");}catch(SqlException e)when(e.Number==51051){check(true,"issued session receipts cannot be deleted");}
            await legacy.UpdatePersonName(1,new("Анна Марія","де ла Крус"));
            check(await old.Scalar<string>("SELECT FullName FROM dbo.Users WHERE Id=1")==oldName&&!await old.Scalar<bool>("SELECT NameNeedsReview FROM dbo.Users WHERE Id=1")&&await old.Scalar<int>("SELECT COUNT(*) FROM dbo.Users WHERE LegacyDisplayName IS NOT NULL")==0,"confirming an imported profile removes the transitional legacy value");
            await DatabaseBootstrapper.Initialize(legacy,legacyRoot,false);
            check(await old.Scalar<int>("SELECT COUNT(*) FROM dbo.SessionReceipts")==1&&await old.Scalar<int>("SELECT COUNT(*) FROM sys.foreign_keys WHERE is_disabled=1 OR is_not_trusted=1")==0,"migration retry preserves receipt identity and trusted foreign keys");
        });
    }
}
