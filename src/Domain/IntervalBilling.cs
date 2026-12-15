namespace Domain;

/// <summary>Frozen rates and versioned allocation of started minutes to charge parts.</summary>
public sealed record ParkingCharge(int RegularMinutes, int OvertimeMinutes, decimal RegularCost, decimal OvertimeCost)
{
    public int BillableMinutes => RegularMinutes + OvertimeMinutes;
    public decimal TotalCost => RegularCost + OvertimeCost;
}

public static class IntervalBilling
{
    public const int OvertimeMultiplier = 4;
    private static int Minutes(TimeSpan duration) => Math.Max(0, checked((int)Math.Ceiling(duration.TotalSeconds / 60)));
    private static decimal Amount(int minutes, decimal rate) => Math.Round(minutes * rate / 60m, 2, MidpointRounding.AwayFromZero);

    public static ParkingCharge Calculate(DateTimeOffset entry, DateTimeOffset exit, decimal rate,
        DateTimeOffset? plannedEnd, bool coveredByLease = false, bool continuousMinuteGrid = true)
    {
        // The persistence contract is datetime2(3). Sub-millisecond transport precision
        // must not turn an exact minute into an additional billable minute.
        static DateTimeOffset Milliseconds(DateTimeOffset value) => new(value.UtcTicks-value.UtcTicks%TimeSpan.TicksPerMillisecond,TimeSpan.Zero);
        entry=Milliseconds(entry);exit=Milliseconds(exit);
        if(plannedEnd.HasValue)plannedEnd=Milliseconds(plannedEnd.Value);
        if (exit < entry) throw new ArgumentException("Виїзд передує заїзду.");
        if (rate < 0) throw new ArgumentOutOfRangeException(nameof(rate));
        var boundary = plannedEnd ?? exit;
        var regular = coveredByLease ? 0 : Minutes((exit < boundary ? exit : boundary) - entry);
        var lateStart = boundary > entry ? boundary : entry;
        var late = plannedEnd.HasValue ? Minutes(exit - lateStart) : 0;
        if(continuousMinuteGrid && !coveredByLease)
        {
            var total=Math.Max(1,Minutes(exit-entry));
            regular=plannedEnd.HasValue?Math.Min(total,Minutes(boundary-entry)):total;
            late=total-regular;
        }
        if (!coveredByLease && regular + late == 0) regular = 1;
        return new(regular, late, Amount(regular, rate), Amount(late, rate * OvertimeMultiplier));
    }

    public static DateTimeOffset? End(DateTimeOffset start, DateTimeOffset? end, bool openEnded, DateTimeOffset now)
    {
        if (openEnded)
        {
            if (end.HasValue || start > now.AddMinutes(1))
                throw new BusinessException("Стоянка до виїзду доступна лише зараз, без заданого завершення.", 400);
            return null;
        }
        var until = end?.ToUniversalTime() ?? start.AddHours(2);
        if (until < start.AddMinutes(15) || until > start.AddDays(7))
            throw new BusinessException("Інтервал стоянки: від 15 хвилин до 7 днів.", 400);
        return until;
    }
}
