using Domain;
using Infrastructure;

namespace Web;

public static class ExtrasEndpoints
{
    public static void MapExtrasEndpoints(this WebApplication app)
    {
        app.MapGet("/api/cities", (SqlStore store) => store.Cities());
        var group = app.MapGroup("/api").RequireAuthorization();
        group.MapGet("/favorites", (HttpContext c, SqlStore store) => store.Favorites(c.Id()));
        group.MapPost("/favorites/{id:int}", async (int id, FavoriteRequest r, HttpContext c, SqlStore store) =>
        {
            await store.SetFavorite(c.Id(), id, r.Favorite); return Results.Ok(new { ok = true });
        });
        group.MapPost("/bookings/{id:int}/vehicle", async (int id, ChangeVehicleRequest r,
            HttpContext c, SqlStore store, ChangeFeed feed) =>
        {
            await store.ChangeBookingVehicle(c.Id(), id, r.VehicleId); feed.Publish(); return Results.Ok(new { ok = true });
        });
        group.MapPost("/vehicles/{id:int}/archive", async (int id, HttpContext c, SqlStore store) =>
        {
            await store.ArchiveVehicle(c.Id(), id); return Results.Ok(new { ok = true });
        });
        group.MapGet("/support", (HttpContext c, SqlStore store) => store.SupportRequests(c.Id()));
        group.MapPost("/support", async (SupportRequest r, HttpContext c, SqlStore store, ChangeFeed feed) =>
        {
            var message = r.Message?.Trim() ?? "";
            if (message.Length is < 5 or > 500) throw new BusinessException("Опишіть проблему: від 5 до 500 символів.", 400);
            var id = await store.ReportProblem(c.Id(), r.SpotId, message);
            feed.Publish(); return Results.Ok(new { id });
        });
    }
}
public sealed record FavoriteRequest(bool Favorite);
public sealed record ChangeVehicleRequest(int? VehicleId);
public sealed record SupportRequest(int SpotId, string? Message);
