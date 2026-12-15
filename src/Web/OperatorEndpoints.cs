using System.Globalization;
using System.Text;
using Domain;
using Infrastructure;

namespace Web;

public static class OperatorEndpoints
{
    public static void MapOperatorEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/operator").RequireAuthorization("Operator");
        group.MapGet("/overview", (SqlStore store) => store.OperatorData());

        group.MapPost("/spots/{id:int}/block", async (int id, BlockRequest request,
            HttpContext context, SqlStore store, ChangeFeed feed) =>
        {
            if (request.Blocked && (string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Length > 300))
                throw new BusinessException("Вкажіть причину блокування: до 300 символів.", 400);
            await store.SetBlocked(context.Id(), id, request.Blocked, request.Reason?.Trim() ?? "");
            feed.Publish();
            return Results.Ok(new { ok = true });
        });

        group.MapPost("/sensors/{id:int}/enabled", async (int id, EnabledRequest request,
            HttpContext context, SqlStore store, ChangeFeed feed) =>
        {
            await store.SetSensorEnabled(context.Id(), id, request.Enabled);
            feed.Publish();
            return Results.Ok(new { ok = true });
        });

        group.MapPost("/sensors/{id:int}/simulate", async (int id, SimulateRequest request,
            SqlStore store, LocalSettings settings, ChangeFeed feed) =>
        {
            if (!settings.DemoEnabled) throw new BusinessException("Симулятор вимкнено.", 403);
            var accepted = await store.SimulateSensor(id, request.Occupied);
            feed.Publish();
            return Results.Ok(new { accepted });
        });

        group.MapPost("/incidents/{id:int}/resolve", async (int id, ResolutionRequest request,
            HttpContext context, SqlStore store, ChangeFeed feed) =>
        {
            if (string.IsNullOrWhiteSpace(request.Resolution) || request.Resolution.Length > 500)
                throw new BusinessException("Опишіть рішення: до 500 символів.", 400);
            await store.ResolveIncident(context.Id(), id, request.Resolution.Trim());
            feed.Publish();
            return Results.Ok(new { ok = true });
        });

        group.MapGet("/reports", (DateOnly? from, DateOnly? to, int? cityId, SqlStore store) =>
            store.Reports(ReportPeriod.Create(from, to), cityId));
        group.MapGet("/reports.csv", async (DateOnly? from, DateOnly? to, int? cityId, SqlStore store) =>
        {
            var period = ReportPeriod.Create(from, to);
            var rows = await store.ReportEvents(period, cityId);
            var csv = new StringBuilder("Подія;Час події UTC;Місто;Парковка;Місце;Сесія;Абонемент;Заїзд UTC;Виїзд UTC;Тариф;Платні хвилини;Сума події\r\n");
            foreach (var row in rows)
            {
                var kind = row.Text("EventType") switch
                {
                    "Entry" => "Заїзд",
                    "Charge" => "Нарахування",
                    "SessionRefund" => "Повернення за стоянку",
                    "NoShowRefund" => "Повернення штрафу",
                    "NoShowFee" => "Штраф за неявку",
                    "LeasePayment" => "Оплата абонемента",
                    "LeaseRefund" => "Повернення",
                    _ => "Платіж"
                };
                object?[] cells = [kind, row["EventAt"], row["CityName"], row["ZoneName"], row["SpotNumber"],
                    row["SessionId"], row["LeaseId"], row["EntryAt"], row["ExitAt"], row["HourlyRate"],
                    row["BillableMinutes"], row["Amount"]];
                csv.AppendLine(string.Join(";", cells.Select(CsvCell)));
            }
            var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(csv.ToString())).ToArray();
            return Results.File(bytes, "text/csv; charset=utf-8",
                $"rush-events-{period.From:yyyy-MM-dd}-{period.To:yyyy-MM-dd}.csv");
        });

        var admin = app.MapGroup("/api/admin").RequireAuthorization("Admin");
        admin.MapGet("/users", (SqlStore store) => store.Users());
        admin.MapPost("/users/{id:int}", async (int id, UserAccessRequest request,
            HttpContext context, SqlStore store) =>
        {
            if (request.Role != "" && request.Role is not ("Operator" or "Administrator"))
                throw new BusinessException("Невідома роль.", 400);
            await store.UpdateUser(context.Id(), id, request.Blocked, request.Role, request.Grant);
            return Results.Ok(new { ok = true });
        });
        admin.MapPost("/zones/{id:int}/tariff", async (int id, TariffRequest request,
            HttpContext context, SqlStore store, ChangeFeed feed) =>
        {
            CatalogRules.ValidateRate(request.Rate);
            await store.UpdateTariff(context.Id(), id, request.Rate);
            feed.Publish();
            return Results.Ok(new { ok = true });
        });
    }

    private static string CsvCell(object? value)
    {
        var text = value is DateTime date ? date.ToString("O", CultureInfo.InvariantCulture)
            : Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
        // Spreadsheet programs interpret leading =,+,-,@ as executable formulas.
        if (value is string && text.TrimStart().FirstOrDefault() is '=' or '+' or '-' or '@')
            text = "'" + text;
        return "\"" + text.Replace("\"", "\"\"") + "\"";
    }
}

public sealed record BlockRequest(bool Blocked, string? Reason);
public sealed record EnabledRequest(bool Enabled);
public sealed record SimulateRequest(bool Occupied);
public sealed record ResolutionRequest(string Resolution);
public sealed record UserAccessRequest(bool Blocked, string Role = "", bool Grant = false);
public sealed record TariffRequest(decimal Rate);
