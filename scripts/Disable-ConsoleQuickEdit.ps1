# Turns off QuickEdit mode in the current console window.
#
# With QuickEdit on, a click in the window starts a text selection ("Select" in the title bar) and
# Windows blocks every program that writes to that console until the selection ends. A service
# blocked like that stops answering requests (for example, the RAG API times out every search).
# Right-click > Mark still selects text when you want to copy from the window.

$signature = @'
using System;
using System.Runtime.InteropServices;
public static class OpsPilotConsoleMode {
    [DllImport("kernel32.dll", SetLastError = true)] public static extern IntPtr GetStdHandle(int handle);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool GetConsoleMode(IntPtr handle, out uint mode);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool SetConsoleMode(IntPtr handle, uint mode);
}
'@

try {
    if (-not ('OpsPilotConsoleMode' -as [type])) { Add-Type -TypeDefinition $signature }
    $stdInput = [OpsPilotConsoleMode]::GetStdHandle(-10)
    $mode = 0
    if ([OpsPilotConsoleMode]::GetConsoleMode($stdInput, [ref]$mode)) {
        $enableQuickEdit = 0x0040
        $enableExtendedFlags = 0x0080
        [void][OpsPilotConsoleMode]::SetConsoleMode($stdInput, ($mode -band (-bnot $enableQuickEdit)) -bor $enableExtendedFlags)
    }
}
catch {
    # Not a console (for example, output is redirected); nothing to change.
}
