using Domain;
using Infrastructure;

namespace Web;

public static class CatalogEndpoints
{
    public static void MapCatalogEndpoints(this WebApplication app)
    {
        var admin = app.MapGroup("/api/admin").RequireAuthorization("Admin");
        admin.MapGet("/catalog", (SqlStore store) => store.Catalog());

        admin.MapPost("/zones", async (ZoneInput request, HttpContext context,
            SqlStore store, ChangeFeed feed) =>
        {
            var id = await store.CreateZone(context.Id(), request);
            feed.Publish();
            return Results.Ok(new { id });
        });

        admin.MapPost("/zones/{id:int}", async (int id, ZoneInput request,
            HttpContext context, SqlStore store, ChangeFeed feed) =>
        {
            await store.UpdateZone(context.Id(), id, request);
            feed.Publish();
            return Results.Ok(new { ok = true });
        });

        admin.MapPost("/zones/{id:int}/spots", async (int id, SpotInput request,
            HttpContext context, SqlStore store, ChangeFeed feed) =>
        {
            var spot = await store.CreateSpot(context.Id(), id, request);
            feed.Publish();
            return Results.Ok(new { id = spot });
        });

        admin.MapPost("/spots/{id:int}", async (int id, SpotInput request,
            HttpContext context, SqlStore store, ChangeFeed feed) =>
        {
            await store.UpdateSpot(context.Id(), id, request);
            feed.Publish();
            return Results.Ok(new { ok = true });
        });

        admin.MapPost("/spots/{id:int}/sensor", async (int id, SensorInput request,
            HttpContext context, SqlStore store, ChangeFeed feed) =>
        {
            var sensor = await store.ConfigureSensor(context.Id(), id, request);
            feed.Publish();
            return Results.Ok(new { id = sensor });
        });
    }
}
