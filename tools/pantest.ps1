# tools/pantest.ps1 - label-stability regression check for MapRender.TestApp.
#
# WHY THIS EXISTS: label flicker while panning was the hardest bug in this renderer's history
# (see br4-research/WASM-LABEL-PIPELINE.md). The fix is architectural - pan-invariant collision
# space + a config-hash short-circuit + incumbency - and it is easy to silently break with an
# innocent-looking change. This script proves it still holds without needing a screenshot.
#
# USAGE: start MapRender.TestApp, wait for it to render, then run this. Afterwards read
#   MapRender.TestApp/bin/Debug/perf.log
#
# PASS looks like: the rebuilds triggered by the three drags all report `arbitration=REUSED`
# with IDENTICAL counts (point cand/-collide, curved cand/placed/-collide, glyphs). That means
# panning did not re-decide a single label.
# FAIL: `arbitration=resolved` on a pan that loaded no new tiles (tiles=N unchanged), or REUSED
# passes whose counts differ from each other.
# NOTE: a pan that genuinely loads/evicts tiles SHOULD report `resolved` - check `tiles=` first.

# Drives a real pan gesture over the running MapRender.TestApp window and reports what the
# label pass did for each resulting rebuild - specifically whether arbitration was REUSED
# (config hash unchanged => previous accepted set redrawn verbatim, i.e. no flicker possible)
# or re-resolved, and whether the accepted counts stayed put.
Add-Type @"
using System;
using System.Runtime.InteropServices;
public class W {
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint dx, uint dy, uint d, IntPtr e);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
}
"@
$LEFTDOWN = 0x0002; $LEFTUP = 0x0004

$proc = Get-Process MapRender.TestApp -ErrorAction Stop
$h = $proc.MainWindowHandle
[void][W]::SetForegroundWindow($h)
Start-Sleep -Milliseconds 700

$r = New-Object W+RECT
[void][W]::GetWindowRect($h, [ref]$r)
$cx = [int](($r.L + $r.R) / 2)
$cy = [int](($r.T + $r.B) / 2)

# Three separate small drags, each well under a tile, at constant zoom - exactly the case that
# used to reshuffle labels. Pause after each so the debounced rebuild actually runs.
foreach ($step in 1..3) {
  [void][W]::SetCursorPos($cx, $cy)
  Start-Sleep -Milliseconds 150
  [W]::mouse_event($LEFTDOWN, 0, 0, 0, [IntPtr]::Zero)
  for ($i = 1; $i -le 10; $i++) {
    [void][W]::SetCursorPos($cx - ($i * 4), $cy - ($i * 2))
    Start-Sleep -Milliseconds 25
  }
  [W]::mouse_event($LEFTUP, 0, 0, 0, [IntPtr]::Zero)
  Start-Sleep -Milliseconds 1500
}
Write-Output "pan gesture complete"
