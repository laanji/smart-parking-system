using Domain;
using Infrastructure;
namespace Web;

public static class ObservabilityEndpoints
{
    public static void MapObservabilityEndpoints(this WebApplication app)
    {
        app.MapGet("/api/tickets/search", (HttpContext c, SqlStore s, string? q, string? status, string? kind, int? page) => s.SearchTickets(c.Id(), false, q, status, kind, page ?? 1)).RequireAuthorization();
        var staff = app.MapGroup("/api/operator").RequireAuthorization("Operator");
        staff.MapGet("/tickets/search", (HttpContext c, SqlStore s, string? q, string? status, string? kind, int? page) => s.SearchTickets(c.Id(), true, q, status, kind, page ?? 1));
        staff.MapGet("/spots/{id:int}/timeline", (int id, DateOnly? from, DateOnly? to, string? category, int? page, SqlStore s) => s.SpotTimeline(id, ReportPeriod.Create(from, to), category, page ?? 1));
    }
}
