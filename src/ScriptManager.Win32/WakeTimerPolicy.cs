using System.Runtime.InteropServices;

namespace ScriptManager.Win32;

/// <summary>Windows' "Allow wake timers" power option for the active power plan.</summary>
public enum WakeTimerState
{
    Unknown,
    Disabled,
    Enabled,
    ImportantOnly
}

/// <summary>Reads and turns on "Allow wake timers" (Sleep › Allow wake timers) in the active power plan.</summary>
public static class WakeTimerPolicy
{
    private static readonly Guid SubSleep = new("238C9FA8-0AAD-41ED-83F4-97BE242C8F20");
    private static readonly Guid AllowWakeTimers = new("BD3B718A-0680-4D9D-8AB2-E1D2B4AC806D");

    /// <summary>The setting when plugged in, and on battery.</summary>
    public static (WakeTimerState Ac, WakeTimerState Dc) Read()
    {
        if (PowerGetActiveScheme(IntPtr.Zero, out var schemePtr) != 0)
            return (WakeTimerState.Unknown, WakeTimerState.Unknown);
        try
        {
            var scheme = Marshal.PtrToStructure<Guid>(schemePtr);
            var sub = SubSleep;
            var setting = AllowWakeTimers;
            var ac = PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref setting, out var acValue) == 0
                ? ToState(acValue) : WakeTimerState.Unknown;
            var dc = PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref setting, out var dcValue) == 0
                ? ToState(dcValue) : WakeTimerState.Unknown;
            return (ac, dc);
        }
        finally
        {
            LocalFree(schemePtr);
        }
    }

    /// <summary>Allows wake timers on AC power (and on battery) in the active power plan.</summary>
    public static (bool Success, string? ErrorMessage) Enable()
    {
        if (PowerGetActiveScheme(IntPtr.Zero, out var schemePtr) != 0)
            return (false, "Could not read the active power plan.");
        try
        {
            var scheme = Marshal.PtrToStructure<Guid>(schemePtr);
            var sub = SubSleep;
            var setting = AllowWakeTimers;
            var ac = PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref setting, 1);
            var dc = PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref setting, 1);
            if (ac != 0)
                return (false, $"PowerWriteACValueIndex failed ({ac}).");
            _ = dc; // Desktops have no battery setting; ignore its result.
            var apply = PowerSetActiveScheme(IntPtr.Zero, ref scheme);
            return apply == 0 ? (true, null) : (false, $"PowerSetActiveScheme failed ({apply}).");
        }
        finally
        {
            LocalFree(schemePtr);
        }
    }

    private static WakeTimerState ToState(uint value) => value switch
    {
        0 => WakeTimerState.Disabled,
        1 => WakeTimerState.Enabled,
        2 => WakeTimerState.ImportantOnly,
        _ => WakeTimerState.Unknown
    };

    [DllImport("powrprof.dll")]
    private static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerSetActiveScheme(IntPtr userRootPowerKey, ref Guid schemeGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerReadACValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid,
        ref Guid subGroupOfPowerSettingsGuid, ref Guid powerSettingGuid, out uint acValueIndex);

    [DllImport("powrprof.dll")]
    private static extern uint PowerReadDCValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid,
        ref Guid subGroupOfPowerSettingsGuid, ref Guid powerSettingGuid, out uint dcValueIndex);

    [DllImport("powrprof.dll")]
    private static extern uint PowerWriteACValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid,
        ref Guid subGroupOfPowerSettingsGuid, ref Guid powerSettingGuid, uint acValueIndex);

    [DllImport("powrprof.dll")]
    private static extern uint PowerWriteDCValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid,
        ref Guid subGroupOfPowerSettingsGuid, ref Guid powerSettingGuid, uint dcValueIndex);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);
}
