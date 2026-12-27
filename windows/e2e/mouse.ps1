# Dragging, long presses, keys that stay down between steps, turning the view, and remembering windows.
# Dot-sourced by run.ps1, which has Run, Expect and Shot.
Add-Type "using System.Runtime.InteropServices; public static class Win { [DllImport(""user32.dll"")] public static extern bool SwapMouseButton(bool s); [DllImport(""user32.dll"")] public static extern bool MoveWindow(System.IntPtr h, int x, int y, int w, int t, bool r); [DllImport(""user32.dll"")] public static extern bool GetWindowRect(System.IntPtr h, out R r); [DllImport(""user32.dll"")] public static extern short GetAsyncKeyState(int k); public struct R { public int L, T, Ri, B; } }"
if (Test-Path $edge) {
  Copy-Item "$PSScriptRoot\mouse.html" "$Out\mouse.html"
  Start-Process $edge "--no-first-run --user-data-dir=$env:TEMP\edge-e2e file:///$($Out -replace '\\','/')/mouse.html"; Start-Sleep 5
  $t = Run "mouse" "play with this page for me, thanks" @("look", "drag #{id:Card} #{id:Basket}`nlook", "hold mouse #{id:Press} 1200`nlook", "drag #{id:Begin} #{id:Corner} #{id:Finish}`nlook", "down shift`nlook", "click #{id:Tick}`nlook", "look",
    "click #{id:Tick}`nup shift`nclick #{id:Tick}`nlook", "click #{id:Lock}`nwait 700`nturn right 300`nturn left 100 up 40`nhold w+mouse 1000`nkey esc`nlook", "down shift`ndone") 8107
  $text = Get-Content -Raw "$Out\mouse-model.txt"; $text.Substring([Math]::Max(0, $text.Length - 5000)) | Write-Host
  Shot "ui-amouse"
  Expect "a drag drops the card" ($text -match "=.dropped 1")
  Expect "a long press is held" ($text -match "=.held 1\.[1-4] button 0")
  Expect "a drag goes through its points" ($text -match "=.points many corner hit")
  Expect "a kept key stays down over several steps, until let go" ($text -match "=.SSn")
  Expect "the model is told what is still down" ($text -match "still kept down: shift")
  Expect "turning moves the view" ($text -match "=.turned (1[5-9]\d|2\d\d) -(3\d|4\d|5\d|6\d)")
  Expect "a key and the mouse button are held together" ($text -match "=.both (0\.9|1(\.[0-3])?) w")
  Expect "kept keys are let go when the task ends" (([Win]::GetAsyncKeyState(0x10) -band 0x8000) -eq 0)
  [Win]::SwapMouseButton($true) | Out-Null
  $t = Run "swapped" "play with this page for me again, thanks" @("look", "drag #{id:Card} #{id:Basket}`nlook", "hold mouse #{id:Press} 600`nlook", "done") 8108
  [Win]::SwapMouseButton($false) | Out-Null
  $text = Get-Content -Raw "$Out\swapped-model.txt"
  Expect "dragging works with swapped mouse buttons" ($text -match "=.dropped 2" -and $text -match "=.held 0\.[5-8] button 0")
}

# Remembering the open windows, closing them, and getting them back.
Remove-Item "$env:LOCALAPPDATA\Wlide\Memory" -Recurse -Force -ErrorAction SilentlyContinue
Set-Content "$Out\party plan.txt" "cake"
Start-Process notepad "`"$Out\party plan.txt`""; Start-Sleep 3
$h = (Get-Process notepad | Select-Object -First 1).MainWindowHandle; [Win]::MoveWindow($h, 180, 140, 620, 420, $true) | Out-Null; Start-Sleep 1
$t = Run "remember" "save my open windows for later, thanks" @("remember windows`nremember ""Sam likes tea""", "done") 8109
Expect "the windows are remembered" ($t -match "SAID Remembered \d+ windows")
Get-ChildItem "$env:LOCALAPPDATA\Wlide\Memory" | ForEach-Object { Write-Host $_.Name; Get-Content -Raw $_.FullName | Write-Host }
$json = Get-Content -Raw "$env:LOCALAPPDATA\Wlide\Memory\1.json"
Expect "with their file, folder and page" ($json -match "party plan\.txt" -and $json -match '"Kind": "Folder"' -and $json -match "mouse\.html")
Stop-Process -Name notepad -Force; (New-Object -ComObject Shell.Application).Windows() | ForEach-Object { $_.Quit() }; Start-Sleep 2
$t = Run "reopen" "open my windows from before, thanks" @("recall 1`nlook", "reopen 1`nlook", "done") 8110
$text = Get-Content -Raw "$Out\reopen-model.txt"; Shot "ui-areopen"
Expect "a task starts with the list of memories" ($text -match "<memories today=" -and $text -match "Sam likes tea")
Expect "a memory can be read" ($text -match "memory \[1\].*party plan")
$note = Get-Process notepad -ErrorAction SilentlyContinue | Select-Object -First 1
Expect "the file is open again" ($note.MainWindowTitle -like "party plan*")
$r = New-Object Win+R; if ($note) { [Win]::GetWindowRect($note.MainWindowHandle, [ref]$r) | Out-Null }; Write-Host "notepad at $($r.L),$($r.T) $($r.Ri - $r.L)x$($r.B - $r.T)"
Expect "where it was" ($r.L -eq 180 -and $r.T -eq 140 -and ($r.Ri - $r.L) -eq 620)
Expect "the folder is open again" (@((New-Object -ComObject Shell.Application).Windows() | Where-Object { $_.Document.Folder.Self.Path -eq "C:\" }).Count -ge 1)
Stop-Process -Name notepad -Force -ErrorAction SilentlyContinue; (New-Object -ComObject Shell.Application).Windows() | ForEach-Object { $_.Quit() }
