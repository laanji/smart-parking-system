namespace Domain;

public sealed class BusinessException(string message, int status = 409) : Exception(message)
{
    public int Status { get; } = status;
}

public static class ParkingRules
{
    public const int HoldMinutes = 15;
    public const int DebounceSeconds = 5;
    public const int SensorStaleSeconds = 90;

    // A started minute is charged. The rate is frozen when a session opens.
    public static int BillableMinutes(DateTimeOffset entry, DateTimeOffset exit)
    {
        if (exit < entry) throw new ArgumentException("Час виїзду передує заїзду.");
        return Math.Max(1, (int)Math.Ceiling((exit - entry).TotalSeconds / 60));
    }

    public static decimal Cost(DateTimeOffset entry, DateTimeOffset exit, decimal hourlyRate)
    {
        if (hourlyRate < 0) throw new ArgumentOutOfRangeException(nameof(hourlyRate));
        return Math.Round(BillableMinutes(entry, exit) * hourlyRate / 60m, 2, MidpointRounding.AwayFromZero);
    }

    public static string Availability(bool blocked, bool? occupied, bool fresh, bool reserved, bool leased = false)
        => blocked ? "Blocked" : !fresh || occupied is null ? "Unknown" : occupied.Value ? "Occupied" : leased ? "Leased" : reserved ? "Reserved" : "Free";

    public static bool CanArrive(DateTimeOffset now, DateTimeOffset expires) => now < expires;
}
