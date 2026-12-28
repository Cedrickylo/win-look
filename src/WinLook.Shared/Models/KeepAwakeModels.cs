namespace WinLook.Models;

public enum KeepAwakeMode
{
    Off = 0,
    KeepSystemAwake = 1,
    KeepDisplayAwake = 2,
}

public enum KeepAwakePreset
{
    Indefinite = 0,
    Minutes30 = 30,
    Hours1 = 60,
    Hours2 = 120,
}

public readonly record struct KeepAwakeState(
    KeepAwakeMode Mode,
    KeepAwakePreset Preset,
    DateTimeOffset? ExpiresAtUtc)
{
    public bool IsActive => Mode != KeepAwakeMode.Off;

    public string ToTooltipSuffix() => Mode switch
    {
        KeepAwakeMode.Off => "Keep Awake: Off",
        KeepAwakeMode.KeepSystemAwake => FormatActive("Keep System Awake"),
        KeepAwakeMode.KeepDisplayAwake => FormatActive("Keep Display Awake"),
        _ => "Keep Awake: Off"
    };

    private string FormatActive(string label)
    {
        if (ExpiresAtUtc is not { } exp) return $"{label} (Indefinite)";
        var remaining = exp - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero) return $"{label}";
        return remaining.TotalHours >= 1
            ? $"{label} ({(int)remaining.TotalHours}h {remaining.Minutes}m left)"
            : $"{label} ({Math.Max(1, (int)Math.Ceiling(remaining.TotalMinutes))}m left)";
    }
}
