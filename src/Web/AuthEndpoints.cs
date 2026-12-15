using System.Net.Mail;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Domain;
using Infrastructure;

namespace Web;

public static class AuthEndpoints
{
    public static void MapAuthEndpoints(this WebApplication app)
    {
        app.MapGet("/api/me", (HttpContext c, LocalSettings settings) => new
        {
            user = c.User.Identity?.IsAuthenticated == true ? new { id = c.Id(), name = c.User.Identity.Name, email = c.User.FindFirstValue(ClaimTypes.Email), roles = c.User.FindAll(ClaimTypes.Role).Select(x => x.Value) } : null,
            demo = settings.DemoEnabled
        });
        app.MapPost("/api/auth/register", async (RegisterRequest r, HttpContext c, SqlStore store) =>
        {
            var name=PersonNameRules.Normalize(new(r.FirstName,r.LastName,r.Patronymic));
            ValidateEmail(r.Email);
            SqlStore.ValidatePassword(r.Password);
            var user = await store.Register(name, r.Email, r.Password); await SignIn(c, user); return Results.Ok(new { ok = true });
        }).RequireRateLimiting("auth");
        app.MapPost("/api/auth/login", async (LoginRequest r, HttpContext c, SqlStore store) =>
        {
            ValidateEmail(r.Email);
            if (r.Password == null || r.Password.Length > 128) throw new BusinessException("Некоректні дані входу.", 400);
            var user = await store.FindUser(r.Email);
            var valid = user != null && new PasswordHasher<string>().VerifyHashedPassword(user.Email, user.PasswordHash, r.Password) != PasswordVerificationResult.Failed;
            if (!valid || user!.IsBlocked) throw new BusinessException("Неправильна пошта або пароль.", 401);
            await SignIn(c, user); return Results.Ok(new { ok = true });
        }).RequireRateLimiting("auth");
        app.MapPost("/api/auth/logout", async (HttpContext c) => { await c.SignOutAsync(); return Results.Ok(new { ok = true }); }).RequireAuthorization();
        app.MapGet("/api/profile", (HttpContext c, SqlStore store) => store.Profile(c.Id())).RequireAuthorization();
        app.MapPost("/api/profile/name",async(PersonNameInput r,HttpContext c,SqlStore store,ChangeFeed feed)=>
        {
            await store.UpdatePersonName(c.Id(),r);
            var user=(await store.FindUser(c.User.FindFirstValue(ClaimTypes.Email)!))!;await SignIn(c,user);feed.Publish();return Results.Ok(new{ok=true,name=user.FullName});
        }).RequireAuthorization();
        app.MapPost("/api/vehicles", async (VehicleRequest r, HttpContext c, SqlStore store) =>
        {
            var plate = (r.Plate ?? "").Trim().ToUpperInvariant();
            if (plate.Length is < 3 or > 20 || plate.Any(x => !char.IsLetterOrDigit(x) && x != ' ' && x != '-')) throw new BusinessException("Перевірте номер автомобіля.", 400);
            string? label = string.IsNullOrWhiteSpace(r.Label) ? null : r.Label.Trim(); if (label?.Length > 80) throw new BusinessException("Позначка автомобіля: до 80 символів.",400);
            return Results.Ok(new { id = await store.AddVehicle(c.Id(), plate, label) });
        }).RequireAuthorization();
    }
    private static void ValidateEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email) || email.Length > 254 || !MailAddress.TryCreate(email, out var address) || address.Address != email.Trim())
            throw new BusinessException("Вкажіть коректну електронну адресу.", 400);
    }
    private static Task SignIn(HttpContext c, AuthUser user)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, user.Id.ToString()), new(ClaimTypes.Name, user.FullName), new(ClaimTypes.Email, user.Email), new("session-version", user.SecurityVersion.ToString()) };
        claims.AddRange(user.Roles.Select(x => new Claim(ClaimTypes.Role, x)));
        return c.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme)));
    }
}
public sealed record RegisterRequest(string? FirstName, string? LastName, string Email, string Password, string? Patronymic=null);
public sealed record LoginRequest(string Email, string Password);
public sealed record VehicleRequest(string Plate, string? Label = null);
