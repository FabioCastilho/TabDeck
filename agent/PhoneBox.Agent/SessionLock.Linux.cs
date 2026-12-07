using System.Diagnostics;

namespace PhoneBox.Agent;

/// <summary>
/// TabDeck: "Follow the computer lock" also on Linux. The PhoneBox original reads the lock only on macOS
/// (<see cref="MacSessionLock"/>); here the desktop's org.freedesktop.ScreenSaver (KDE Plasma, GNOME and others,
/// X11 or Wayland) says whether the screen is locked. Kept in its own file so merges from upstream stay simple.
/// </summary>
internal static class SessionLock
{
    public static bool Supported => OperatingSystem.IsMacOS() || OperatingSystem.IsLinux();

    public static bool? IsLocked() => OperatingSystem.IsLinux() ? LinuxSessionLock.IsLocked() : MacSessionLock.IsLocked();
}

internal static class LinuxSessionLock
{
    /// <summary>True when the desktop is locked, null when the screen saver service cannot be asked.</summary>
    public static bool? IsLocked()
    {
        try
        {
            var psi = new ProcessStartInfo("busctl")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            foreach (var a in (string[])["--user", "call", "org.freedesktop.ScreenSaver", "/ScreenSaver",
                         "org.freedesktop.ScreenSaver", "GetActive"])
                psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p is null) return null;
            var output = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(3000)) { try { p.Kill(); } catch { } return null; }
            if (p.ExitCode != 0) return null;
            // busctl prints "b true" or "b false"
            return output.Result.Trim() switch { "b true" => true, "b false" => false, _ => null };
        }
        catch { return null; } // no busctl, no session bus
    }
}
