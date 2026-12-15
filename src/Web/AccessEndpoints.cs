using Domain;
using Infrastructure;

namespace Web;

public static class AccessEndpoints
{
    public static void MapAccessEndpoints(this WebApplication app)
    {
        var account = app.MapGroup("/api/account").RequireAuthorization();
        account.MapGet("/readiness", (HttpContext c, SqlStore store) => store.AccountReadiness(c.Id()));
        account.MapPost("/verification/send", async (HttpContext c, SqlStore store, LocalSettings settings) =>
        {
            if (!settings.DemoEnabled) throw new BusinessException("Поштовий провайдер не налаштований. На локальному стенді доступна демо-пошта.", 503);
            var token = await store.IssueEmailVerification(c.Id());
            if (token != null)
            {
                var folder = Path.Combine(settings.Root, ".local", "verification-mail"); Directory.CreateDirectory(folder);
                await File.WriteAllTextAsync(Path.Combine(folder, c.Id() + ".txt"), token);
            }
            return Results.Ok(new { demoDelivery = true, message = "Демонстраційний лист створено. Відкрийте його в профілі." });
        }).RequireRateLimiting("auth");
        account.MapGet("/verification/message", async (HttpContext c, LocalSettings settings) =>
        {
            if (!settings.DemoEnabled) return Results.NotFound();
            var file = Path.Combine(settings.Root, ".local", "verification-mail", c.Id() + ".txt");
            return File.Exists(file) ? Results.Ok(new { token = await File.ReadAllTextAsync(file), demoDelivery = true }) : Results.NotFound();
        });
        account.MapPost("/verification/confirm", async (VerifyContactRequest r, HttpContext c, SqlStore store) =>
        { await store.VerifyEmail(c.Id(), r.Token); return Results.Ok(new { ok = true }); }).RequireRateLimiting("auth");
        account.MapPost("/payment-methods/demo", async (DemoCardRequest r, HttpContext c, SqlStore store, LocalSettings settings) =>
        {
            if (!settings.DemoEnabled) throw new BusinessException("Тестовий провайдер вимкнено.", 403);
            return Results.Ok(await store.VerifyDemoCard(c.Id(), r.Scenario, r.RequestId));
        }).RequireRateLimiting("auth");
        account.MapPost("/payment-methods/{id:int}/remove", async (int id, HttpContext c, SqlStore store) =>
        { await store.RemovePaymentMethod(c.Id(), id); return Results.Ok(new { ok = true }); });

        app.MapGet("/api/access", (HttpContext c, SqlStore store) => store.AccessData(c.Id())).RequireAuthorization();
        app.MapPost("/api/demo/camera",async(CameraArrivalRequest r,HttpContext c,SqlStore store,LocalSettings settings,ChangeFeed feed)=>
        {
            if(!settings.DemoEnabled)throw new BusinessException("Емулятор камери вимкнений.",403);
            var result=await store.CameraArrival(r.EventId,r.ZoneId,r.BookingId,r.Plate,c.Id());feed.Publish();return Results.Ok(result);
        }).RequireAuthorization();
        app.MapPost("/api/camera-telemetry",async(CameraArrivalRequest r,HttpContext c,SqlStore store,LocalSettings settings,ChangeFeed feed)=>
        {
            if(!System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(c.Request.Headers["X-Sensor-Key"].ToString()),System.Text.Encoding.UTF8.GetBytes(settings.SensorKey)))return Results.Unauthorized();
            var result=await store.CameraArrival(r.EventId,r.ZoneId,r.BookingId,r.Plate);feed.Publish();return Results.Ok(result);
        });
        app.MapPost("/api/bookings/{id:int}/open", async (int id, OpenBarrierRequest r, HttpContext c, SqlStore store, ChangeFeed feed) =>
        { var result = await store.OpenParkingBarrier(c.Id(), id, null, r.RequestId); feed.Publish(); return Results.Ok(result); }).RequireAuthorization();
        app.MapPost("/api/sessions/{id:int}/extend", async (int id, ExtendParkingRequest r, HttpContext c, SqlStore store, ChangeFeed feed) =>
        { var result = await store.ExtendParking(c.Id(), id, r.EndsAt, r.ExpectedEndAt,r.RequestId); feed.Publish(); return Results.Ok(result); }).RequireAuthorization();
        app.MapGet("/api/bookings/{id:int}/changes",(int id,HttpContext c,SqlStore store)=>store.BookingChangeHistory(c.Id(),id)).RequireAuthorization();
        app.MapGet("/api/device-sessions",async(int? sensorId,int? barrierId,HttpContext c,LocalSettings settings,SqlStore store)=>
        {if(!DeviceKey(c,settings))return Results.Unauthorized();return Results.Ok(await store.DeviceStatus(sensorId,barrierId));});
        app.MapPost("/api/device-sessions",async(DeviceSessionRequest r,HttpContext c,LocalSettings settings,SqlStore store,ChangeFeed feed)=>
        {if(!DeviceKey(c,settings))return Results.Unauthorized();var result=await store.StartDeviceSession(r.SensorId,r.BarrierId,r.RequestId);feed.Publish();return Results.Ok(result);});
        app.MapGet("/api/operator/barriers", (SqlStore store) => store.AccessData()).RequireAuthorization("Operator");
        app.MapPost("/api/operator/barriers/{id:int}/state", async (int id, BarrierServiceRequest r, HttpContext c, SqlStore store, ChangeFeed feed) =>
        { await store.ServiceBarrier(c.Id(), id, r.State, r.Reason); feed.Publish(); return Results.Ok(new { ok = true }); }).RequireAuthorization("Operator");
        app.MapPost("/api/barrier-telemetry", async (BarrierTelemetryRequest r, HttpContext c, LocalSettings settings, SqlStore store, ChangeFeed feed) =>
        {
            var supplied = System.Text.Encoding.UTF8.GetBytes(c.Request.Headers["X-Sensor-Key"].ToString());
            if (!System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(supplied, System.Text.Encoding.UTF8.GetBytes(settings.SensorKey))) return Results.Unauthorized();
            var accepted = await store.BarrierTelemetry(r.BarrierId, r.EventId, r.Sequence, r.CommandId, r.State,r.DeviceSessionId); feed.Publish();
            return Results.Ok(new { accepted });
        });
    }
    private static bool DeviceKey(HttpContext c,LocalSettings settings)=>System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(c.Request.Headers["X-Sensor-Key"].ToString()),System.Text.Encoding.UTF8.GetBytes(settings.SensorKey));
}
public sealed record DeviceSessionRequest(int? SensorId,int? BarrierId,Guid RequestId);
public sealed record VerifyContactRequest(string? Token);
public sealed record CameraArrivalRequest(Guid EventId,int ZoneId,string Plate,int? BookingId=null);
public sealed record DemoCardRequest(string Scenario, Guid RequestId);
public sealed record OpenBarrierRequest(Guid RequestId);
public sealed record ExtendParkingRequest(DateTimeOffset EndsAt, DateTimeOffset? ExpectedEndAt,Guid? RequestId=null);
public sealed record BarrierServiceRequest(string State, string Reason);
public sealed record BarrierTelemetryRequest(int BarrierId, Guid EventId, long Sequence, Guid? CommandId, string State,Guid? DeviceSessionId=null);
