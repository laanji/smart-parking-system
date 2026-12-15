namespace Domain;

public sealed record LeasePeriod(DateOnly StartDate, DateOnly EndDate, DateTime StartAt, DateTime EndAt)
{
    public int Days => EndDate.DayNumber - StartDate.DayNumber;
    public static LeasePeriod Create(DateOnly start, DateTimeOffset now)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, ReportPeriod.Kyiv).DateTime);
        if (start < today || start > today.AddDays(60))
            throw new BusinessException("Початок оренди: від сьогодні до 60 днів наперед.", 400);
        var end = start.AddMonths(1);
        DateTime Utc(DateOnly day) => TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(TimeOnly.MinValue), ReportPeriod.Kyiv);
        return new(start, end, Utc(start), Utc(end));
    }
}

public sealed record LeaseCharge(int BillableMinutes, int CoveredSeconds, decimal TotalCost);

public static class LeaseRules
{
    public static decimal Refund(decimal price, DateOnly start, DateOnly end, DateTimeOffset created,
        DateTimeOffset now, bool used, bool serviceCancellation)
    {
        if (price < 0 || end <= start) throw new ArgumentException("Некоректні умови договору.");
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, ReportPeriod.Kyiv).DateTime);
        if (serviceCancellation || today < start || (!used && now - created <= TimeSpan.FromMinutes(10)))
            return price;
        var unused = Math.Max(0, end.DayNumber - Math.Max(start.DayNumber, today.DayNumber + 1));
        return Math.Round(price * unused / (end.DayNumber - start.DayNumber), 2, MidpointRounding.AwayFromZero);
    }

    public static LeaseCharge Charge(DateTimeOffset entry, DateTimeOffset exit, decimal rate,
        DateTimeOffset coverageStart, DateTimeOffset coverageEnd)
    {
        if (exit < entry || rate < 0) throw new ArgumentException("Некоректний період або тариф.");
        var left = entry > coverageStart ? entry : coverageStart;
        var right = exit < coverageEnd ? exit : coverageEnd;
        var covered = Math.Max(0, (right - left).TotalSeconds);
        var unpaid = Math.Max(0, (exit - entry).TotalSeconds - covered);
        var minutes = (int)Math.Ceiling(unpaid / 60);
        return new(minutes, (int)Math.Floor(covered),
            Math.Round(minutes * rate / 60m, 2, MidpointRounding.AwayFromZero));
    }
}
