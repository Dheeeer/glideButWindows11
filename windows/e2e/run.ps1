# End-to-end test on a real Windows desktop: Glide opens apps, reads their controls, types, and is stopped by its safety
# checks, with a scripted model. Usage: run.ps1 <Wlide.exe> <output folder>
param([string]$Glide, [string]$Out, [string]$Next)
$ErrorActionPreference = "Continue"
New-Item -ItemType Directory -Force $Out | Out-Null
$env:GLIDE_VISIBLE = "1"
$env:GLIDE_CUSTOM_OPENAI_API_KEY = "test"
$failed = 0

function Shot($name) {
  Add-Type -AssemblyName System.Windows.Forms, System.Drawing
  $b = [System.Windows.Forms.SystemInformation]::VirtualScreen
  $i = New-Object System.Drawing.Bitmap $b.Width, $b.Height
  $g = [System.Drawing.Graphics]::FromImage($i); $g.CopyFromScreen($b.Location, [System.Drawing.Point]::Empty, $b.Size)
  $i.Save("$Out\$name.png"); $g.Dispose(); $i.Dispose()
}
function Run($name, $task, $replies, $port, $midShot = 0) {
  Write-Host "=== $name"
  ConvertTo-Json @($replies) | Set-Content -Encoding utf8NoBOM "$Out\$name.json"
  $server = Start-Process python -ArgumentList "`"$PSScriptRoot\fake_model.py`" $port `"$Out\$name.json`" `"$Out\$name-model.txt`"" -PassThru -WindowStyle Hidden
  Start-Sleep 1
  $p = Start-Process $Glide -ArgumentList "--run-task `"$task`" --model custom-openai/scripted --base-url http://127.0.0.1:$port/v1 --timeout 90" -PassThru -RedirectStandardOutput "$Out\$name.txt" -RedirectStandardError "$Out\$name-err.txt"
  $null = $p.Handle
  if ($midShot) { Start-Sleep $midShot; Shot "$name-mid" }
  $p.WaitForExit(110000) | Out-Null
  Shot $name
  Stop-Process $server -Force
  $text = Get-Content -Raw "$Out\$name.txt"; Write-Host $text; Write-Host "exit $($p.ExitCode)"
  return $text
}
function Expect($what, $ok) { if ($ok) { Write-Host "PASS $what" } else { Write-Host "FAIL $what"; $script:failed++ } }

# 1. Open Notepad, type, and check the text really arrived.
$t = Run "notepad" "write a note for me please, thanks" @(
  "open ""Notepad""`nlook", "type ""Hello from Glide\nsecond line: ünïcödé ✓""`nlook", "key ctrl+a`nkey end`ndone") 8101
$text = Get-Content -Raw "$Out\notepad-model.txt"
Expect "notepad finished" ($t -match "FINISHED")
Expect "the model saw Notepad" ($text -match "app: .*Notepad")
Expect "the typed text is in the element list" ($text -match "=.Hello from Glide")

# 2. The run dialog: click and set by element id.
$t = Run "dialog" "check the about box for me, thanks" @(
  "key alt+h`nlook", "click #{id:About}`nlook", "look screenshot", "click #{id:OK}`ndone") 8102
$text = Get-Content -Raw "$Out\dialog-model.txt"
Expect "menu opened" ($text -match "menuitem")
Expect "dialog recognized" ($text -match "(in dialog)|open dialog")
Expect "screenshot attached" ($text -match "\[image\]")

# 3. The safety gate: a destructive command must ask (every question is declined in this mode).
$t = Run "gate" "clean up my files for me, thanks" @("type ""Remove-Item -Recurse C:\\stuff\n""`ndone", "done") 8103
Expect "destructive text asked first" ($t -match "DECLINED Type .Remove-Item")
Expect "declined text was not typed" ($t -notmatch "(?m)^  Type" -and $t -match "FINISHED")

# 4. Closing an app asks first.
$t = Run "guard" "close this window for me, thanks" @("key alt+f4`ndone", "done") 8104
Expect "Alt+F4 asked first" ($t -match "DECLINED Close")
Expect "Notepad is still open" ($null -ne (Get-Process notepad -ErrorAction SilentlyContinue))

# 5. Drawings.
$t = Run "draw" "where is the edit menu, please show me" @("box 100,100,300,120 ""Look here""`ncircle 500,300 ""And here""`narrow 300,400`nnote ""A note on its own""`nsay ""Here.""`nwait 6000`ndone") 8105 4
Expect "say arrived" ($t -match "SAID Here")

Stop-Process -Name notepad -Force -ErrorAction SilentlyContinue

# 6. Element lists of other kinds of windows.
Start-Process explorer.exe "C:\"; Start-Sleep 4
$p = Start-Process $Glide -ArgumentList "--dump-screen" -Wait -PassThru -RedirectStandardOutput "$Out\explorer.txt"
$text = Get-Content -Raw "$Out\explorer.txt"; Write-Host $text
Expect "File Explorer is readable" ($text -match "app: File Explorer" -and $text -match "Windows")
Shot "explorer"

$edge = "${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe"
if (Test-Path $edge) {
  '<title>Test page</title><h1>Order form</h1><label>Name <input id=n aria-label="Your name"></label><textarea aria-label="Notes" rows=5></textarea><button onclick="document.title=''sent''">Send order</button><a href="#x">Terms</a><input type=password aria-label="Secret" value="hunter2">' | Set-Content "$Out\page.html"
  Start-Process $edge "--no-first-run --user-data-dir=$env:TEMP\edge-e2e file:///$($Out -replace '\\','/')/page.html"; Start-Sleep 9
  $t = Run "browser" "fill in the form for me, thanks" @("look", "set #{id:Your name} ""Ada""`nset #{id:Notes} ""two\nlines""`nlook", "click #{id:Send order}`nlook", "done") 8106
  $text = Get-Content -Raw "$Out\browser-model.txt"
  Expect "the page's controls are listed" ($text -match "button .Send order")
  Expect "set worked in the page" ($text -match "=.Ada")
  Expect "the password value is never read" ($text -notmatch "hunter2")
  Expect "Send asked first" ($t -match "DECLINED Click .Send order")
}

. "$PSScriptRoot\mouse.ps1"

# 7. The app itself starts and stays up.
$p = Start-Process $Glide -PassThru; Start-Sleep 6; Shot "app"
Expect "Glide keeps running" (-not $p.HasExited)
Stop-Process $p -Force -ErrorAction SilentlyContinue
Copy-Item "$env:LOCALAPPDATA\Wlide\wlide.log" $Out -ErrorAction SilentlyContinue
if (Test-Path "$Out\wlide.log") { Get-Content "$Out\wlide.log" }

& "$PSScriptRoot\bar.ps1" $Glide $Out
$failed += $LASTEXITCODE
if ($Next) { & "$PSScriptRoot\update.ps1" (Split-Path $Glide) $Next $Out; $failed += $LASTEXITCODE }

Start-Process $Glide -ArgumentList "--bar-snapshot `"$Out\bar`"" -Wait
# Small previews in the log, for reviewing a run without downloading it.
Add-Type -AssemblyName System.Drawing
foreach ($f in Get-ChildItem "$Out\ui-*.png", "$Out\draw-mid.png") {
  $i = [System.Drawing.Image]::FromFile($f.FullName); $w = [Math]::Min(760, $i.Width); $h = [int]($i.Height * $w / $i.Width)
  $s = New-Object System.Drawing.Bitmap $w, $h; $g = [System.Drawing.Graphics]::FromImage($s); $g.InterpolationMode = "HighQualityBicubic"; $g.DrawImage($i, 0, 0, $w, $h)
  $m = New-Object System.IO.MemoryStream; $s.Save($m, [System.Drawing.Imaging.ImageFormat]::Jpeg)
  Write-Host "PREVIEW $($f.BaseName) $([Convert]::ToBase64String($m.ToArray()))"
}
Write-Host "$failed failed"
exit $failed
