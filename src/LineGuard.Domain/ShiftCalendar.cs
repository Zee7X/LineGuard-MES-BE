namespace LineGuard.Domain;

/// <summary>
/// Fixed three-shift calendar in plant local time:
/// Shift 1 07:00-15:00, Shift 2 15:00-23:00, Shift 3 23:00-07:00 (belongs to the date it starts on).
/// </summary>
public static class ShiftCalendar
{
    public static readonly TimeSpan ShiftLength = TimeSpan.FromHours(8);

    public static TimeSpan StartOf(ShiftCode shift) => shift switch
    {
        ShiftCode.Shift1 => TimeSpan.FromHours(7),
        ShiftCode.Shift2 => TimeSpan.FromHours(15),
        ShiftCode.Shift3 => TimeSpan.FromHours(23),
        _ => throw new ArgumentOutOfRangeException(nameof(shift)),
    };

    /// <summary>Returns the UTC window [start, end) of a shift that starts on the given plant-local date.</summary>
    public static (DateTime StartUtc, DateTime EndUtc) WindowUtc(DateOnly plantDate, ShiftCode shift, TimeZoneInfo plantZone)
    {
        var localStart = plantDate.ToDateTime(TimeOnly.MinValue).Add(StartOf(shift));
        var startUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(localStart, DateTimeKind.Unspecified), plantZone);
        return (startUtc, startUtc.Add(ShiftLength));
    }

    /// <summary>Resolves the shift (and its plant-local start date) that contains the given UTC instant.</summary>
    public static (DateOnly PlantDate, ShiftCode Shift) Resolve(DateTime utc, TimeZoneInfo plantZone)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), plantZone);
        var date = DateOnly.FromDateTime(local);
        var tod = local.TimeOfDay;
        if (tod >= TimeSpan.FromHours(7) && tod < TimeSpan.FromHours(15)) return (date, ShiftCode.Shift1);
        if (tod >= TimeSpan.FromHours(15) && tod < TimeSpan.FromHours(23)) return (date, ShiftCode.Shift2);
        // 23:00-24:00 belongs to today's shift 3, 00:00-07:00 to yesterday's shift 3.
        return tod >= TimeSpan.FromHours(23) ? (date, ShiftCode.Shift3) : (date.AddDays(-1), ShiftCode.Shift3);
    }

    public static DateOnly PlantDate(DateTime utc, TimeZoneInfo plantZone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), plantZone));
}
