# Updating for real: an installed copy finds a newer version on a pretend GitHub, replaces itself and restarts.
# Usage: update.ps1 <folder of this version> <folder of a newer version> <output folder>
param([string]$Now, [string]$Next, [string]$Out)
$failed = 0
function Expect($what, $ok) { if ($ok) { Write-Host "PASS $what" } else { Write-Host "FAIL $what"; $script:failed++ } }
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Windows.Forms, System.Drawing
function Find($name) { [System.Windows.Automation.AutomationElement]::RootElement.FindFirst("Descendants", (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, $name))) }
function Wait-For($name, $seconds) { for ($i = 0; $i -lt $seconds; $i++) { if ($e = Find $name) { return $e }; Start-Sleep 1 } }
function Press($e) { $e.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() }
function Shot($name) {
  $b = [System.Windows.Forms.SystemInformation]::VirtualScreen; $i = New-Object System.Drawing.Bitmap $b.Width, $b.Height
  $g = [System.Drawing.Graphics]::FromImage($i); $g.CopyFromScreen($b.Location, [System.Drawing.Point]::Empty, $b.Size); $i.Save("$Out\$name.png"); $g.Dispose(); $i.Dispose()
}
function VersionOf($exe) { $p = Start-Process $exe -ArgumentList "--version" -PassThru -Wait -RedirectStandardOutput "$Out\version.txt"; (Get-Content -Raw "$Out\version.txt").Trim() }

Get-Process Wlide -ErrorAction SilentlyContinue | Stop-Process -Force
$app = "$env:TEMP\Wlide app"; Remove-Item $app -Recurse -Force -ErrorAction SilentlyContinue
Copy-Item $Now $app -Recurse; Set-Content "$app\my own file.txt" "keep me"
Copy-Item "$PSScriptRoot\settings.json" "$env:LOCALAPPDATA\Wlide\settings.json"
$site = "$Out\site"; New-Item -ItemType Directory -Force $site | Out-Null
$old = VersionOf "$app\Wlide.exe"; $new = VersionOf "$Next\Wlide.exe"; Write-Host "$old -> $new"

function Publish($folder, $version, $hash) {
  Remove-Item "$site\*" -Force -ErrorAction SilentlyContinue
  Compress-Archive "$folder\*" "$site\Wlide-windows-x64.zip" -CompressionLevel Fastest
  if (-not $hash) { $hash = (Get-FileHash "$site\Wlide-windows-x64.zip" -Algorithm SHA256).Hash.ToLower() }
  @{ tag_name = "v$version"; body = "- **Something new:** it is better.`n- Another thing"; assets = @(@{ name = "Wlide-windows-x64.zip"; size = (Get-Item "$site\Wlide-windows-x64.zip").Length; digest = "sha256:$hash"; browser_download_url = "http://127.0.0.1:8130/Wlide-windows-x64.zip" }) } | ConvertTo-Json -Depth 5 | Set-Content "$site\latest.json"
}
$server = Start-Process python -ArgumentList "-m http.server 8130 --bind 127.0.0.1 --directory `"$site`"" -PassThru -WindowStyle Hidden
function Start-App { Start-Process "$app\Wlide.exe" -ArgumentList "--update-source http://127.0.0.1:8130/latest.json" -PassThru }

# A damaged download changes nothing. Then skipping keeps it quiet.
Publish $Next $new ("0" * 64)
$p = Start-App
$button = Wait-For "Update and restart" 25; Shot "ui-7update"
Expect "the new version is offered" ($null -ne $button)
Press $button
Expect "a damaged download is refused" ($null -ne (Wait-For "The download was damaged, so nothing was changed. Try again." 60))
Press (Find "Skip this version"); Start-Sleep 2
Stop-Process $p -Force; Start-Sleep 1
$p = Start-App; Start-Sleep 9
Expect "a skipped version isn't offered again" ($null -eq (Find "Update and restart"))

# The menu next to the clock checks too, and offers even a skipped version.
Add-Type "using System; using System.Runtime.InteropServices; using System.Threading; public static class Mouse2 { [DllImport(""user32.dll"")] static extern bool SetCursorPos(int x, int y); [DllImport(""user32.dll"")] static extern void mouse_event(uint f, int x, int y, uint d, UIntPtr e); public static void Click(int x, int y, bool right) { SetCursorPos(x - 3, y); Thread.Sleep(80); SetCursorPos(x, y); Thread.Sleep(150); mouse_event(right ? 8u : 2u, 0, 0, 0, UIntPtr.Zero); Thread.Sleep(60); mouse_event(right ? 16u : 4u, 0, 0, 0, UIntPtr.Zero); } }"
function Click-On($e, $right = $false) { $r = $e.Current.BoundingRectangle; [Mouse2]::Click([int]($r.X + $r.Width / 2), [int]($r.Y + $r.Height / 2), $right); Start-Sleep 1 }
function Tray-Menu {
  $all = [System.Windows.Automation.AutomationElement]::RootElement.FindAll("Descendants", [System.Windows.Automation.Condition]::TrueCondition)
  $more = $all | Where-Object { $_.Current.Name -like "Show Hidden Icons*" } | Select-Object -First 1
  if ($more) { Click-On $more }
  $all = [System.Windows.Automation.AutomationElement]::RootElement.FindAll("Descendants", [System.Windows.Automation.Condition]::TrueCondition)
  $icon = $all | Where-Object { $_.Current.Name -match "^Wlide(, waiting.*)?$" -and $_.Current.ClassName -match "SystemTray|NotifyItem|ToolbarButton" } | Select-Object -First 1
  if (-not $icon) { Write-Host "tray icon not found"; $all | Where-Object { $_.Current.Name -like "*Wlide*" } | ForEach-Object { Write-Host "$($_.Current.Name) | $($_.Current.ClassName)" }; return }
  Click-On $icon $true
}
Tray-Menu; Shot "ui-7tray"
$item = Find "Check for updates"; Expect "the menu next to the clock can check for updates" ($null -ne $item)
if ($item) { Click-On $item }
Expect "it offers the skipped version again" ($null -ne (Wait-For "Update and restart" 15))
Press (Find "Remind me later"); Start-Sleep 1
Set-Content "$site\latest.json" (@{ tag_name = "v$old"; body = ""; assets = @() } | ConvertTo-Json)
Tray-Menu; if ($item = Find "Check for updates") { Click-On $item }
Expect "with no newer version it says so" ($null -ne (Wait-For "You have the newest version." 6)); Shot "ui-7newest"
Stop-Process $p -Force; Start-Sleep 1

# A program that isn't what it claims is never installed.
Copy-Item "$PSScriptRoot\settings.json" "$env:LOCALAPPDATA\Wlide\settings.json"
$fake = "$Out\fake"; New-Item -ItemType Directory -Force $fake | Out-Null; Copy-Item "$env:SystemRoot\System32\whoami.exe" "$fake\Wlide.exe"
Publish $fake "9.9.8" $null
$p = Start-App; Press (Wait-For "Update and restart" 25)
Expect "a program that doesn't start is refused" ($null -ne (Wait-For "The new version doesn't start on this PC, so nothing was changed." 60))
Press (Find "Remind me later"); Stop-Process $p -Force; Start-Sleep 1
Expect "the old version is still there" ((VersionOf "$app\Wlide.exe") -eq $old)

# The real thing.
Publish $Next $new $null
$p = Start-App; Press (Wait-For "Update and restart" 25)
for ($i = 0; $i -lt 90 -and -not $p.HasExited; $i++) { Start-Sleep 1 }
Start-Sleep 5; Shot "ui-8updated"
Expect "the old version closed" $p.HasExited
$running = Get-Process Wlide -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq "$app\Wlide.exe" }
Expect "the new version runs" ($null -ne $running -and $running.MainModule.FileVersionInfo.FileVersion -like "$new*")
Expect "the user's own files stay" (Test-Path "$app\my own file.txt")
Expect "voice came along" (Test-Path "$app\whisper\whisper-server.exe")
Start-Sleep 28
Expect "leftovers are removed" (-not (Test-Path "$app\.previous"))
$running | Stop-Process -Force
Stop-Process $server -Force
Get-Content "$env:LOCALAPPDATA\Wlide\wlide.log" | Select-String "update"
exit $failed
