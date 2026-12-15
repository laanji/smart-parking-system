using Domain;
namespace Infrastructure;

public sealed partial class SqlStore
{
    // A read model over original business records; no synthesized financial transactions.
    public async Task<object> SpotTimeline(int spot, ReportPeriod period, string? category, int page = 1)
    {
        category = string.IsNullOrWhiteSpace(category) ? null : category;
        if (page is < 1 or > 100000 || category != null && !new[] { "Booking", "Sensor", "Session", "Finance", "Service" }.Contains(category)) throw new BusinessException("Перевірте фільтри історії.", 400);
        await using var db = await Open();
        var rows = await db.Query("SELECT s.Id,s.Number,s.IsActive,z.Id ZoneId,z.Name ZoneName,c.Name CityName FROM dbo.Spots s JOIN dbo.Zones z ON z.Id=s.ZoneId JOIN dbo.Cities c ON c.Id=z.CityId WHERE s.Id=@spot", new { spot });
        if (rows.Count == 0) throw new BusinessException("Місце не знайдено.", 404);
        var zone = rows[0].Int("ZoneId");
        var total = await db.Scalar<int>(TimelineCte + " SELECT COUNT(*) FROM Events WHERE EventAt>=@from AND EventAt<@to AND (@category IS NULL OR Category=@category)", new { spot, zone, from = period.StartUtc, to = period.EndUtc, category });
        const int size = 50; page = Math.Min(page, Math.Max(1, (total + size - 1) / size));
        var items = await db.Query(TimelineCte + " SELECT * FROM Events WHERE EventAt>=@from AND EventAt<@to AND (@category IS NULL OR Category=@category) ORDER BY EventAt DESC,EventKey DESC OFFSET @skip ROWS FETCH NEXT @size ROWS ONLY", new { spot, zone, from = period.StartUtc, to = period.EndUtc, category, skip = (page - 1) * size, size });
        return new { spot = rows[0], items, total, page, pageSize = size, from = period.From, to = period.To, timeZone = "Europe/Kyiv" };
    }

    private const string TimelineCte = """
        WITH LinkedBookings AS(
          SELECT b.* FROM dbo.Bookings b WHERE b.SpotId=@spot OR EXISTS(
            SELECT 1 FROM dbo.ServiceReplacements r WHERE r.BookingId=b.Id AND r.Status='Accepted' AND (r.OldSpotId=@spot OR r.NewSpotId=@spot))
        ), LinkedLeases AS(
          SELECT l.* FROM dbo.Leases l WHERE l.SpotId=@spot OR EXISTS(
            SELECT 1 FROM dbo.ServiceReplacements r WHERE r.LeaseId=l.Id AND r.Status='Accepted' AND (r.OldSpotId=@spot OR r.NewSpotId=@spot))
        ), Events AS(
          SELECT CONCAT('booking:',b.Id) EventKey,b.CreatedAt EventAt,CAST('Booking' AS varchar(20)) Category,
            CAST(N'Бронювання створено' AS nvarchar(150)) Title,
            CONCAT(N'Бронь ',b.Reference,N'. Замовлення пов’язане з цим місцем; поточний час прибуття: ',CONVERT(nvarchar(16),b.ScheduledAt AT TIME ZONE 'UTC' AT TIME ZONE 'FLE Standard Time',120),N' (Київ).') Detail,
            u.FullName Actor,CONVERT(decimal(12,2),NULL) Amount,b.Reference Reference
          FROM LinkedBookings b JOIN dbo.Users u ON u.Id=b.UserId
          UNION ALL SELECT CONCAT('arrival:',b.Id),b.ArrivalConfirmedAt,'Booking',N'Контролер підтвердив відкриття доступу',CONCAT(N'Бронь ',b.Reference),u.FullName,NULL,b.Reference
          FROM LinkedBookings b JOIN dbo.Users u ON u.Id=b.UserId WHERE b.ArrivalConfirmedAt IS NOT NULL
          UNION ALL SELECT CONCAT('booking-close:',b.Id),b.ClosedAt,'Booking',CASE b.Status WHEN 'Cancelled' THEN N'Бронювання скасовано' WHEN 'Expired' THEN N'Вікно прибуття завершилося' ELSE N'Бронювання виконано' END,
            COALESCE(b.CancelReason,N'Заїзд підтверджено датчиком'),N'Сервіс',NULL,b.Reference FROM LinkedBookings b WHERE b.ClosedAt IS NOT NULL
          UNION ALL SELECT CONCAT('reschedule:',h.Id),h.CreatedAt,'Booking',CASE WHEN h.ChangeKind='Extend' THEN N'Стоянку продовжено' ELSE N'Бронювання перенесено' END,
            CONCAT(CONVERT(nvarchar(16),CASE WHEN h.ChangeKind='Extend' THEN h.OldEndsAt ELSE h.OldScheduledAt END AT TIME ZONE 'UTC' AT TIME ZONE 'FLE Standard Time',120),N' → ',CONVERT(nvarchar(16),CASE WHEN h.ChangeKind='Extend' THEN h.NewEndsAt ELSE h.NewScheduledAt END AT TIME ZONE 'UTC' AT TIME ZONE 'FLE Standard Time',120),N' (Київ); тариф ',h.OldRate,N' → ',h.NewRate,N' ₴/год.'),u.FullName,NULL,b.Reference
          FROM dbo.BookingChanges h JOIN LinkedBookings b ON b.Id=h.BookingId JOIN dbo.Users u ON u.Id=h.UserId
          UNION ALL SELECT CONCAT('signal:',e.Id),e.ReceivedAt,'Sensor',CASE WHEN e.Accepted=0 THEN N'Сигнал відхилено' WHEN e.Occupied=1 THEN N'Отримано сигнал присутності' ELSE N'Отримано сигнал відсутності' END,
            CONCAT(N'Послідовність ',e.Sequence,CASE WHEN e.Accepted=0 THEN N'. Застаріла послідовність або вимкнений пристрій; стан не змінено.' ELSE N'. Сирий сигнал; стабільність перевіряється окремо.' END),se.SerialNumber,NULL,NULL
          FROM dbo.SensorEvents e JOIN dbo.Sensors se ON se.Id=e.SensorId WHERE se.SpotId=@spot
          UNION ALL SELECT CONCAT('session-entry:',ps.Id),CASE WHEN ps.ReplacesSessionId IS NULL THEN ps.EntryAt ELSE ps.RecordedAt END,'Session',CASE WHEN ps.ReplacesSessionId IS NULL THEN N'Стоянка почалася' ELSE N'Прив’язку стоянки уточнено' END,
            CASE WHEN ps.UserId IS NULL THEN N'Невстановлений заїзд' WHEN ps.LeaseId IS NOT NULL THEN CONCAT(N'За абонементом №',ps.LeaseId) ELSE CONCAT(N'Бронь ',b.Reference,N'; ставка ',ps.HourlyRate,N' ₴/год') END,COALESCE(u.FullName,N'Невстановлений водій'),NULL,b.Reference
          FROM dbo.ParkingSessions ps LEFT JOIN dbo.Users u ON u.Id=ps.UserId LEFT JOIN dbo.Bookings b ON b.Id=ps.BookingId WHERE ps.SpotId=@spot
          UNION ALL SELECT CONCAT('session-exit:',ps.Id),ps.ExitAt,'Session',N'Виїзд і розрахунок стоянки',
            CONCAT(CASE WHEN ps.BillingWaived=1 THEN N'Початкову прив’язку й нарахування скасовано. ' ELSE N'' END,N'Сесія №',ps.Id,N'; платних хвилин: ',ps.BillableMinutes,CASE WHEN ps.NeedsReview=1 THEN N'. Попередня сума, очікує перевірки.' ELSE N'. Нарахована вартість; оплата показана окремо.' END),N'Сервіс',ps.TotalCost,b.Reference
          FROM dbo.ParkingSessions ps LEFT JOIN dbo.Bookings b ON b.Id=ps.BookingId WHERE ps.SpotId=@spot AND ps.ExitAt IS NOT NULL
          UNION ALL SELECT CONCAT('wallet:',w.Id),w.CreatedAt,'Finance',CASE w.Kind WHEN 'SessionRefund' THEN N'Повернення за стоянку' WHEN 'SessionDebit' THEN N'Списання за стоянку' WHEN 'NoShowDebit' THEN N'Списання за неявку' WHEN 'NoShowRefund' THEN N'Повернення штрафу' WHEN 'LeaseDebit' THEN N'Оплата абонемента' ELSE N'Повернення за абонемент' END,
            CONCAT(N'Операція балансу №',w.Id),u.FullName,w.Amount,COALESCE(b.Reference,pb.Reference)
          FROM dbo.WalletEntries w JOIN dbo.Users u ON u.Id=w.UserId LEFT JOIN dbo.ParkingSessions ps ON ps.Id=w.SessionId
          LEFT JOIN dbo.Bookings pb ON pb.Id=ps.BookingId LEFT JOIN dbo.BookingFees f ON f.Id=w.FeeId LEFT JOIN LinkedBookings b ON b.Id=f.BookingId
          LEFT JOIN LinkedLeases l ON l.Id=w.LeaseId WHERE w.Kind<>'TopUp' AND (ps.SpotId=@spot OR b.Id IS NOT NULL OR l.Id IS NOT NULL)
          UNION ALL SELECT CONCAT('receipt:',p.Id),p.IssuedAt,'Finance',N'Квитанція сформована',CONCAT(N'Квитанція ',p.Reference,N'; загалом ',p.Amount,N' ₴. Це підтвердження оплати, не додаткове списання.'),N'Сервіс',NULL,b.Reference
          FROM dbo.SessionReceipts p JOIN dbo.ParkingSessions ps ON ps.Id=p.SessionId LEFT JOIN dbo.Bookings b ON b.Id=ps.BookingId WHERE ps.SpotId=@spot
          UNION ALL SELECT CONCAT('fee:',f.Id),f.CreatedAt,'Finance',N'Нараховано штраф за неявку',N'Нарахування не означає повну оплату; фактичні списання показані окремо.',N'Сервіс',f.Amount,b.Reference FROM dbo.BookingFees f JOIN LinkedBookings b ON b.Id=f.BookingId
          UNION ALL SELECT CONCAT('refund-decision:',r.Id),r.CreatedAt,'Service',N'Погоджено скасування штрафу',r.Reason,u.FullName,r.Amount,b.Reference
          FROM dbo.FeeRefunds r JOIN dbo.BookingFees f ON f.Id=r.FeeId JOIN LinkedBookings b ON b.Id=f.BookingId JOIN dbo.Users u ON u.Id=r.ApprovedBy
          UNION ALL SELECT CONCAT('lease:',l.Id),l.CreatedAt,'Booking',N'Абонемент оформлено',CONCAT(N'Абонемент №',l.Id,N'; ',CONVERT(nvarchar(10),l.StartDate,23),N' — ',CONVERT(nvarchar(10),l.EndDate,23)),u.FullName,NULL,NULL FROM LinkedLeases l JOIN dbo.Users u ON u.Id=l.UserId
          UNION ALL SELECT CONCAT('lease-cancel:',l.Id),l.CancelledAt,'Booking',N'Абонемент скасовано',l.CancelReason,N'Сервіс',NULL,NULL FROM LinkedLeases l WHERE l.CancelledAt IS NOT NULL
          UNION ALL SELECT CONCAT('replacement:',r.Id),r.CreatedAt,'Service',N'Запропоновано заміну місця',CONCAT(a.Number,N' → ',b.Number,N'. ',r.Reason),COALESCE(u.FullName,N'Система'),NULL,bk.Reference
          FROM dbo.ServiceReplacements r JOIN dbo.Spots a ON a.Id=r.OldSpotId JOIN dbo.Spots b ON b.Id=r.NewSpotId LEFT JOIN dbo.Users u ON u.Id=r.OfferedBy LEFT JOIN dbo.Bookings bk ON bk.Id=r.BookingId WHERE r.OldSpotId=@spot OR r.NewSpotId=@spot
          UNION ALL SELECT CONCAT('replacement-response:',r.Id),r.RespondedAt,'Service',CASE WHEN r.Status='Accepted' THEN N'Заміну прийнято' ELSE N'Пропозицію заміни закрито' END,CONCAT(a.Number,N' → ',b.Number),u.FullName,NULL,bk.Reference
          FROM dbo.ServiceReplacements r JOIN dbo.Spots a ON a.Id=r.OldSpotId JOIN dbo.Spots b ON b.Id=r.NewSpotId JOIN dbo.Users u ON u.Id=r.UserId LEFT JOIN dbo.Bookings bk ON bk.Id=r.BookingId WHERE (r.OldSpotId=@spot OR r.NewSpotId=@spot) AND r.RespondedAt IS NOT NULL
          UNION ALL SELECT CONCAT('maintenance:',m.Id),m.CreatedAt,'Service',N'Заплановано роботи на парковці',CONCAT(m.Reason,N'. Період: ',CONVERT(nvarchar(16),m.StartsAt AT TIME ZONE 'UTC' AT TIME ZONE 'FLE Standard Time',120),N' — ',CONVERT(nvarchar(16),m.EndsAt AT TIME ZONE 'UTC' AT TIME ZONE 'FLE Standard Time',120),N' (Київ).'),u.FullName,NULL,NULL
          FROM dbo.MaintenanceWindows m JOIN dbo.Users u ON u.Id=m.CreatedBy WHERE m.ZoneId=@zone
          UNION ALL SELECT CONCAT('maintenance-cancel:',m.Id),m.CancelledAt,'Service',N'Планові роботи скасовано',m.Reason,N'Сервіс',NULL,NULL FROM dbo.MaintenanceWindows m WHERE m.ZoneId=@zone AND m.CancelledAt IS NOT NULL
          UNION ALL SELECT CONCAT('incident:',i.Id),i.CreatedAt,'Service',N'Зареєстровано інцидент',CONCAT(CASE i.Type WHEN 'SensorOffline' THEN N'Датчик без зв’язку' WHEN 'UnauthorizedParking' THEN N'Невстановлений заїзд' WHEN 'UserReport' THEN N'Звернення водія' ELSE N'Неявка' END,N'. ',i.Description),N'Сервіс',NULL,NULL FROM dbo.Incidents i WHERE i.SpotId=@spot
          UNION ALL SELECT CONCAT('precheck:',p.Id),p.CheckedAt,'Service',N'Перевірка перед прибуттям',p.Reason,N'Сервіс',NULL,b.Reference FROM dbo.BookingAvailabilityChecks p JOIN LinkedBookings b ON b.Id=p.BookingId
          UNION ALL SELECT CONCAT('identity-review:',d.Id),d.CreatedAt,'Service',N'Прив’язка авто на перевірці',d.Reason,u.FullName,NULL,b.Reference FROM dbo.SessionDisputes d JOIN dbo.Users u ON u.Id=d.UserId LEFT JOIN dbo.ParkingSessions ps ON ps.Id=d.SessionId LEFT JOIN dbo.Bookings b ON b.Id=d.BookingId WHERE COALESCE(ps.SpotId,b.SpotId)=@spot
          UNION ALL SELECT CONCAT('identity-decision:',d.Id),d.ResolvedAt,'Service',N'Рішення щодо прив’язки авто',d.Resolution,u.FullName,NULL,b.Reference FROM dbo.SessionDisputes d JOIN dbo.Users u ON u.Id=d.ResolvedBy LEFT JOIN dbo.ParkingSessions ps ON ps.Id=d.SessionId LEFT JOIN dbo.Bookings b ON b.Id=d.BookingId WHERE COALESCE(ps.SpotId,b.SpotId)=@spot AND d.ResolvedAt IS NOT NULL
          UNION ALL SELECT CONCAT('service-gap:',g.Id),g.EndedAt,'Service',N'Зафіксовано перерву сервісу',CONCAT(CONVERT(nvarchar(16),g.StartedAt AT TIME ZONE 'UTC' AT TIME ZONE 'FLE Standard Time',120),N' — ',CONVERT(nvarchar(16),g.EndedAt AT TIME ZONE 'UTC' AT TIME ZONE 'FLE Standard Time',120),N' (Київ). ',g.Reason),N'Сервіс',NULL,NULL FROM dbo.ServiceInterruptions g
          UNION ALL SELECT CONCAT('audit:',a.Id),a.CreatedAt,CASE WHEN a.Action='StableSignal' THEN 'Sensor' ELSE 'Service' END,
            CASE a.Action WHEN 'StableSignal' THEN N'Сигнал стабілізовано' WHEN 'BlockSpot' THEN N'Місце заблоковано' WHEN 'UnblockSpot' THEN N'Блокування знято' WHEN 'DeviceRestart' THEN N'Пристрій перезапущено' WHEN 'ServiceBarrier' THEN N'Обслуговування блокіратора' WHEN 'RequestBarrierOpen' THEN N'Запит відкриття блокіратора' WHEN 'BarrierConfirmed' THEN N'Отримано стан блокіратора' WHEN 'SensorEnabled' THEN N'Змінено доступність датчика' WHEN 'ResolveIncident' THEN N'Інцидент опрацьовано' ELSE N'Стоянку перевірено оператором' END,
            a.Detail,COALESCE(u.FullName,N'Система'),NULL,NULL
          FROM dbo.AuditLog a LEFT JOIN dbo.Users u ON u.Id=a.UserId WHERE
            (a.EntityType='Spot' AND a.EntityId=@spot AND a.Action IN('BlockSpot','UnblockSpot','StableSignal')) OR
            (a.EntityType='Barrier' AND EXISTS(SELECT 1 FROM dbo.ParkingBarriers pb WHERE pb.Id=a.EntityId AND pb.SpotId=@spot)) OR
            (a.EntityType='Sensor' AND a.Action IN('SensorEnabled','DeviceRestart') AND EXISTS(SELECT 1 FROM dbo.Sensors s WHERE s.Id=a.EntityId AND s.SpotId=@spot)) OR
            (a.EntityType='Incident' AND a.Action='ResolveIncident' AND EXISTS(SELECT 1 FROM dbo.Incidents i WHERE i.Id=a.EntityId AND i.SpotId=@spot)) OR
            (a.EntityType='Session' AND a.Action='ReviewSession' AND EXISTS(SELECT 1 FROM dbo.ParkingSessions ps WHERE ps.Id=a.EntityId AND ps.SpotId=@spot))
        )
        """;
}
