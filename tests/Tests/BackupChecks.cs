using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Infrastructure;
using Microsoft.Data.SqlClient;

static class BackupChecks
{
    public static async Task Run(string root,Action<bool,string> check)
    {
        IsolatedSuite.Guard(root);
        var cs=new SqlConnectionStringBuilder(JsonDocument.Parse(File.ReadAllText(Path.Combine(root,"src/Web/appsettings.json"))).RootElement.GetProperty("ConnectionStrings").GetProperty("Database").GetString());
        var original=cs.InitialCatalog;var token=Guid.NewGuid().ToString("N");var target="RushRestoreTest_"+token;
        var store=new SqlStore(cs.ConnectionString);await using var source=await store.Open();
        var counts=await Counts(source);var financial=await Financial(source);var schema=await Schema(source);
        cs.InitialCatalog="master";await using var master=new SqlSession(new SqlConnection(cs.ConnectionString));await master.Connection.OpenAsync();
        var backupDir=await master.Scalar<string>("SELECT CONVERT(nvarchar(4000),SERVERPROPERTY('InstanceDefaultBackupPath'))");
        if(string.IsNullOrWhiteSpace(backupDir))throw new Exception("SQL Server has no default backup directory.");
        var backup=Path.Combine(backupDir,"RUSH_test_"+token+".bak");
        check(target!=original&&original.StartsWith("RushIntegrationTest_"),"restore target is separate from both source and production database");
        try
        {
            await master.Execute($"BACKUP DATABASE [{original}] TO DISK=@backup WITH COPY_ONLY,INIT,CHECKSUM",new{backup},commandTimeoutSeconds:180);
            await master.Execute("RESTORE VERIFYONLY FROM DISK=@backup WITH CHECKSUM",new{backup},commandTimeoutSeconds:180);check(true,"backup media checksum verified");
            var files=await master.Query("RESTORE FILELISTONLY FROM DISK=@backup",new{backup});
            if(files.Count!=2||files.Count(f=>f.Text("Type")=="D")!=1||files.Count(f=>f.Text("Type")=="L")!=1)throw new Exception("Expected one data file and one log file.");
            var data=Path.Combine(await master.Scalar<string>("SELECT CONVERT(nvarchar(4000),SERVERPROPERTY('InstanceDefaultDataPath'))"),target+".mdf");
            var log=Path.Combine(await master.Scalar<string>("SELECT CONVERT(nvarchar(4000),SERVERPROPERTY('InstanceDefaultLogPath'))"),target+"_log.ldf");
            await master.Execute($"RESTORE DATABASE [{target}] FROM DISK=@backup WITH MOVE @logicalData TO @data,MOVE @logicalLog TO @log,CHECKSUM,RECOVERY",new{backup,logicalData=files.Single(f=>f.Text("Type")=="D").Text("LogicalName"),logicalLog=files.Single(f=>f.Text("Type")=="L").Text("LogicalName"),data,log},commandTimeoutSeconds:180);
            cs.InitialCatalog=target;await using var restored=await new SqlStore(cs.ConnectionString).Open();
            check(await Counts(restored)==counts,"restored row counts match every source table");
            check(await Schema(restored)==schema,"restored table columns match source");
            check(await Financial(restored)==financial,"restored bookings, receipts, balances, holds, decisions and support history match exactly");
            check(await restored.Scalar<int>("SELECT COUNT(*) FROM sys.foreign_keys WHERE is_disabled=1 OR is_not_trusted=1")==0,"restored foreign keys remain trusted and enabled");
            check(await restored.Scalar<int>("SELECT COUNT(*) FROM dbo.FeeRefunds r LEFT JOIN dbo.WalletEntries w ON w.FeeId=r.FeeId AND w.Kind='NoShowRefund' WHERE (r.Amount>0 AND (w.Id IS NULL OR w.Amount<>r.Amount)) OR (r.Amount=0 AND w.Id IS NOT NULL)")==0,"restored refunds match wallet ledger including zero-paid waivers");
            await restored.Execute($"DBCC CHECKDB([{target}]) WITH NO_INFOMSGS,ALL_ERRORMSGS",commandTimeoutSeconds:180);check(true,"restored database passes DBCC CHECKDB");
            Console.WriteLine("Verified test backup retained at SQL Server: "+backup);
        }
        finally
        {
            SqlConnection.ClearAllPools();if(target=="RushRestoreTest_"+token&&target!=original)await master.Execute($"IF DB_ID(@target) IS NOT NULL BEGIN ALTER DATABASE [{target}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;DROP DATABASE [{target}];END",new{target});
        }
    }
    private static async Task<string> Counts(SqlSession db)
    {
        var tables=await db.Query("SELECT name FROM sys.tables WHERE schema_id=SCHEMA_ID('dbo') ORDER BY name");var data=new StringBuilder();
        foreach(var t in tables){var name=t.Text("name");if(!name.All(c=>char.IsLetterOrDigit(c)||c=='_'))throw new Exception("Unexpected table identifier.");data.Append(name).Append(':').Append(await db.Scalar<long>($"SELECT COUNT_BIG(*) FROM dbo.[{name}]")).Append(';');}return data.ToString();
    }
    private static Task<string> Schema(SqlSession db)=>db.Scalar<string>("SELECT (SELECT t.name TableName,c.name ColumnName,ty.name TypeName,c.max_length,c.precision,c.scale,c.is_nullable FROM sys.tables t JOIN sys.columns c ON c.object_id=t.object_id JOIN sys.types ty ON ty.user_type_id=c.user_type_id WHERE t.schema_id=SCHEMA_ID('dbo') ORDER BY t.name,c.column_id FOR JSON PATH) AS Data");
    private static async Task<string> Financial(SqlSession db)
    {
        var content=new StringBuilder();foreach(var name in new[]{"SchemaMigrations","Users","Bookings","BookingChanges","BookingFees","FeeRefunds","WalletEntries","WalletHolds","ParkingSessions","SessionReceipts","Leases","LeaseReceipts","LeaseRefunds","SupportTickets","SupportMessages","Vehicles","VehicleAccess","VehicleInvitations","SessionDisputes","SessionRefunds","BookingAvailabilityChecks","ServiceInterruptions","EmailVerificationTokens","PaymentMethods","CardVerifications","ParkingBarriers","BarrierCommands","BarrierEvents","CameraEvents","DeviceSessions"})
            content.Append(name).Append(await db.Scalar<string>($"SELECT (SELECT * FROM dbo.[{name}] ORDER BY {(name=="SchemaMigrations"?"Version":name=="VehicleAccess"?"VehicleId,UserId":name=="CameraEvents"?"EventId":"Id")} FOR JSON PATH,INCLUDE_NULL_VALUES) AS Data"));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content.ToString())));
    }
}
