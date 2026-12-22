using System.Runtime.InteropServices;
using System.Windows.Forms;
using static Singularity.Interface.Win32;

namespace Singularity.Interface;

/// <summary>A hidden top-level window for what Windows only tells windows: theme changes, a locked session, a display switched off. Main thread.</summary>
sealed class SystemListener : NativeWindow, IDisposable
{
    static readonly Guid DisplayState = new("6fe69556-704a-47a0-8f24-c28d936fda47");

    readonly nint _power;
    bool _locked, _off;

    /// <summary>The taskbar's colour or DPI may have changed.</summary>
    public Action? ThemeChanged { get; init; }
    /// <summary>True while nobody can see any display.</summary>
    public Action<bool>? AwayChanged { get; init; }

    public SystemListener()
    {
        CreateHandle(new CreateParams { Caption = "Singularity system events", Style = unchecked((int)Desktop.Native.WS_POPUP) });
        _power = RegisterPowerSettingNotification(Handle, DisplayState, 0); // Answers at once with the present state.
        WTSRegisterSessionNotification(Handle, 0);
    }

    protected override void WndProc(ref Message m)
    {
        switch ((uint)m.Msg)
        {
            case WM_SETTINGCHANGE or WM_THEMECHANGED or WM_DPICHANGED: ThemeChanged?.Invoke(); break;
            case WM_POWERBROADCAST when m.WParam == PBT_POWERSETTINGCHANGE:
                var setting = Marshal.PtrToStructure<PowerSetting>(m.LParam);
                if (setting.Setting == DisplayState) Report(_locked, setting.Value == 0);
                break;
            case WM_WTSSESSION_CHANGE when m.WParam is WTS_SESSION_LOCK or WTS_SESSION_UNLOCK: Report(m.WParam == WTS_SESSION_LOCK, _off); break;
        }
        base.WndProc(ref m);
    }

    void Report(bool locked, bool off)
    {
        bool before = _locked || _off;
        (_locked, _off) = (locked, off);
        if ((locked || off) != before) AwayChanged?.Invoke(!before);
    }

    public void Dispose()
    {
        UnregisterPowerSettingNotification(_power);
        WTSUnRegisterSessionNotification(Handle);
        DestroyHandle();
    }
}
