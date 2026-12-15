using Domain;
namespace Infrastructure;

public sealed partial class SqlStore
{
    private static string SupportText(string? value, int min = 3, int max = 2000)
    { var s = (value ?? "").Trim(); if (s.Length < min || s.Length > max) throw new BusinessException($"Текст: від {min} до {max} символів.", 400); return s; }
    private static async Task<bool> Staff(SqlSession db, int user) => await db.Scalar<int>("SELECT COUNT(*) FROM dbo.UserRoles WHERE UserId=@user AND RoleCode IN('Operator','Administrator')", new { user }) > 0;
    private static async Task<Dictionary<string, object?>> TicketFor(SqlSession db, int user, int id)
    {
        var rows = await db.Query("SELECT t.*,u.FullName OwnerName,f.Amount FeeAmount,b.Reference BookingReference,r.Id RefundId,r.Amount RefundedAmount,r.Reason RefundReason FROM dbo.SupportTickets t JOIN dbo.Users u ON u.Id=t.UserId LEFT JOIN dbo.BookingFees f ON f.Id=t.FeeId LEFT JOIN dbo.Bookings b ON b.Id=f.BookingId LEFT JOIN dbo.FeeRefunds r ON r.TicketId=t.Id WHERE t.Id=@id AND (t.UserId=@user OR EXISTS(SELECT 1 FROM dbo.UserRoles ur WHERE ur.UserId=@user AND ur.RoleCode IN('Operator','Administrator')))", new { id, user });
        if (rows.Count == 0) throw new BusinessException("Звернення не знайдено.", 404); return rows[0];
    }
    public async Task<object> Tickets(int user, bool all = false)
    {
        await using var db = await Open(); if (all && !await Staff(db, user)) throw new BusinessException("Доступ заборонено.", 403);
        return await db.Query("SELECT TOP(100) t.*,u.FullName OwnerName,f.Amount FeeAmount,b.Reference BookingReference,r.Id RefundId,r.Amount RefundedAmount FROM dbo.SupportTickets t JOIN dbo.Users u ON u.Id=t.UserId LEFT JOIN dbo.BookingFees f ON f.Id=t.FeeId LEFT JOIN dbo.Bookings b ON b.Id=f.BookingId LEFT JOIN dbo.FeeRefunds r ON r.TicketId=t.Id WHERE (@all=1 OR t.UserId=@user) ORDER BY CASE WHEN t.Status='Closed' THEN 1 ELSE 0 END,t.UpdatedAt DESC,t.Id DESC", new { user, all });
    }
    public async Task<object> Ticket(int user, int id)
    {
        await using var db = await Open(); var ticket = await TicketFor(db, user, id);
        var messages = await db.Query("SELECT m.Id,m.AuthorId,u.FullName AuthorName,m.Body,m.CreatedAt,CAST(CASE WHEN EXISTS(SELECT 1 FROM dbo.UserRoles ur WHERE ur.UserId=m.AuthorId AND ur.RoleCode IN('Operator','Administrator')) THEN 1 ELSE 0 END AS bit) IsStaff FROM dbo.SupportMessages m JOIN dbo.Users u ON u.Id=m.AuthorId WHERE m.TicketId=@id ORDER BY m.Id", new { id });
        return new { ticket, messages };
    }
    public Task<object> OpenTicket(int user, string? subject, string? message, int? fee) => Transaction<object>(async db =>
    {
        var title = SupportText(subject, 3, 150); var body = SupportText(message); await LockUser(db, user);
        if (fee.HasValue)
        {
            if (await db.Scalar<int>("SELECT COUNT(*) FROM dbo.BookingFees WHERE Id=@fee AND UserId=@user", new { fee, user }) == 0) throw new BusinessException("Штраф не знайдено.", 404);
            var existing = await db.Scalar<int>("SELECT Id FROM dbo.SupportTickets WHERE FeeId=@fee", new { fee });
            if (existing != 0) return new { id = existing, repeated = true };
        }
        if (await db.Scalar<int>("SELECT COUNT(*) FROM dbo.SupportTickets WHERE UserId=@user AND Status<>'Closed'", new { user }) >= 10) throw new BusinessException("Можна мати до десяти відкритих звернень.");
        var id = await db.Scalar<int>("INSERT dbo.SupportTickets(UserId,Kind,FeeId,Subject) VALUES(@user,@kind,@fee,@title); SELECT CAST(SCOPE_IDENTITY() AS int)", new { user, kind = fee.HasValue ? "FineAppeal" : "General", fee, title });
        await db.Execute("INSERT dbo.SupportMessages(TicketId,AuthorId,Body) VALUES(@id,@user,@body)", new { id, user, body });
        await Audit(db, user, "OpenSupportTicket", "SupportTicket", id, fee.HasValue ? "Оскарження штрафу" : "Звернення до підтримки"); return new { id, repeated = false };
    });
    public Task ReplyTicket(int user, int id, string? message, string? status) => Transaction(async db =>
    {
        var body = SupportText(message); var initial = await TicketFor(db, user, id); var owner = initial.Int("UserId");
        await LockUser(db, owner, true); var t = await TicketFor(db, user, id); var staff = await Staff(db, user);
        if (!staff && status != null) throw new BusinessException("Стан змінює працівник підтримки.", 403);
        var next = staff ? status ?? t.Text("Status") : t["RefundId"] != null ? "Closed" : "Open";
        if (!new[] { "Open", "InProgress", "AwaitingApproval", "Closed" }.Contains(next)) throw new BusinessException("Некоректний стан звернення.", 400);
        if (next == "AwaitingApproval" && t["FeeId"] == null) throw new BusinessException("Погодження повернення доступне лише для штрафу.", 400);
        if (t["RefundId"] != null && next != "Closed") throw new BusinessException("Повернення вже підтверджено. Рішення зберігається в історії.");
        await db.Execute("INSERT dbo.SupportMessages(TicketId,AuthorId,Body) VALUES(@id,@user,@body); UPDATE dbo.SupportTickets SET Status=@next,UpdatedAt=SYSUTCDATETIME() WHERE Id=@id", new { id, user, body, next });
        if (user != owner) await Notify(db, owner, "ticket-reply:" + Guid.NewGuid().ToString("N"), "Підтримка відповіла на звернення №" + id + ". Листування доступне у профілі.", "#profile");
        await Audit(db, user, "ReplySupportTicket", "SupportTicket", id, "Стан: " + next); return true;
    });
    public Task<object> ApproveFineRefund(int admin, int id, string? reason) => Transaction<object>(async db =>
    {
        var text = SupportText(reason, 5, 500);
        if (await db.Scalar<int>("SELECT COUNT(*) FROM dbo.UserRoles WHERE UserId=@admin AND RoleCode='Administrator'", new { admin }) == 0) throw new BusinessException("Повернення підтверджує адміністратор.", 403);
        var initial = await TicketFor(db, admin, id); var user = initial.Int("UserId"); await LockUser(db, user, true); var t = await TicketFor(db, admin, id);
        if (t["RefundId"] != null) return new { amount = t.Money("RefundedAmount"), repeated = true };
        if (t.Text("Kind") != "FineAppeal" || t.Text("Status") != "AwaitingApproval") throw new BusinessException("Спочатку підтримка має передати оскарження на погодження.");
        var fee = t.Int("FeeId"); var amount = await db.Scalar<decimal>("SELECT COALESCE(-SUM(Amount),0) FROM dbo.WalletEntries WHERE FeeId=@fee AND Kind='NoShowDebit'", new { fee });
        await db.Execute("INSERT dbo.FeeRefunds(FeeId,UserId,TicketId,Amount,Reason,ApprovedBy) VALUES(@fee,@user,@id,@amount,@text,@admin)", new { fee, user, id, amount, text, admin });
        if (amount > 0) await db.Execute("INSERT dbo.WalletEntries(UserId,Kind,Amount,OperationKey,FeeId) VALUES(@user,'NoShowRefund',@amount,@key,@fee)", new { user, amount, fee, key = "fee-refund:" + fee });
        var body = $"Штраф скасовано. Повернено фактично сплачені {amount:0.00} ₴; несплачений залишок анульовано. Причина: {text}";
        await db.Execute("INSERT dbo.SupportMessages(TicketId,AuthorId,Body) VALUES(@id,@admin,@body); UPDATE dbo.SupportTickets SET Status='Closed',UpdatedAt=SYSUTCDATETIME() WHERE Id=@id", new { id, admin, body });
        await Notify(db, user, "fee-refund:" + fee, $"Штраф скасовано. На баланс повернено {amount:0.00} ₴; несплачений залишок анульовано. Причина — у листуванні з підтримкою.", "#wallet"); await Audit(db, admin, "ApproveFineRefund", "SupportTicket", id, $"Штраф №{fee}; повернено {amount:0.00}; обґрунтування збережене у FeeRefunds"); return new { amount, repeated = false };
    });
}
