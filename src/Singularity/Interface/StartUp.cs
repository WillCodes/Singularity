using Microsoft.Win32;

namespace Singularity.Interface;

/// <summary>The entry that starts the program with Windows. It is written only when the user asks for it.</summary>
static class StartUp
{
    const string Name = "Singularity", Run = @"Software\Microsoft\Windows\CurrentVersion\Run", Approved = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    static string Command => $"\"{Environment.ProcessPath}\"";

    public enum State { Off, On, BlockedByWindows }

    /// <summary>What will really happen: an entry for another copy does not count, and Task Manager can switch an entry off without removing it.</summary>
    public static State Read()
    {
        try
        {
            using var run = Registry.CurrentUser.OpenSubKey(Run);
            if (run?.GetValue(Name) is not string command || !command.Equals(Command, StringComparison.OrdinalIgnoreCase)) return State.Off;
            using var approved = Registry.CurrentUser.OpenSubKey(Approved);
            return approved?.GetValue(Name) is byte[] { Length: > 0 } flags && (flags[0] & 1) != 0 ? State.BlockedByWindows : State.On;
        }
        catch (Exception e) when (Expected(e)) { return State.Off; }
    }

    public static void Write(bool on)
    {
        try
        {
            using var run = Registry.CurrentUser.CreateSubKey(Run);
            if (on) run.SetValue(Name, Command);
            else run.DeleteValue(Name, false);
        }
        catch (Exception e) when (Expected(e)) { Log.Write($"Start with Windows not changed: {e.Message}"); }
    }

    static bool Expected(Exception e) => e is IOException or UnauthorizedAccessException or System.Security.SecurityException;
}
