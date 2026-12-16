using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;

namespace Infrastructure;

public sealed record AuthUser(int Id, string FullName, string Email, string PasswordHash, bool IsBlocked, string[] Roles, int SecurityVersion);

public static class DatabaseBootstrapper
{
    public static async Task Initialize(SqlStore store, string root, bool demo)
    {
        var builder = new SqlConnectionStringBuilder(store.ConnectionString);
        var database = builder.InitialCatalog;
        if (!Regex.IsMatch(database, "^[A-Za-z][A-Za-z0-9_]{0,100}$")) throw new InvalidOperationException("Некоректна назва БД.");
        builder.InitialCatalog = "master";
        await using (var master = new SqlSession(new SqlConnection(builder.ConnectionString)))
        {
            await master.Connection.OpenAsync();
            await master.Execute($"IF DB_ID(@database) IS NULL CREATE DATABASE [{database}]", new { database });
        }
        await using (var db = await store.Open())
        {
            if (await db.Scalar<int>("SELECT COUNT(*) FROM sys.tables WHERE name='SchemaMigrations'") == 0)
            {
                var script = await File.ReadAllTextAsync(Path.Combine(root, "database", "001_schema.sql"));
                db.Transaction = (SqlTransaction)await db.Connection.BeginTransactionAsync();
                foreach (var batch in Regex.Split(script, @"^GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                    if (!string.IsNullOrWhiteSpace(batch)) await db.Execute(batch, commandTimeoutSeconds:180);
                await db.Transaction.CommitAsync();
                await db.Transaction.DisposeAsync();
                db.Transaction = null;
            }
            var applied = await db.Scalar<int>("SELECT COALESCE(MAX(Version),0) FROM dbo.SchemaMigrations");
            foreach (var migration in Directory.GetFiles(Path.Combine(root, "database"), "*.sql").Order())
            {
                var prefix = Regex.Match(Path.GetFileName(migration), @"^\d+");
                if (!prefix.Success || int.Parse(prefix.Value) <= applied) continue;
                var version = int.Parse(prefix.Value);
                db.Transaction = (SqlTransaction)await db.Connection.BeginTransactionAsync();
                var script = await File.ReadAllTextAsync(migration);
                foreach (var batch in Regex.Split(script, @"^GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                    if (!string.IsNullOrWhiteSpace(batch)) await db.Execute(batch, commandTimeoutSeconds:180);
                await db.Execute("INSERT dbo.SchemaMigrations(Version) VALUES(@version)", new { version });
                await db.Transaction.CommitAsync();
                await db.Transaction.DisposeAsync();
                db.Transaction = null;
            }
        }
        if (!demo) return;
        await using var check = await store.Open();
        if (await check.Scalar<int>("SELECT COUNT(*) FROM dbo.Users") > 0 || await check.Scalar<int>("SELECT COUNT(*) FROM dbo.Zones") > 0)
        {
            await DemoExpansion.Apply(store);
            return;
        }
        var credentials = new List<string>();
        await store.Transaction(async db =>
        {
            var hasher = new PasswordHasher<string>();
            foreach (var account in new[] { ("Олексій", "Друченко", (string?)"Сергійович", "driver", "Driver"), ("Оператор", "Демо", (string?)null, "operator", "Operator"), ("Адміністратор", "Демо", (string?)null, "admin", "Administrator") })
            {
                var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant() + "A!";
                var email = account.Item4 + "@smartparking.local";
                var id = await db.Scalar<int>("INSERT dbo.Users(FirstName,LastName,Patronymic,Email,PasswordHash) VALUES(@first,@last,@patronymic,@email,@hash);SELECT CAST(SCOPE_IDENTITY() AS int)", new { first = account.Item1,last=account.Item2,patronymic=account.Item3, email, hash = hasher.HashPassword(email, password) });
                await db.Execute("INSERT dbo.UserRoles VALUES(@id,'Driver'); IF @role<>'Driver' INSERT dbo.UserRoles VALUES(@id,@role);", new { id, role = account.Item5 });
                var plate = $"AA{1200 + id}BC";
                var vehicle = await db.Scalar<int>("INSERT dbo.Vehicles(Plate) VALUES(@plate);SELECT CAST(SCOPE_IDENTITY() AS int)",new{plate});
                await db.Execute("INSERT dbo.VehicleAccess(VehicleId,UserId,Label,AccessRole) VALUES(@vehicle,@id,@label,'Owner')",new{vehicle,id,label=id==1?"Мій автомобіль":"Демо-автомобіль"});
                credentials.Add($"{account.Item5}: {email} | {password}");
            }
            var zones = new[] {
                new { Name="Золоті ворота", Address="вул. Ярославів Вал, 7", District="Шевченківський", Description="Поруч із центром. В’їзд із Ярославового Валу.", Lat=50.4505, Lng=30.5134, Rate=40m, Covered=false },
                new { Name="Контрактова площа", Address="вул. Костянтинівська, 2", District="Подільський", Description="Для прогулянки Подолом. В’їзд із Костянтинівської.", Lat=50.4653, Lng=30.5163, Rate=30m, Covered=false },
                new { Name="Хрещатик", Address="вул. Хрещатик, 19", District="Печерський", Description="У пішій доступності до Майдану. Заїзд із прилеглого проїзду.", Lat=50.4464, Lng=30.5225, Rate=50m, Covered=true },
                new { Name="Кампус КПІ", Address="просп. Берестейський, 37", District="Солом’янський", Description="Біля університетського кампусу та парку КПІ.", Lat=50.4491, Lng=30.4607, Rate=20m, Covered=false },
                new { Name="Львівська площа", Address="вул. Велика Житомирська, 33", District="Шевченківський", Description="Зручна локація між центром і Лук’янівкою.", Lat=50.4548, Lng=30.5068, Rate=35m, Covered=false },
                new { Name="Либідська", Address="вул. Антоновича, 176", District="Голосіївський", Description="Крита парковка неподалік метро Либідська.", Lat=50.4137, Lng=30.5231, Rate=25m, Covered=true }
            };
            foreach (var z in zones)
            {
                var zone = await db.Scalar<int>("INSERT dbo.Zones(Name,Address,District,Description,Location,IsCovered,HasEntryCamera) VALUES(@Name,@Address,@District,@Description,geography::Point(@Lat,@Lng,4326),@Covered,@Covered); SELECT CAST(SCOPE_IDENTITY() AS int);", z);
                await db.Execute("INSERT dbo.Tariffs(ZoneId,HourlyRate) VALUES(@zone,@rate)", new { zone, rate = z.Rate });
                for (var i = 1; i <= 12; i++)
                {
                    var spot = await db.Scalar<int>("INSERT dbo.Spots(ZoneId,Number,TypeCode,IsBlocked,BlockReason) VALUES(@zone,@number,@type,@blocked,@reason); SELECT CAST(SCOPE_IDENTITY() AS int);", new { zone, number = $"A{i:00}", type = i >= 11 ? "Charging" : i == 10 ? "Accessible" : "Standard", blocked = i == 9, reason = i == 9 ? "Планове обслуговування" : null });
                    await db.Execute("INSERT dbo.Sensors(SpotId,SerialNumber,LastSeenAt,StableOccupied,RawOccupied) VALUES(@spot,@serial,SYSUTCDATETIME(),@occupied,@occupied)", new { spot, serial = $"SP-{spot:0000}", occupied = i is 3 or 6 });
                }
            }
            return true;
        });
        Directory.CreateDirectory(Path.Combine(root, ".local"));
        await File.WriteAllLinesAsync(Path.Combine(root, ".local", "demo-credentials.txt"), new[] { "Локальні демонстраційні облікові записи. Паролі згенеровано при першому запуску." }.Concat(credentials));
        await DemoExpansion.Apply(store);
    }
}
