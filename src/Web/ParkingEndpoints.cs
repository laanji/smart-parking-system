using Domain;
using Infrastructure;

namespace Web;

public static class ParkingEndpoints
{
    public static void MapParkingEndpoints(this WebApplication app)
    {
        app.MapGet("/api/zones", async (string? q, string? type, decimal? maxRate, double? lat, double? lng, double? radius, int? cityId, bool? onlyFree, bool? covered, string? sort, bool? favorites, HttpContext context, SqlStore store) =>
        {
            if ((lat.HasValue && !double.IsFinite(lat.Value)) || (lng.HasValue && !double.IsFinite(lng.Value)) || q?.Length > 100 || maxRate is < 0 or > 10000 || lat is < -90 or > 90 || lng is < -180 or > 180 || (lat.HasValue != lng.HasValue) || radius is < 0.1 or > 100)
                throw new BusinessException("Некоректні параметри пошуку.", 400);
            if (type != null && type != "" && type is not ("Standard" or "Charging" or "Accessible")) throw new BusinessException("Невідомий тип місця.", 400);
            if (cityId is <= 0 || sort is not (null or "free" or "price" or "distance"))
                throw new BusinessException("Некоректне місто або сортування.", 400);
            return await store.Zones(q, type, maxRate, lat, lng, radius ?? 10, cityId, onlyFree ?? false,
                covered, sort ?? "free", context.User.Identity?.IsAuthenticated == true ? context.Id() : null, favorites ?? false);
        });
        app.MapGet("/api/zones/{id:int}", async (int id, SqlStore store) => await store.Zone(id) is { } zone ? Results.Ok(zone) : Results.NotFound());
        app.MapGet("/api/activity", (HttpContext c, SqlStore store) => store.Activity(c.Id())).RequireAuthorization();
        app.MapPost("/api/bookings", async (BookingRequest r, HttpContext c, SqlStore store, ChangeFeed feed) =>
        { var result = await store.CreateBooking(c.Id(), r.SpotId, r.VehicleId, r.ArrivalAt, r.RequestId, r.ExpectedRate, r.EndsAt, r.OpenEnded); feed.Publish(); return Results.Ok(result); }).RequireAuthorization();
        app.MapPost("/api/bookings/{id:int}/cancel", async (int id, HttpContext c, SqlStore store, ChangeFeed feed) =>
        { await store.CancelBooking(c.Id(), id); feed.Publish(); return Results.Ok(new { ok = true }); }).RequireAuthorization();
        app.MapPost("/api/bookings/{id:int}/arrival", async (int id, HttpContext c, SqlStore store, ChangeFeed feed) =>
        { await store.ConfirmArrival(c.Id(), id); feed.Publish(); return Results.Ok(new { ok = true }); }).RequireAuthorization();
        app.MapPost("/api/sessions/{id:int}/pay", async (int id, HttpContext c, SqlStore store, ChangeFeed feed) =>
        { var result = await store.Pay(c.Id(), id); feed.Publish(); return Results.Ok(result); }).RequireAuthorization();
        app.MapPost("/api/telemetry", async (TelemetryRequest r, HttpContext c, LocalSettings settings, SqlStore store, ChangeFeed feed) =>
        {
            var key = c.Request.Headers["X-Sensor-Key"].ToString();
            if (!System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(key), System.Text.Encoding.UTF8.GetBytes(settings.SensorKey)))
                return Results.Unauthorized();
            if (r.EventId == Guid.Empty || r.Sequence <= 0 || r.Battery is < 0 or > 100) throw new BusinessException("Некоректний пакет датчика.", 400);
            var accepted = await store.Ingest(r.SensorId, r.EventId, r.Sequence, r.Occupied, r.Battery,r.DeviceSessionId); feed.Publish();
            return Results.Ok(new { accepted });
        });
    }
}
public sealed record BookingRequest(int SpotId, int? VehicleId = null, DateTimeOffset? ArrivalAt = null, Guid? RequestId = null, decimal? ExpectedRate = null, DateTimeOffset? EndsAt = null, bool OpenEnded = false);
public sealed record TelemetryRequest(int SensorId, Guid EventId, long Sequence, bool Occupied, int Battery = 100,Guid? DeviceSessionId=null);
