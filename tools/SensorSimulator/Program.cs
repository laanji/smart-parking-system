using System.Net.Http.Json;
using System.Text.Json;
const string origin="http://localhost:5080";
var root=Directory.GetCurrentDirectory();while(!Directory.Exists(Path.Combine(root,"database")))root=Directory.GetParent(root)?.FullName??throw new Exception("Run from project folder");
using var http=new HttpClient{BaseAddress=new Uri(origin)};
http.DefaultRequestHeaders.Add("X-Sensor-Key",(await File.ReadAllTextAsync(Path.Combine(root,".local","sensor-key.txt"))).Trim());
async Task<(Guid? Session,long Next)> Device(int id,bool sensor)
{
    var status=await http.GetFromJsonAsync<JsonElement>("/api/device-sessions?"+(sensor?"sensorId=":"barrierId=")+id);
    Guid? session=status.GetProperty("deviceSessionId").ValueKind==JsonValueKind.Null?null:status.GetProperty("deviceSessionId").GetGuid();
    var last=status.GetProperty("lastSequence").GetInt64();return(session,session.HasValue?checked(last+1):Math.Max(DateTime.UtcNow.Ticks,last+1));
}
string route;object packet;
if(args.Length==2&&args[0] is "restart-sensor" or "restart-barrier"&&int.TryParse(args[1],out var restart))
{route="device-sessions";packet=new{sensorId=args[0]=="restart-sensor"?(int?)restart:null,barrierId=args[0]=="restart-barrier"?(int?)restart:null,requestId=Guid.NewGuid()};}
else if(args.Length==4&&args[0]=="barrier"&&int.TryParse(args[1],out var barrier)&&(args[2]=="-"||Guid.TryParse(args[2],out _))&&args[3] is "Raised" or "Lowered" or "Unknown" or "Fault")
{var d=await Device(barrier,false);route="barrier-telemetry";packet=new{barrierId=barrier,eventId=Guid.NewGuid(),sequence=d.Next,deviceSessionId=d.Session,commandId=args[2]=="-"?(Guid?)null:Guid.Parse(args[2]),state=args[3]};}
else if(args.Length==3&&args[0]=="camera"&&int.TryParse(args[1],out var zone))
{route="camera-telemetry";packet=new{eventId=Guid.NewGuid(),zoneId=zone,plate=args[2]};}
else if(args.Length==2&&int.TryParse(args[0],out var sensor)&&args[1] is "occupied" or "free")
{var d=await Device(sensor,true);route="telemetry";packet=new{sensorId=sensor,eventId=Guid.NewGuid(),sequence=d.Next,deviceSessionId=d.Session,occupied=args[1]=="occupied",battery=100};}
else{Console.WriteLine("Usage: <sensor-id> occupied|free; restart-sensor <id>; restart-barrier <id>; barrier <id> <command-guid|-> Raised|Lowered|Unknown|Fault; camera <zone-id> <plate>");Environment.ExitCode=1;return;}
var response=await http.PostAsJsonAsync("/api/"+route,packet);Console.WriteLine($"HTTP {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
Console.WriteLine("Local emulator. A restarted device begins a new server-authorized session; old-session packets cannot restore access. Camera input is an already-recognized plate, not OCR.");
if(!response.IsSuccessStatusCode)Environment.ExitCode=1;
