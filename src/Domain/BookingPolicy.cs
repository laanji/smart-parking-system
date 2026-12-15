namespace Domain;

public static class BookingPolicy
{
    public const int ArrivalMinutes = 15;
    public const int AdvanceDays = 30;
    public static DateTimeOffset Arrival(DateTimeOffset? requested, DateTimeOffset now)
    {
        var at = requested?.ToUniversalTime() ?? now;
        if (at < now.AddMinutes(-1) || at > now.AddDays(AdvanceDays)) throw new BusinessException("Дата прибуття: від зараз до 30 днів наперед.", 400);
        return at < now ? now : at;
    }
    public static decimal Guarantee(decimal rate) => Math.Round(rate * 4, 2, MidpointRounding.AwayFromZero);
}
