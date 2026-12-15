using Domain;
using Infrastructure;

namespace Web;

public static class LeaseEndpoints
{
    public static void MapLeaseEndpoints(this WebApplication app)
    {
        app.MapGet("/api/leases/quote", (int spotId, DateOnly startDate, SqlStore store) =>
            store.LeaseQuote(spotId, startDate));
        var driver = app.MapGroup("/api/leases").RequireAuthorization();
        driver.MapGet("/", (HttpContext c, SqlStore store) => store.Leases(c.Id()));
        driver.MapPost("/", async (LeasePurchaseRequest r, HttpContext c, SqlStore store, ChangeFeed feed) =>
        {
            var result = await store.PurchaseLease(c.Id(), r.SpotId, r.VehicleId, r.StartDate, r.ExpectedPrice);
            feed.Publish(); return Results.Ok(result);
        });
        driver.MapPost("/{id:int}/arrival", async (int id, LeaseArrivalRequest r, HttpContext c, SqlStore store, ChangeFeed feed) =>
        {
            await store.ConfirmLeaseArrival(c.Id(), id, r.VehicleId); feed.Publish(); return Results.Ok(new { ok = true });
        });
        driver.MapPost("/{id:int}/arrival/revoke", async (int id, HttpContext c, SqlStore store, ChangeFeed feed) =>
        {
            await store.RevokeLeaseArrival(c.Id(), id); feed.Publish(); return Results.Ok(new { ok = true });
        });
        driver.MapGet("/{id:int}/cancellation", (int id, HttpContext c, SqlStore store) =>
            store.LeaseCancellationQuote(c.Id(), id));
        driver.MapPost("/{id:int}/cancel", async (int id, LeaseCancelRequest r, HttpContext c, SqlStore store, ChangeFeed feed) =>
        {
            var reason = ValidateReason(r.Reason, "Скасовано користувачем");
            var result = await store.CancelLease(c.Id(), id, c.Id(), reason, false, r.ExpectedRefund);
            feed.Publish(); return Results.Ok(result);
        });
        app.MapGet("/api/operator/leases", (SqlStore store) => store.Leases(null)).RequireAuthorization("Operator");
        app.MapPost("/api/operator/leases/{id:int}/cancel", async (int id, LeaseCancelRequest r,
            HttpContext c, SqlStore store, ChangeFeed feed) =>
        {
            if (string.IsNullOrWhiteSpace(r.Reason)) throw new BusinessException("Вкажіть причину скасування оператором.", 400);
            var result = await store.CancelLease(c.Id(), id, null, ValidateReason(r.Reason, ""), true);
            feed.Publish(); return Results.Ok(result);
        }).RequireAuthorization("Operator");
    }

    private static string ValidateReason(string? reason, string fallback)
    {
        var text = string.IsNullOrWhiteSpace(reason) ? fallback : reason.Trim();
        if (text.Length > 300) throw new BusinessException("Причина: до 300 символів.", 400);
        return text;
    }
}

public sealed record LeasePurchaseRequest(int SpotId, int? VehicleId, DateOnly StartDate, decimal? ExpectedPrice = null);
public sealed record LeaseCancelRequest(string? Reason = null, decimal? ExpectedRefund = null);

public sealed record LeaseArrivalRequest(int? VehicleId = null);
