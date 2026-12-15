using System.Security.Cryptography;
using Microsoft.Data.SqlClient;
namespace Infrastructure;

public static class RuntimeDatabase
{
    public static async Task<SqlStore> Configure(SqlStore bootstrap,string root)
    {
        var path=Path.Combine(root,".local","runtime-db-key.txt");Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if(!File.Exists(path))await File.WriteAllTextAsync(path,Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
        var password=(await File.ReadAllTextAsync(path)).Trim();
        if(password.Length!=64||!password.All(Uri.IsHexDigit))throw new InvalidOperationException("Некоректний локальний ключ доступу до БД.");
        await using(var db=await bootstrap.Open())
        {
            var exists=await db.Scalar<int>("SELECT COUNT(*) FROM sys.database_principals WHERE name='rush_runtime' AND type='A'");
            if(exists==0)await db.Execute("CREATE APPLICATION ROLE rush_runtime WITH PASSWORD='"+password+"',DEFAULT_SCHEMA=dbo");
            else await db.Execute("ALTER APPLICATION ROLE rush_runtime WITH PASSWORD='"+password+"'");
            await db.Execute("GRANT SELECT,INSERT,UPDATE,DELETE ON SCHEMA::dbo TO rush_runtime; DENY UPDATE,DELETE ON dbo.AuditLog TO rush_runtime; DENY ALTER ON SCHEMA::dbo TO rush_runtime;");
        }
        var connection=new SqlConnectionStringBuilder(bootstrap.ConnectionString){Pooling=false};
        return new SqlStore(connection.ConnectionString,password);
    }
}
