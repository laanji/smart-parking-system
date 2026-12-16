using System.Net;
using System.Text.Json;
using Infrastructure;

static class AuthCookieChecks
{
    public static async Task Run(string root,string origin,Action<bool,string> check)
    {
        IsolatedSuite.Guard(root);
        var cs=JsonDocument.Parse(File.ReadAllText(Path.Combine(root,"src/Web/appsettings.json"))).RootElement.GetProperty("ConnectionStrings").GetProperty("Database").GetString()!;
        await using var db=await new SqlStore(cs).Open();
        var email="cookie-identity-"+Guid.NewGuid().ToString("N")+"@parking.test";
        var old=new Client(origin);await old.Csrf();
        await HardeningChecks.Good(old,"/auth/register",new{firstName="Cookie",lastName="Original",email,password="Cookie-Identity-Test-2026-A1"});
        var oldId=(await old.Read("/me")).GetProperty("user").GetProperty("id").GetInt32();
        // Model an address being assigned to a different account, without removing history.
        await db.Execute("UPDATE dbo.Users SET Email=@retired WHERE Id=@oldId",new{retired="retired-"+email,oldId});
        var replacement=new Client(origin);await replacement.Csrf();
        await HardeningChecks.Good(replacement,"/auth/register",new{firstName="Cookie",lastName="Replacement",email,password="Cookie-Identity-Test-2026-A1"});
        var newId=(await replacement.Read("/me")).GetProperty("user").GetProperty("id").GetInt32();
        check(newId!=oldId,"replacement account has a distinct database identity");
        check((await old.Read("/me")).GetProperty("user").ValueKind==JsonValueKind.Null,
            "old cookie is rejected when its email now belongs to a different user id");
        check((await old.Get("/profile")).StatusCode==HttpStatusCode.Unauthorized,
            "rejected old identity cannot read the replacement profile");
        check((await replacement.Get("/profile")).StatusCode==HttpStatusCode.OK,
            "replacement account authenticates normally with its own cookie");
    }
}
