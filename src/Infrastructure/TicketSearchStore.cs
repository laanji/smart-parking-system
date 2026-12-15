using Domain;
namespace Infrastructure;

public sealed partial class SqlStore
{
    public async Task<object> SearchTickets(int user, bool all, string? query, string? status, string? kind, int page = 1)
    {
        var q = (query ?? "").Trim(); status = string.IsNullOrWhiteSpace(status) ? null : status; kind = string.IsNullOrWhiteSpace(kind) ? null : kind;
        if (q.Length > 100 || page is < 1 or > 100000) throw new BusinessException("Перевірте пошуковий запит або сторінку.", 400);
        if (status != null && !new[] { "Open", "InProgress", "AwaitingApproval", "Closed", "Active" }.Contains(status)) throw new BusinessException("Некоректний стан звернення.", 400);
        if (kind != null && kind != "General" && kind != "FineAppeal") throw new BusinessException("Некоректний тип звернення.", 400);
        await using var db = await Open(); if (all && !await Staff(db, user)) throw new BusinessException("Доступ заборонено.", 403);
        var pattern = "%" + q.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_").Replace("[", "\\[") + "%";
        const string from = """
            FROM dbo.SupportTickets t JOIN dbo.Users u ON u.Id=t.UserId
            LEFT JOIN dbo.BookingFees f ON f.Id=t.FeeId LEFT JOIN dbo.Bookings b ON b.Id=f.BookingId
            LEFT JOIN dbo.FeeRefunds r ON r.TicketId=t.Id
            WHERE (@all=1 OR t.UserId=@user)
            AND (@status IS NULL OR (@status='Active' AND t.Status<>'Closed') OR t.Status=@status)
            AND (@kind IS NULL OR t.Kind=@kind)
            AND (@q='' OR t.Subject LIKE @pattern ESCAPE '\' OR b.Reference LIKE @pattern ESCAPE '\'
              OR CONVERT(varchar(20),t.Id)=@q OR (@all=1 AND u.FullName LIKE @pattern ESCAPE '\'))
            """;
        var total = await db.Scalar<int>("SELECT COUNT(*) " + from, new { user, all, q, pattern, status, kind });
        const int size = 20; page = Math.Min(page, Math.Max(1, (total + size - 1) / size));
        var items = await db.Query("SELECT t.*,u.FullName OwnerName,f.Amount FeeAmount,b.Reference BookingReference,r.Id RefundId,r.Amount RefundedAmount " + from + " ORDER BY CASE WHEN t.Status='Closed' THEN 1 ELSE 0 END,t.UpdatedAt DESC,t.Id DESC OFFSET @skip ROWS FETCH NEXT @size ROWS ONLY", new { user, all, q, pattern, status, kind, skip = (page - 1) * size, size });
        return new { items, total, page, pageSize = size };
    }
}
