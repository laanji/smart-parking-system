using System.Data;
using Microsoft.Data.SqlClient;
using Domain;

namespace Infrastructure;

public sealed partial class SqlStore(string connectionString, string? applicationRolePassword = null)
{
    public string ConnectionString { get; } = applicationRolePassword==null ? connectionString : new SqlConnectionStringBuilder(connectionString){Pooling=false}.ConnectionString;
    public async Task<SqlSession> Open(CancellationToken ct = default)
    {
        var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(ct);
        if (applicationRolePassword != null)
        {
            try
            {
                await using var role = new SqlCommand("sys.sp_setapprole", connection) { CommandType=CommandType.StoredProcedure };
                role.Parameters.AddWithValue("@rolename", "rush_runtime");
                role.Parameters.AddWithValue("@password", applicationRolePassword);
                await role.ExecuteNonQueryAsync(ct);
            }
            catch { await connection.DisposeAsync(); throw; }
        }
        return new SqlSession(connection);
    }

    public async Task<T> Transaction<T>(Func<SqlSession, Task<T>> action)
    {
        // A deadlock victim is safe to retry: SQL Server has rolled back its entire transaction.
        for (var attempt = 0; ; attempt++)
        {
            await using var db = await Open();
            db.Transaction = (SqlTransaction)await db.Connection.BeginTransactionAsync(IsolationLevel.ReadCommitted);
            try { var result = await action(db); await db.Transaction.CommitAsync(); return result; }
            catch (SqlException e) when (e.Number == 1205 && attempt < 2) { await Task.Delay(40 * (attempt + 1)); }
            catch (SqlException e) when (e.Number is >= 51001 and <= 51099)
            { throw new BusinessException(e.Message); }
            catch (SqlException e) when (e.Number == 547)
            { throw new BusinessException("Зміна порушує цілісність пов’язаних даних.", 400); }
            catch (SqlException e) when (e.Number is 2601 or 2627)
            { throw new BusinessException("Дані вже змінилися. Оновіть сторінку та спробуйте ще раз."); }
        }
    }

    public static Task<int> Audit(SqlSession db, int? user, string action, string entity, int? id, string detail)
        => db.Execute("INSERT dbo.AuditLog(UserId,Action,EntityType,EntityId,Detail) VALUES(@user,@action,@entity,@id,@detail)", new { user, action, entity, id, detail });

    public static async Task LockSpot(SqlSession db, int spot)
    {
        if (await db.Scalar<int>("SELECT Id FROM dbo.Spots WITH(UPDLOCK,HOLDLOCK) WHERE Id=@spot", new { spot }) == 0)
            throw new BusinessException("Місце не знайдено.", 404);
    }

    public static async Task LockUser(SqlSession db, int user, bool allowBlocked = false)
    {
        var rows = await db.Query("SELECT IsBlocked FROM dbo.Users WITH(UPDLOCK,HOLDLOCK) WHERE Id=@user", new { user });
        if (rows.Count == 0 || (!allowBlocked && rows[0].Bool("IsBlocked"))) throw new BusinessException("Обліковий запис недоступний.", 403);
    }
}

public sealed class SqlSession(SqlConnection connection) : IAsyncDisposable
{
    public SqlConnection Connection { get; } = connection;
    public SqlTransaction? Transaction { get; set; }
    private SqlCommand Command(string sql, object? parameters)
    {
        var cmd = new SqlCommand(sql, Connection, Transaction) { CommandTimeout = 30 };
        if (parameters != null)
            foreach (var property in parameters.GetType().GetProperties())
            {
                var value=property.GetValue(parameters);
                if(value is DateTime date)
                    cmd.Parameters.Add(new SqlParameter("@"+property.Name,SqlDbType.DateTime2){Scale=3,Value=new DateTime(date.Ticks-date.Ticks%TimeSpan.TicksPerMillisecond,date.Kind)});
                else if(value is DateTimeOffset offset)
                    cmd.Parameters.Add(new SqlParameter("@"+property.Name,SqlDbType.DateTime2){Scale=3,Value=new DateTime(offset.UtcTicks-offset.UtcTicks%TimeSpan.TicksPerMillisecond,DateTimeKind.Utc)});
                else cmd.Parameters.AddWithValue("@" + property.Name, value ?? DBNull.Value);
            }
        return cmd;
    }
    public async Task<int> Execute(string sql, object? parameters = null, int commandTimeoutSeconds = 30)
    {
        if(commandTimeoutSeconds is <1 or >300)throw new ArgumentOutOfRangeException(nameof(commandTimeoutSeconds));
        using var cmd = Command(sql, parameters); cmd.CommandTimeout=commandTimeoutSeconds;
        return await cmd.ExecuteNonQueryAsync();
    }
    public async Task<T> Scalar<T>(string sql, object? parameters = null)
    {
        using var cmd = Command(sql, parameters); var value = await cmd.ExecuteScalarAsync();
        if(value is DateTime date)value=DateTime.SpecifyKind(date,DateTimeKind.Utc);
        return value == null || value is DBNull ? default! : value is T typed ? typed : (T)Convert.ChangeType(value, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T));
    }
    public async Task<List<Dictionary<string, object?>>> Query(string sql, object? parameters = null)
    {
        using var cmd = Command(sql, parameters); await using var reader = await cmd.ExecuteReaderAsync();
        var result = new List<Dictionary<string, object?>>();
        while (await reader.ReadAsync())
        {
            var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < reader.FieldCount; i++)
            {
                object? value = reader.IsDBNull(i) ? null : reader.GetValue(i);
                if (value is DateTime date) value = DateTime.SpecifyKind(date, DateTimeKind.Utc);
                row[reader.GetName(i)] = value;
            }
            result.Add(row);
        }
        return result;
    }
    public async ValueTask DisposeAsync()
    {
        if (Transaction != null) await Transaction.DisposeAsync();
        await Connection.DisposeAsync();
    }
}

public static class RowValues
{
    public static int Int(this Dictionary<string, object?> r, string key) => Convert.ToInt32(r[key]);
    public static string Text(this Dictionary<string, object?> r, string key) => Convert.ToString(r[key]) ?? "";
    public static bool Bool(this Dictionary<string, object?> r, string key) => Convert.ToBoolean(r[key]);
    public static decimal Money(this Dictionary<string, object?> r, string key) => Convert.ToDecimal(r[key]);
    public static DateTimeOffset Time(this Dictionary<string, object?> r, string key) => new((DateTime)r[key]!);
}
