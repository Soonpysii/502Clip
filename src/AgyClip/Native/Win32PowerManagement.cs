using System.Runtime.InteropServices;

namespace AgyClip.Native;

/// <summary>
/// Abstraction over Win32 power execution state so KeepAwakeService can be unit-tested cleanly.
/// </summary>
public interface IExecutionStateProvider
{
    bool SetKeepAwake(bool enable);
}

/// <summary>
/// Native Win32 kernel32 SetThreadExecutionState wrapper preventing both system sleep and display off
/// while enabled, and cleanly restoring normal OS power management on disable or exit.
/// </summary>
public sealed class Win32ExecutionStateProvider : IExecutionStateProvider
{
    public const uint ES_SYSTEM_REQUIRED = 0x00000001;
    public const uint ES_DISPLAY_REQUIRED = 0x00000002;
    public const uint ES_CONTINUOUS = 0x80000000;

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern uint SetThreadExecutionState(uint esFlags);

    public bool SetKeepAwake(bool enable)
    {
        uint flags = enable
            ? ES_CONTINUOUS | ES_SYSTEM_REQUIRED | ES_DISPLAY_REQUIRED
            : ES_CONTINUOUS;
        return SetThreadExecutionState(flags) != 0;
    }
}
