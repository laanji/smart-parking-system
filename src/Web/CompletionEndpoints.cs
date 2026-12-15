using Domain;
using Infrastructure;
using Microsoft.AspNetCore.Authentication;
namespace Web;

public static class CompletionEndpoints
{
    public static void MapCompletionEndpoints(this WebApplication app)
    {
        app.MapPost("/api/auth/password/change", async (ChangePasswordRequest r, HttpContext c, SqlStore store) =>
        { await store.ChangePassword(c.Id(), r.CurrentPassword, r.NewPassword); await c.SignOutAsync(); return Results.Ok(new { ok = true }); }).RequireAuthorization().RequireRateLimiting("auth");
        app.MapPost("/api/auth/password/forgot", async (ForgotPasswordRequest r, SqlStore store, LocalSettings settings, IConfiguration config) =>
        {
            var email = (r.Email ?? "").Trim(); if (email.Length > 254) throw new BusinessException("Перевірте адресу пошти.", 400);
            // Demo delivery writes to a private local folder. Never derive reset origin from an untrusted Host header.
            if (!settings.DemoEnabled) throw new BusinessException("Локальна доставка відновлення доступна в демонстраційному режимі.", 403);
            var token = await store.IssuePasswordReset(email);
            if (token != null)
            {
                var directory = Path.Combine(settings.Root, ".local", "mail"); Directory.CreateDirectory(directory);
                var origin = (config["Urls"] ?? "http://localhost:5080").Split(';')[0].TrimEnd('/');
                await File.WriteAllTextAsync(Path.Combine(directory, Guid.NewGuid().ToString("N") + ".txt"), $"RUSH — локальний демонстраційний лист\nДо: {email}\nОдноразове посилання, дійсне одну годину:\n{origin}/#reset={token}\nНікому не передавайте цей файл.\n");
            }
            return Results.Ok(new { message = "Якщо обліковий запис доступний, лист відновлення створено. У локальній демонстрації він зберігається в .local/mail у папці проєкту." });
        }).RequireRateLimiting("auth");
        app.MapPost("/api/auth/password/reset", async (ResetPasswordRequest r, HttpContext c, SqlStore store) =>
        { await store.ResetPassword(r.Token, r.NewPassword); await c.SignOutAsync(); return Results.Ok(new { ok = true }); }).RequireRateLimiting("auth");
        var driver = app.MapGroup("/api").RequireAuthorization();
        driver.MapGet("/bookings/{id:int}/reschedule/quote", (int id, DateTimeOffset arrivalAt, HttpContext c, SqlStore store) => store.RescheduleQuote(c.Id(), id, arrivalAt));
        driver.MapPost("/bookings/{id:int}/reschedule", async (int id, RescheduleRequest r, HttpContext c, SqlStore store, ChangeFeed feed) =>
        { var result = await store.Reschedule(c.Id(), id, r.ArrivalAt, r.ExpectedArrivalAt, r.ExpectedRate, r.RequestId); feed.Publish(); return Results.Ok(result); });
        driver.MapGet("/tickets", (HttpContext c, SqlStore store) => store.Tickets(c.Id()));
        driver.MapGet("/tickets/{id:int}", (int id, HttpContext c, SqlStore store) => store.Ticket(c.Id(), id));
        driver.MapPost("/tickets", async (OpenTicketRequest r, HttpContext c, SqlStore store, ChangeFeed feed) =>
        { var result = await store.OpenTicket(c.Id(), r.Subject, r.Message, r.FeeId); feed.Publish(); return Results.Ok(result); });
        driver.MapPost("/tickets/{id:int}/reply", async (int id, ReplyTicketRequest r, HttpContext c, SqlStore store, ChangeFeed feed) =>
        { await store.ReplyTicket(c.Id(), id, r.Message, r.Status); feed.Publish(); return Results.Ok(new { ok = true }); });
        app.MapGet("/api/operator/tickets", (HttpContext c, SqlStore store) => store.Tickets(c.Id(), true)).RequireAuthorization("Operator");
        app.MapPost("/api/admin/tickets/{id:int}/refund", async (int id, RefundTicketRequest r, HttpContext c, SqlStore store, ChangeFeed feed) =>
        { var result = await store.ApproveFineRefund(c.Id(), id, r.Reason); feed.Publish(); return Results.Ok(result); }).RequireAuthorization("Admin");
    }
}
public sealed record ChangePasswordRequest(string? CurrentPassword, string? NewPassword);
public sealed record ForgotPasswordRequest(string? Email);
public sealed record ResetPasswordRequest(string? Token, string? NewPassword);
public sealed record RescheduleRequest(DateTimeOffset ArrivalAt, DateTimeOffset ExpectedArrivalAt, decimal ExpectedRate, Guid RequestId);
public sealed record OpenTicketRequest(string? Subject, string? Message, int? FeeId);
public sealed record ReplyTicketRequest(string? Message, string? Status);
public sealed record RefundTicketRequest(string? Reason);
