using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using Infrastructure;
using Microsoft.Data.SqlClient;

static class IsolatedSuite
{
    public static bool Requested(string[] args) => args.Any(a => new[] { "--integration", "--journey", "--completion", "--backup", "--observability", "--hardening", "--model", "--access", "--consistency", "--all" }.Contains(a));
    public static void Guard(string root)
    {
        var token = Environment.GetEnvironmentVariable("RUSH_TEST_TOKEN");
        var cs = JsonDocument.Parse(File.ReadAllText(Path.Combine(root,"src/Web/appsettings.json"))).RootElement.GetProperty("ConnectionStrings").GetProperty("Database").GetString();
        if (token == null || token.Length != 32 || !token.All(Uri.IsHexDigit) || new SqlConnectionStringBuilder(cs).InitialCatalog != "RushIntegrationTest_" + token)
            throw new Exception("Integration checks require a generated, isolated SQL Server database.");
    }
    public static async Task Run(string[] args)
    {
        if (args.Any(a => a.StartsWith("http",StringComparison.OrdinalIgnoreCase))) throw new Exception("External API targets are disabled. Tests start their own isolated server.");
        var source = Directory.GetCurrentDirectory(); while(!Directory.Exists(Path.Combine(source,"database"))) source=Directory.GetParent(source)?.FullName ?? throw new Exception("Run from project root.");
        var token=Guid.NewGuid().ToString("N"); var name="RushIntegrationTest_"+token;
        var root=Path.GetFullPath(Path.Combine(source,".local","integration-"+token));
        var json=JsonDocument.Parse(File.ReadAllText(Path.Combine(source,"src/Web/appsettings.json")));
        var cs=new SqlConnectionStringBuilder(json.RootElement.GetProperty("ConnectionStrings").GetProperty("Database").GetString());
        var original=cs.InitialCatalog; cs.InitialCatalog=name;
        var credentials=Path.Combine(source,".local/demo-credentials.txt");var before=File.Exists(credentials)?File.ReadAllBytes(credentials):[];
        Process? server=null; Task<string> serverOutput=Task.FromResult("");Task<string> serverErrors=Task.FromResult("");bool success=false;
        try
        {
            Directory.CreateDirectory(Path.Combine(root,"database")); Directory.CreateDirectory(Path.Combine(root,"src/Web"));
            foreach(var f in Directory.GetFiles(Path.Combine(source,"database"),"*.sql"))File.Copy(f,Path.Combine(root,"database",Path.GetFileName(f)));
            using var listener=new TcpListener(IPAddress.Loopback,0); listener.Start();var port=((IPEndPoint)listener.LocalEndpoint).Port;listener.Stop();
            var origin="http://localhost:"+port;
            await File.WriteAllTextAsync(Path.Combine(root,"src/Web/appsettings.json"),JsonSerializer.Serialize(new {ConnectionStrings=new{Database=cs.ConnectionString},Urls=origin,AllowedHosts="localhost;127.0.0.1",Demo=new{Enabled=true,HeartbeatEnabled=true},Logging=new{LogLevel=new{Default="Warning"}}}));
            await Child(source,["build",Path.Combine(source,"src/Web/Web.csproj"),"--no-restore","--disable-build-servers","--output",Path.Combine(root,"server")],null,null);
            var start=new ProcessStartInfo("dotnet"){WorkingDirectory=source,UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};
            start.ArgumentList.Add(Path.Combine(root,"server/Web.dll"));start.Environment["RUSH_DATA_ROOT"]=root;
            // Never inherit a production connection-string override into the isolated server.
            start.Environment["ConnectionStrings__Database"]=cs.ConnectionString;start.Environment["Urls"]=origin;
            server=Process.Start(start)!;var output=serverOutput=server.StandardOutput.ReadToEndAsync();var errors=serverErrors=server.StandardError.ReadToEndAsync();
            using var http=new HttpClient{Timeout=TimeSpan.FromSeconds(2)};var ready=false;
            for(var i=0;i<480;i++){if(server.HasExited)throw new Exception("Test server exited: "+await output+await errors);try{if((await http.GetAsync(origin+"/api/health")).IsSuccessStatusCode){ready=true;break;}}catch(HttpRequestException){}catch(TaskCanceledException){}await Task.Delay(500);}
            if(!ready)throw new Exception("Isolated server startup timed out.");
            Console.WriteLine("Isolated SQL Server database: "+name+"; API: "+origin);
            var modes=args.Contains("--all")?new[]{"--integration","--journey","--completion","--observability","--hardening","--model","--access","--consistency","--backup"}:args.Where(a=>a.StartsWith("--")).Distinct().OrderBy(a=>a=="--backup"?1:0).ToArray();
            foreach(var mode in modes){if(mode=="--backup"&&server is {HasExited:false}){server.Kill(true);await server.WaitForExitAsync();}await Child(source,[Assembly.GetExecutingAssembly().Location,mode,origin],root,token);}
            if(!before.SequenceEqual(File.Exists(credentials)?File.ReadAllBytes(credentials):[]))throw new Exception("Real demo credentials were modified.");
            Console.WriteLine("PASS production demo credentials unchanged; all API checks used "+name);success=true;
        }
        finally
        {
            if(server is {HasExited:false}){server.Kill(true);await server.WaitForExitAsync();}server?.Dispose();
            var serverLog=await serverOutput+await serverErrors;
            var logFolder=Path.Combine(source,".local","test-results");Directory.CreateDirectory(logFolder);
            await File.WriteAllTextAsync(Path.Combine(logFolder,token+"-server.log"),serverLog);
            if(!success&&serverLog.Length>0)Console.WriteLine("Server diagnostics: "+serverLog[^Math.Min(12000,serverLog.Length)..]);
            SqlConnection.ClearAllPools();
            if(name=="RushIntegrationTest_"+token&&name!=original)
            {cs.InitialCatalog="master";await using var db=new SqlSession(new SqlConnection(cs.ConnectionString));await db.Connection.OpenAsync();await db.Execute($"IF DB_ID(@name) IS NOT NULL BEGIN ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]; END",new{name});}
            var expected=Path.GetFullPath(Path.Combine(source,".local","integration-"+token));
            if(root==expected&&root.StartsWith(Path.GetFullPath(Path.Combine(source,".local"))+Path.DirectorySeparatorChar)&&Directory.Exists(root))Directory.Delete(root,true);
        }
    }
    private static async Task Child(string source,string[] args,string? root,string? token)
    {
        var start=new ProcessStartInfo("dotnet"){WorkingDirectory=source,UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};foreach(var arg in args)start.ArgumentList.Add(arg);
        if(root!=null){start.Environment["RUSH_TEST_ACTIVE"]="1";start.Environment["RUSH_DATA_ROOT"]=root;start.Environment["RUSH_TEST_TOKEN"]=token;}
        using var process=Process.Start(start)!;
        var logDirectory=Path.Combine(source,".local","test-results");Directory.CreateDirectory(logDirectory);
        var log=Path.Combine(logDirectory,DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff")+"-"+(token??"build")+".log");
        using var logLock=new SemaphoreSlim(1,1);
        async Task Pump(StreamReader reader){while(await reader.ReadLineAsync() is string line){Console.WriteLine(line);await logLock.WaitAsync();try{await File.AppendAllTextAsync(log,line+Environment.NewLine);}finally{logLock.Release();}}}
        var stdout=Pump(process.StandardOutput);var stderr=Pump(process.StandardError);
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(12));
        try{await process.WaitForExitAsync(timeout.Token);}catch(OperationCanceledException){process.Kill(true);throw new Exception("Isolated test timed out; see "+log);}
        await Task.WhenAll(stdout,stderr);if(process.ExitCode!=0)throw new Exception("Test command failed: "+string.Join(' ',args));
    }
}
