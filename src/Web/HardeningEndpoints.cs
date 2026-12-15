using Domain;
using Infrastructure;
namespace Web;

public static class HardeningEndpoints
{
    public static void MapHardeningEndpoints(this WebApplication app)
    {
        var driver=app.MapGroup("/api").RequireAuthorization();
        driver.MapGet("/vehicles/sharing",(HttpContext c,SqlStore s)=>s.VehicleSharing(c.Id()));
        driver.MapPost("/vehicles/{id:int}/invite",async(int id,InviteVehicleRequest r,HttpContext c,SqlStore s,ChangeFeed feed)=>{if(string.IsNullOrWhiteSpace(r.Email)||r.Email.Length>254)throw new BusinessException("Вкажіть пошту зареєстрованого користувача.",400);var result=await s.InviteVehicle(c.Id(),id,r.Email);feed.Publish();return Results.Ok(new{id=result});});
        driver.MapPost("/vehicles/invitations/{id:int}/respond",async(int id,AcceptVehicleInvite r,HttpContext c,SqlStore s,ChangeFeed feed)=>{await s.RespondVehicleInvite(c.Id(),id,r.Accept);feed.Publish();return Results.Ok(new{ok=true});});
        driver.MapPost("/vehicles/{id:int}/access/{user:int}/revoke",async(int id,int user,HttpContext c,SqlStore s,ChangeFeed feed)=>{await s.RevokeVehicleAccess(c.Id(),id,user);feed.Publish();return Results.Ok(new{ok=true});});
        driver.MapGet("/identity-reviews",(HttpContext c,SqlStore s)=>s.SessionReviews(c.Id()));
        driver.MapPost("/identity-reviews",async(IdentityReviewRequest r,HttpContext c,SqlStore s,ChangeFeed feed)=>{var id=await s.RequestSessionReview(c.Id(),r.BookingId,r.SessionId,r.Reason??"");feed.Publish();return Results.Ok(new{id});});
        driver.MapPost("/sessions/{id:int}/identity/confirm",async(int id,HttpContext c,SqlStore s,ChangeFeed feed)=>{await s.ConfirmAssignedSession(c.Id(),id);feed.Publish();return Results.Ok(new{ok=true});});
        var staff=app.MapGroup("/api/operator").RequireAuthorization("Operator");
        staff.MapGet("/identity-reviews",(SqlStore s)=>s.SessionReviews());
        staff.MapGet("/identity-candidates",(HttpContext c,SqlStore s)=>s.AttributionCandidates(c.Id()));
        staff.MapPost("/identity-reviews/{id:int}/resolve",async(int id,IdentityDecision r,HttpContext c,SqlStore s,ChangeFeed feed)=>{var result=await s.ResolveSessionReview(c.Id(),id,r.Outcome??"",r.Reason??"",r.NewUserId,r.NewVehicleId);feed.Publish();return Results.Ok(result);});
        staff.MapPost("/sessions/{id:int}/assign",async(int id,AssignSessionRequest r,HttpContext c,SqlStore s,ChangeFeed feed)=>{var review=await s.PrepareOperatorAssignment(c.Id(),id,r.UserId,r.VehicleId,r.Reason??"");var result=await s.ResolveSessionReview(c.Id(),review,"Reassigned",r.Reason??"",r.UserId,r.VehicleId);feed.Publish();return Results.Ok(result);});
        staff.MapGet("/reliability",async(SqlStore s)=>{await using var db=await s.Open();return new{runs=await db.Query("SELECT TOP(20) * FROM dbo.ServiceRuns ORDER BY StartedAt DESC"),interruptions=await db.Query("SELECT TOP(100) * FROM dbo.ServiceInterruptions ORDER BY Id DESC")};});
    }
}
public sealed record InviteVehicleRequest(string? Email);
public sealed record AcceptVehicleInvite(bool Accept);
public sealed record IdentityReviewRequest(int? BookingId,int? SessionId,string? Reason);
public sealed record IdentityDecision(string? Outcome,string? Reason,int? NewUserId,int? NewVehicleId);
public sealed record AssignSessionRequest(int UserId,int VehicleId,string? Reason);
