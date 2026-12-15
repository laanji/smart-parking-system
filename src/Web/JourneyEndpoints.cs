using Domain;
using Infrastructure;
namespace Web;

public static class JourneyEndpoints
{
    public static void MapJourneyEndpoints(this WebApplication app)
    {
        app.MapGet("/api/bookings/quote", (int spotId, DateTimeOffset? arrivalAt, DateTimeOffset? endsAt, bool? openEnded, SqlStore store) => store.BookingQuote(spotId, arrivalAt, endsAt, openEnded ?? false));
        var driver = app.MapGroup("/api").RequireAuthorization();
        driver.MapGet("/wallet", (HttpContext c, SqlStore store) => store.Wallet(c.Id()));
        driver.MapPost("/wallet/top-up", async (TopUpRequest r, HttpContext c, SqlStore store, LocalSettings settings, ChangeFeed feed) =>
        {
            if (!settings.DemoEnabled) throw new BusinessException("Демонстраційне поповнення вимкнено.", 403);
            var result = await store.TopUp(c.Id(), r.Amount, r.RequestId); feed.Publish(); return Results.Ok(result);
        });
        driver.MapPost("/wallet/pay-debt", async (HttpContext c, SqlStore store, ChangeFeed feed) => { await store.PayOutstanding(c.Id()); feed.Publish(); return Results.Ok(new { ok = true }); });
        driver.MapGet("/notifications", (HttpContext c, SqlStore store) => store.Notifications(c.Id()));
        driver.MapPost("/notifications/read", async (ReadNotificationRequest r, HttpContext c, SqlStore store, ChangeFeed feed) => { await store.ReadNotifications(c.Id(), r.Id); feed.Publish(); return Results.Ok(new { ok = true }); });
        driver.MapPost("/vehicles/{id:int}/default", async (int id, HttpContext c, SqlStore store) => { await store.DefaultVehicle(c.Id(), id); return Results.Ok(new { ok = true }); });
        driver.MapGet("/service", (HttpContext c, SqlStore store) => store.ServiceData(c.Id()));
        driver.MapPost("/replacements/{id:int}/respond", async (int id, ReplacementResponse r, HttpContext c, SqlStore store, ChangeFeed feed) => { await store.RespondReplacement(c.Id(), id, r.Accept); feed.Publish(); return Results.Ok(new { ok = true }); });
        driver.MapGet("/bookings/request/{key:guid}", async (Guid key, HttpContext c, SqlStore store) =>
        {
            await using var db = await store.Open(); var rows = await db.Query("SELECT Id,Reference,Status,ScheduledAt,ExpiresAt FROM dbo.Bookings WHERE UserId=@user AND RequestKey=@key", new { user = c.Id(), key }); return rows.Count == 0 ? Results.NotFound() : Results.Ok(rows[0]);
        });
        var staff = app.MapGroup("/api/operator").RequireAuthorization("Operator");
        staff.MapGet("/service", (SqlStore store) => store.ServiceData());
        staff.MapPost("/replacements", async (ReplacementRequest r, HttpContext c, SqlStore store, ChangeFeed feed) => { var id = await store.OfferReplacement(c.Id(), r.BookingId, r.LeaseId, r.NewSpotId, r.Reason ?? ""); feed.Publish(); return Results.Ok(new { id }); });
        staff.MapPost("/sessions/{id:int}/review", async (int id, ReviewSessionRequest r, HttpContext c, SqlStore store, ChangeFeed feed) => { await store.ReviewSession(c.Id(), id, r.ExitAt, r.Reason ?? ""); feed.Publish(); return Results.Ok(new { ok = true }); });
        var admin = app.MapGroup("/api/admin").RequireAuthorization("Admin");
        admin.MapGet("/maintenance/impact", (int zoneId, DateTimeOffset startsAt, DateTimeOffset endsAt, SqlStore store) => store.MaintenanceImpact(zoneId, startsAt, endsAt));
        admin.MapPost("/maintenance", async (MaintenanceRequest r, HttpContext c, SqlStore store, ChangeFeed feed) => { var id = await store.ScheduleMaintenance(c.Id(), r.ZoneId, r.StartsAt, r.EndsAt, r.Reason ?? ""); feed.Publish(); return Results.Ok(new { id }); });
        admin.MapPost("/maintenance/{id:int}/cancel", async (int id, HttpContext c, SqlStore store, ChangeFeed feed) => { await store.CancelMaintenance(c.Id(), id); feed.Publish(); return Results.Ok(new { ok = true }); });
    }
}
public sealed record TopUpRequest(decimal Amount, Guid RequestId);
public sealed record ReadNotificationRequest(long? Id = null);
public sealed record ReplacementResponse(bool Accept);
public sealed record ReplacementRequest(int? BookingId, int? LeaseId, int NewSpotId, string? Reason);
public sealed record ReviewSessionRequest(DateTimeOffset ExitAt, string? Reason);
public sealed record MaintenanceRequest(int ZoneId, DateTimeOffset StartsAt, DateTimeOffset EndsAt, string? Reason);
