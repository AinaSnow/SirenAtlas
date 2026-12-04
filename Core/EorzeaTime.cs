namespace SirenAtlas.Core;

public static class EorzeaTime
{
    private const double EorzeaMultiplier = 3600.0 / 175.0; // 1440 ET minutes = 70 real minutes

    public static int GetCurrentMinutesOfDay(DateTime utcNow)
    {
        var unixSeconds = new DateTimeOffset(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc)).ToUnixTimeSeconds();
        var eorzeaSeconds = (long)Math.Floor(unixSeconds * EorzeaMultiplier);
        var secondsOfDay = (int)(eorzeaSeconds % 86400);
        if (secondsOfDay < 0) secondsOfDay += 86400;
        return secondsOfDay / 60;
    }

    public static int RawTimeToMinutes(ushort raw)
    {
        if (raw == 0) return 0;
        if (raw == 2400) return 1440;
        var hours = raw / 100;
        var minutes = raw % 100;
        if (hours > 24 || minutes >= 60)
        {
            // Some sheets encode pure hours (0-24) rather than HHMM.
            if (raw <= 24) return raw * 60;
            return Math.Clamp(hours * 60 + Math.Min(minutes, 59), 0, 1440);
        }
        return hours * 60 + minutes;
    }

    public static bool IsWindowOpen(ushort startRaw, ushort endRaw, int currentEtMinutes)
    {
        if (startRaw == endRaw) return true;
        var start = RawTimeToMinutes(startRaw) % 1440;
        var end = RawTimeToMinutes(endRaw) % 1440;
        if (start == end) return true;
        return start < end
            ? currentEtMinutes >= start && currentEtMinutes < end
            : currentEtMinutes >= start || currentEtMinutes < end;
    }

    public static int EtMinutesUntilClose(ushort startRaw, ushort endRaw, int currentEtMinutes)
    {
        if (startRaw == endRaw || !IsWindowOpen(startRaw, endRaw, currentEtMinutes)) return int.MaxValue;
        var end = RawTimeToMinutes(endRaw) % 1440;
        var delta = end - currentEtMinutes;
        if (delta <= 0) delta += 1440;
        return delta;
    }

    public static int EtMinutesUntilOpen(ushort startRaw, ushort endRaw, int currentEtMinutes)
    {
        if (startRaw == endRaw || IsWindowOpen(startRaw, endRaw, currentEtMinutes)) return 0;
        var start = RawTimeToMinutes(startRaw) % 1440;
        var delta = start - currentEtMinutes;
        if (delta < 0) delta += 1440;
        return delta;
    }

    public static double EtMinutesToRealMinutes(int etMinutes) => etMinutes / EorzeaMultiplier;

    public static string FormatEt(int minutesOfDay)
    {
        var normalized = ((minutesOfDay % 1440) + 1440) % 1440;
        return $"{normalized / 60:00}:{normalized % 60:00}";
    }

    public static string FormatRawWindow(ushort startRaw, ushort endRaw)
    {
        if (startRaw == endRaw) return "全天";
        return $"{FormatEt(RawTimeToMinutes(startRaw))}-{FormatEt(RawTimeToMinutes(endRaw))}";
    }
}
