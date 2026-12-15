namespace Domain;

/// <summary>Inclusive Kyiv calendar dates converted to a half-open UTC interval.</summary>
public sealed record ReportPeriod(DateOnly From, DateOnly To, DateTime StartUtc, DateTime EndUtc)
{
    public static readonly TimeZoneInfo Kyiv = TimeZoneInfo.FindSystemTimeZoneById(
        OperatingSystem.IsWindows() ? "FLE Standard Time" : "Europe/Kyiv");

    public static DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Kyiv));

    public static ReportPeriod Create(DateOnly? from, DateOnly? to)
    {
        var last = to ?? Today;
        var first = from ?? last.AddDays(-29);
        if (last < first || last.DayNumber - first.DayNumber >= 366 || last == DateOnly.MaxValue)
            throw new BusinessException("Оберіть від 1 до 366 календарних днів.", 400);
        DateTime Utc(DateOnly date) => TimeZoneInfo.ConvertTimeToUtc(
            date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified), Kyiv);
        return new(first, last, Utc(first), Utc(last.AddDays(1)));
    }
}
