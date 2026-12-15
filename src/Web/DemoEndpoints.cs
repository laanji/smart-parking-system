using Domain;
using Infrastructure;

namespace Web;

public static class DemoEndpoints
{
    public static void MapDemoEndpoints(this WebApplication app)
    {
        app.MapPost("/api/demo/sensor", async (SimulateRequest request, HttpContext context, SqlStore store, LocalSettings settings, ChangeFeed feed) =>
        {
            if (!settings.DemoEnabled) throw new BusinessException("Демонстраційний режим вимкнено.", 403);
            await using var db = await store.Open();
            var sensor = await db.Scalar<int>("""
                SELECT TOP(1) se.Id FROM dbo.Sensors se WHERE se.IsSimulated=1 AND se.IsEnabled=1 AND
                (EXISTS(SELECT 1 FROM dbo.Bookings b WHERE b.SpotId=se.SpotId AND b.UserId=@user AND b.Status='Active' AND b.ExpiresAt>SYSUTCDATETIME() AND b.ArrivalConfirmedAt IS NOT NULL)
                OR EXISTS(SELECT 1 FROM dbo.ParkingSessions s WHERE s.SpotId=se.SpotId AND s.UserId=@user AND s.ExitAt IS NULL)
                OR EXISTS(SELECT 1 FROM dbo.Leases l WHERE l.SpotId=se.SpotId AND l.UserId=@user AND l.Status='Active'
                    AND l.StartAt<=SYSUTCDATETIME() AND l.EffectiveEndAt>SYSUTCDATETIME()
                    AND l.ArrivalConfirmedAt>DATEADD(MINUTE,-15,SYSUTCDATETIME())))
                """, new { user = context.Id() });
            if (sensor == 0) throw new BusinessException("Спочатку підтвердіть прибуття до своєї активної броні.");
            if(request.Occupied && await db.Scalar<int>("SELECT COUNT(*) FROM dbo.ParkingBarriers p JOIN dbo.Sensors se ON se.SpotId=p.SpotId JOIN dbo.BarrierCommands c ON c.BarrierId=p.Id WHERE se.Id=@sensor AND p.State='Lowered' AND c.UserId=@user AND c.Status='Executed' AND c.Target='Lowered' AND c.ValidUntil>SYSUTCDATETIME() AND c.ConsumedAt IS NULL",new{sensor,user=context.Id()})==0)
                throw new BusinessException("Дочекайтеся підтвердження відкриття блокіратора.");
            var accepted = await store.SimulateSensor(sensor, request.Occupied);
            feed.Publish(); return Results.Ok(new { accepted });
        }).RequireAuthorization();
    }
}
