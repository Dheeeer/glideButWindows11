# The way a person uses it: Glide runs with its bar, the shortcut opens it, words are typed, a question is approved
# with the keyboard, and Esc Esc stops a task. Usage: bar.ps1 <Wlide.exe> <output folder>
param([string]$Glide, [string]$Out)
$failed = 0
function Expect($what, $ok) { if ($ok) { Write-Host "PASS $what" } else { Write-Host "FAIL $what"; $script:failed++ } }
Add-Type -TypeDefinition @"
using System; using System.Runtime.InteropServices; using System.Threading;
public static class Keys {
  [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
  [DllImport("user32.dll")] public static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint vk);
  public static void Press(params byte[] keys) {
    foreach (var k in keys) keybd_event(k, 0, 0, UIntPtr.Zero); Thread.Sleep(60);
    for (int i = keys.Length - 1; i >= 0; i--) keybd_event(keys[i], 0, 2, UIntPtr.Zero); Thread.Sleep(60);
  }
  public static void Text(string s) { foreach (char c in s) Press((byte)(c == ' ' ? 32 : char.ToUpper(c))); }
}
"@
Add-Type -AssemblyName System.Windows.Forms, System.Drawing
Add-Type "using System; using System.Runtime.InteropServices; using System.Threading; public static class Mouse { [DllImport(""user32.dll"")] static extern bool SetCursorPos(int x, int y); [DllImport(""user32.dll"")] static extern void mouse_event(uint f, int x, int y, uint d, UIntPtr e); public static void Click(int x, int y, bool right = false) { SetCursorPos(x - 3, y); Thread.Sleep(80); SetCursorPos(x, y); Thread.Sleep(150); mouse_event(right ? 8u : 2u, 0, 0, 0, UIntPtr.Zero); Thread.Sleep(60); mouse_event(right ? 16u : 4u, 0, 0, 0, UIntPtr.Zero); } }"
Add-Type "using System.Runtime.InteropServices; public static class HeldKeys { [DllImport(""user32.dll"")] static extern short GetAsyncKeyState(int k); public static bool Down(int k) { return (GetAsyncKeyState(k) & 0x8000) != 0; } }"
function Shot($name) {
  $b = [System.Windows.Forms.SystemInformation]::VirtualScreen; $i = New-Object System.Drawing.Bitmap $b.Width, $b.Height
  $g = [System.Drawing.Graphics]::FromImage($i); $g.CopyFromScreen($b.Location, [System.Drawing.Point]::Empty, $b.Size); $i.Save("$Out\$name.png"); $g.Dispose(); $i.Dispose()
}
function Wait-Log($pattern, $seconds) {
  for ($i = 0; $i -lt $seconds * 5; $i++) { if ((Test-Path "$Out\ui-model.txt") -and (Get-Content -Raw "$Out\ui-model.txt") -match $pattern) { return $true }; Start-Sleep -Milliseconds 200 }
  return $false
}

New-Item -ItemType Directory -Force "$env:LOCALAPPDATA\Wlide" | Out-Null
# Setting a shortcut: this script plays the other app that already has Ctrl+Alt+J.
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
function Find($name) {
  $c = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, $name)
  [System.Windows.Automation.AutomationElement]::RootElement.FindFirst("Descendants", $c)
}
$held = [Keys]::RegisterHotKey([IntPtr]::Zero, 77, 3, 0x4A); Write-Host "holding Ctrl+Alt+J: $held"
$cfg = "$env:LOCALAPPDATA\Wlide\settings.json"
Set-Content $cfg '{"hideFromScreenCapture": false, "appName": "Jarvis"}'
# The user's own name and icon: a green disc.
$i = New-Object System.Drawing.Bitmap 256, 256; $g = [System.Drawing.Graphics]::FromImage($i); $g.FillEllipse([System.Drawing.Brushes]::SeaGreen, 8, 8, 240, 240); $i.Save("$env:LOCALAPPDATA\Wlide\icon.png"); $g.Dispose(); $i.Dispose()
$app = Start-Process $Glide -PassThru; Start-Sleep 7
Shot "ui-0name"
Expect "the name is used in the bar and windows" (($null -ne (Find "Ask Jarvis")) -and ($null -ne (Find "Welcome to Jarvis")))
$box = [System.Windows.Automation.AutomationElement]::RootElement.FindFirst("Descendants", (New-Object System.Windows.Automation.AndCondition(
  (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, "Name")),
  (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $app.Id)),
  (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Edit)))))
$box.SetFocus()
$box.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue("Friday")
(Find "Done").SetFocus(); Start-Sleep 2
Expect "renaming applies right away" (($null -ne (Find "Ask Friday")) -and ($null -ne (Find "Welcome to Friday")))
(Find "Create desktop shortcut").GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke(); Start-Sleep 2; Shot "ui-0renamed"
Expect "the desktop shortcut has the name" (Test-Path "$([Environment]::GetFolderPath('Desktop'))\Friday.lnk")
$name = [System.Windows.Automation.AutomationElement]::RootElement.FindFirst("Descendants", (New-Object System.Windows.Automation.AndCondition(
  (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, "Voice isolation")),
  (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::CheckBox)))))
Expect "a setting carries its explanation" ($name.Current.HelpText -like "Removes background noise*")
(Find "Send after a pause of").SetFocus(); Start-Sleep -Milliseconds 500; $name.SetFocus(); Start-Sleep 1
$r = $name.Current.BoundingRectangle
[System.Windows.Forms.Cursor]::Position = New-Object System.Drawing.Point ([int]($r.X + 60)), ([int]($r.Y + $r.Height / 2)); Start-Sleep -Milliseconds 300
[System.Windows.Forms.Cursor]::Position = New-Object System.Drawing.Point ([int]($r.X + 64)), ([int]($r.Y + $r.Height / 2)); Start-Sleep 2; Shot "ui-0explained"
Expect "hovering over a name explains the setting" ($null -ne (Find $name.Current.HelpText))
[System.Windows.Forms.Cursor]::Position = New-Object System.Drawing.Point 5, 300; Start-Sleep 1
[System.Windows.Forms.SendKeys]::SendWait("{TAB}"); Start-Sleep 2; Shot "ui-0tab"
$button = Find "Change typing shortcut"
Expect "the shortcut button is in Settings" ($null -ne $button)
$button.SetFocus(); Start-Sleep -Milliseconds 500
$button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke(); Start-Sleep -Milliseconds 500
[Keys]::Press(0x11, 0x12, 0x4A); Start-Sleep 1; Shot "ui-0taken"
Expect "a taken shortcut is refused" ($null -ne (Find "Ctrl+Alt+J is used by another app or by Windows. Try another one."))
$button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke(); Start-Sleep -Milliseconds 500
[Keys]::Press(0x11, 0x10, 0x78); Start-Sleep 2; Shot "ui-0set"
Expect "a free shortcut is saved" ((Get-Content -Raw $cfg) -match "Ctrl\+Shift\+F9|Ctrl\\u002BShift\\u002BF9")
Expect "a talking shortcut was picked" ((Get-Content -Raw $cfg) -match '"voiceHotKey":\s*"Ctrl')
$button = Find "Change talking shortcut"
$button.SetFocus(); $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke(); Start-Sleep -Milliseconds 500
[Keys]::Press(0x11, 0x10, 0x78); Start-Sleep 1; Shot "ui-0both"
Expect "both shortcuts can't be the same" ($null -ne (Find "Ctrl+Shift+F9 is already your shortcut for typing. Try another one."))
Expect "Glide holds the new shortcut" (-not [Keys]::RegisterHotKey([IntPtr]::Zero, 78, 6, 0x78))
Stop-Process $app -Force; Start-Sleep 1

Remove-Item "$env:LOCALAPPDATA\Wlide\icon.png"
Copy-Item "$PSScriptRoot\settings.json" "$env:LOCALAPPDATA\Wlide\settings.json"
ConvertTo-Json @(
  "why ""It is empty, so I can type.""`ntype ""typed through the bar""`nlook",
  "confirm ""Add the second part?""`ntype "" and approved ""`nhold x 1200`nlook",
  "confirm ""Add the third part?""`ntype "" by mouse""`nlook",
  "confirm ""Add the fourth part?""`ntype "" by key""`nlook",
  "done",
  "hold y 9000`ntype "" MUST NOT APPEAR""`ndone",
  "done") | Set-Content -Encoding utf8NoBOM "$Out\ui.json"
$server = Start-Process python -ArgumentList "`"$PSScriptRoot\fake_model.py`" 8120 `"$Out\ui.json`" `"$Out\ui-model.txt`"" -PassThru -WindowStyle Hidden
$app = Start-Process $Glide -PassThru; Start-Sleep 6
Start-Process notepad; Start-Sleep 3
Shot "ui-1rest"

[Keys]::Press(0x11, 0x12, 0x4B); Start-Sleep 2; Shot "ui-1voice"    # Ctrl+Alt+K talks; this machine has no microphone
Expect "the talking shortcut starts the microphone" ($null -ne (Find "No microphone found. Plug one in, or check Settings > Privacy & security > Microphone."))

[Keys]::Press(0x11, 0x12, 0x47); Start-Sleep 1          # Ctrl+Alt+G, a shortcut of our own
[Keys]::Text("write something for me now"); Start-Sleep -Milliseconds 400; Shot "ui-2typed"
[Keys]::Press(0x0D)
Expect "the instruction reached the model" (Wait-Log "<user>write something for me now</user>" 15)
Expect "Glide looked at Notepad, not at itself" ((Get-Content -Raw "$Out\ui-model.txt") -match "app: Notepad")
Expect "typing went to Notepad" (Wait-Log "=""?.?typed through the bar" 15)
Start-Sleep 2; Shot "ui-3question"
Expect "nothing ran before the approval" ((Get-Content -Raw "$Out\ui-model.txt") -notmatch "request 3")
[Keys]::Press(0x11, 0x12, 0x47); Start-Sleep 1; [Keys]::Press(0x0D)   # focus the bar, Enter approves
Expect "the approved step ran" (Wait-Log "typed through the bar and approved" 15)
Expect "a held key repeats, like on a keyboard" (Wait-Log "and approved x{8,}" 15)
Start-Sleep 2; $yes = Find "Continue"; $r = $yes.Current.BoundingRectangle
[Mouse]::Click([int]($r.X + $r.Width / 2), [int]($r.Y + $r.Height / 2)); Start-Sleep -Milliseconds 1200; Shot "ui-3countdown"
Expect "a click counts down first" ((Get-Content -Raw "$Out\ui-model.txt") -notmatch "x{8,} by mouse")
Expect "after the countdown it goes on" (Wait-Log "x{8,} by mouse" 10)
Start-Sleep 2; Shot "ui-3keys"
[Keys]::Press(0x11, 0x12, 0x59)
Expect "the key for yes approves without a countdown" (Wait-Log "by mouse by key" 3)
Start-Sleep 1; Expect "the key belongs to other apps again" ([Keys]::RegisterHotKey([IntPtr]::Zero, 79, 3, 0x59))
Start-Sleep 1; Shot "ui-4done"
Expect "the held key was released" (-not [HeldKeys]::Down(0x58))

[Keys]::Press(0x11, 0x12, 0x47); Start-Sleep 1
[Keys]::Text("now wait a while for me"); [Keys]::Press(0x0D)
Expect "second task started" (Wait-Log "request 6" 15)
Start-Sleep 2; Expect "the key is held" ([HeldKeys]::Down(0x59))
 [Keys]::Press(0x1B); Start-Sleep -Milliseconds 200; [Keys]::Press(0x1B); Start-Sleep 1; Shot "ui-5stopped"
Expect "stopping lets go of the key" (-not [HeldKeys]::Down(0x59))
Start-Sleep 9
$dump = Start-Process $Glide -ArgumentList "--dump-screen" -Wait -PassThru -RedirectStandardOutput "$Out\ui-final.txt"
$final = Get-Content -Raw "$Out\ui-final.txt"; Write-Host $final
Expect "Esc Esc stopped the task" ($final -notmatch "MUST NOT APPEAR" -and $final -match "and approved")
Expect "Glide is still running" (-not $app.HasExited)

# Hiding a company in the AI menu, and getting it back.
function Click-On($name) { $e = Find $name; if (-not $e) { Write-Host "not found: $name"; return }; $r = $e.Current.BoundingRectangle; [Mouse]::Click([int]($r.X + $r.Width / 2), [int]($r.Y + $r.Height / 2)); Start-Sleep 1 }
[Keys]::Press(0x11, 0x12, 0x47); Start-Sleep 1
Click-On "Choose the AI model"; Shot "ui-9menu"
Click-On "Hide Claude Code"; Shot "ui-9hidden"
Expect "a hidden company is gone from the menu, which stays open" (($null -eq (Find "Hide Claude Code")) -and ($null -ne (Find "Hidden companies")))
Expect "hiding is remembered" ((Get-Content -Raw $cfg) -match '(?s)"hiddenProviders":\s*\[\s*"claude"')
Click-On "Hidden companies"; Shot "ui-9shown"
Click-On "Show Claude Code"
Expect "a hidden company comes back" (($null -ne (Find "Hide Claude Code")) -and (Get-Content -Raw $cfg) -match '(?s)"hiddenProviders":\s*\[\s*\]')
[Keys]::Press(0x1B)
Stop-Process $app, $server -Force -ErrorAction SilentlyContinue
Stop-Process -Name notepad -Force -ErrorAction SilentlyContinue
Get-Content "$env:LOCALAPPDATA\Wlide\wlide.log" -ErrorAction SilentlyContinue
Expect "no errors in the log" (-not (Select-String -Path "$env:LOCALAPPDATA\Wlide\wlide.log" -Pattern "Unhandled|Unexplained" -Quiet))

# The thought process of those tasks, saved and shown.
$files = Get-ChildItem "$env:LOCALAPPDATA\Wlide\Thoughts\*.json"
$all = ($files | Sort-Object Name | ForEach-Object { Get-Content -Raw $_ }) -join "`n"; Write-Host $all
Expect "both tasks were recorded" ($files.Count -eq 2 -and $all -match "write something for me now" -and $all -match "now wait a while")
Expect "actions, reasons and answers are recorded" ($all -match '"Action".*typed through the bar' -and $all -match "It is empty, so I can type" -and $all -match '"Approved"')
Expect "a stopped task says so" ($all -match '"Outcome":"Stopped"')
$p = Start-Process $Glide -ArgumentList "--thoughts-snapshot `"$Out\thoughts`"" -PassThru; Start-Sleep 7; Shot "ui-6thoughts"
Expect "the thought process window lists tasks and space" (($null -ne (Find "Where do I turn on dark mode?")) -and ($null -ne (Find "Space used")))
$p.WaitForExit(20000) | Out-Null

# Speech at full volume, then faint and with noise, as from a microphone far away.
foreach ($c in @(@("normal", ""), @("faint", "--volume 0.01"), @("faint in noise", "--volume 0.02 --hiss 15"), @("no isolation", "--volume 0.01 --no-isolation"))) {
  $p = Start-Process $Glide -ArgumentList "--transcribe `"$Out\jfk.wav`" $($c[1])" -PassThru -RedirectStandardOutput "$Out\voice.txt"; $null = $p.Handle; $p.WaitForExit(240000) | Out-Null
  $text = Get-Content -Raw "$Out\voice.txt"; Write-Host "$($c[0]): $text"
  Expect "speech becomes text: $($c[0])" (($text -replace "[^a-zA-Z ]", "" -replace "\s+", " ") -match "what your country can do for you" -and $text -notmatch "no noise removal")
}
$p = Start-Process $Glide -ArgumentList "--transcribe `"$Out\jfk.wav`" --volume 0 --hiss 60" -PassThru -RedirectStandardOutput "$Out\voice.txt"; $null = $p.Handle; $p.WaitForExit(240000) | Out-Null
$text = Get-Content -Raw "$Out\voice.txt"; Write-Host "noise only: $text"
Expect "noise alone gives no text" ($text.Trim() -eq "TEXT")

function Say-File($text, $file) { powershell.exe -NoProfile -Command "Add-Type -AssemblyName System.Speech; `$v = New-Object System.Speech.Synthesis.SpeechSynthesizer; `$f = New-Object System.Speech.AudioFormat.SpeechAudioFormatInfo 16000, 'Sixteen', 'Mono'; `$v.SetOutputToWaveFile('$file', `$f); `$v.Speak('$text'); `$v.Dispose()" }
function Heard($file, $more, $wake = $true) {
  $p = Start-Process $Glide -ArgumentList "--transcribe `"$file`" $(if ($wake) { "--wake" }) $more" -PassThru -RedirectStandardOutput "$Out\voice.txt"; $null = $p.Handle; $p.WaitForExit(240000) | Out-Null
  (Get-Content -Raw "$Out\voice.txt").Trim()
}

# Names of apps, said aloud.
$names = "Discord,Minecraft,Minecraft Launcher,Spotify,Roblox,Steam,Notepad,Google Chrome,OBS Studio,File Explorer,Settings,Calculator,Paint,Valorant,Fortnite,Visual Studio Code,Modrinth,Blockbench,Krita,Vencord,Overwolf"
$k = 0
foreach ($c in @(@("Open discord", "Discord"), @("Open minecraft", "Minecraft"), @("Switch to spotify", "Spotify"), @("Close roblox please", "Roblox"), @("Open valorant", "Valorant"), @("Launch fortnite", "Fortnite"), @("Open modrinth", "Modrinth"), @("Open blockbench", "Blockbench"), @("Close krita", "Krita"), @("Open vencord", "Vencord"), @("Launch overwolf", "Overwolf"), @("Open the file on my desktop", "file on my desktop"), @("Write a letter to my friend", "letter to my friend"))) {
  $f = "$Out\name$((++$k)).wav"; Say-File $c[0] $f
  $text = Heard $f "--names `"$names`"" $false; $bare = Heard $f "" $false; Write-Host "HEARD '$($c[0])' $text (without the names: $bare)"
  Expect "hears: $($c[0])" ($text -match "=> .*$($c[1])")
}

# Wake phrases, said by Windows' own voices.
$n = 0
foreach ($c in @(@("Hey wuh lide", "WAKES <>"), @("Hey woo lide", "WAKES <>"), @("Okay glide", "WAKES <>"), @("Hey wuh lide, open the calculator", "WAKES <open the calculator"), @("Okay wuh lide, what time is it", "WAKES <what time is it"),
                 @("Hey, what are you doing today?", ""), @("Okay, let us go to the store now", ""), @("Hey wait, I like that one", ""), @("Hey, why not", ""), @("Okay, why did he do that", ""), @("Hey, will you be there", ""), @("Okay, well I''d say yes to that", ""), @("Hey, white is a nice color", ""), @("Okay, wild idea", ""))) {
  $f = "$Out\say$((++$n)).wav"; Say-File $c[0] $f
  $text = Heard $f ""; Write-Host "SAID '$($c[0])' $text"
  if ($c[1]) { Expect "wakes: $($c[0])" ($text -match [regex]::Escape($c[1])) } else { Expect "doesn't wake: $($c[0])" ($text -match "TEXT \w" -and $text -notmatch "WAKES") }
}
$text = Heard "$Out\jfk.wav" ""; Write-Host "speech: $text"; Expect "other speech doesn't wake it" ($text -notmatch "WAKES")
$text = Heard "$Out\jfk.wav" "--volume 0 --hiss 60"; Write-Host "noise: $text"; Expect "noise doesn't wake it" ($text -notmatch "WAKES")

# The memory window, and the question before old memories go.
Get-Process Wlide -ErrorAction SilentlyContinue | Stop-Process -Force; Start-Sleep 1
$mem = "$env:LOCALAPPDATA\Wlide\Memory"; Remove-Item "$mem\*" -Force -ErrorAction SilentlyContinue; New-Item -ItemType Directory -Force $mem | Out-Null
1..3 | ForEach-Object { @{ Number = $_; Created = (Get-Date).AddDays($_ - 9).ToString("o"); Title = "Old note $_"; Text = "Old note $_" } | ConvertTo-Json | Set-Content -Encoding utf8NoBOM "$mem\$_.json" }
(Get-Content -Raw "$PSScriptRoot\settings.json") -replace '^\{', '{"savedMemories": 2, ' | Set-Content $cfg
$app = Start-Process $Glide -PassThru; Start-Sleep 5
[Keys]::Press(0x11, 0x12, 0x47); Start-Sleep 1
[Keys]::Text("remember my open windows"); [Keys]::Press(0x0D); Start-Sleep 5; Shot "ui-bforget"
Expect "old memories are only deleted after asking" (($null -ne (Find "Delete these 2 old memories?")) -and (Test-Path "$mem\1.json"))
Click-On "Pin Old note 1"; Click-On "Delete"
Expect "a pinned one stays, the other goes" ((Test-Path "$mem\1.json") -and -not (Test-Path "$mem\2.json") -and (Test-Path "$mem\3.json") -and (Test-Path "$mem\4.json"))
Expect "the pin is saved" ((Get-Content -Raw "$mem\1.json") -match '"Pinned": true')
[Keys]::Press(0x11, 0x12, 0x47); Start-Sleep 1; Click-On "Open memory"; Start-Sleep 1; Shot "ui-bmemory"
Expect "the memory window shows the space used" ($null -ne (Find "Space used"))
Stop-Process $app -Force
Expect "no errors after the memory test" (-not (Select-String -Path "$env:LOCALAPPDATA\Wlide\wlide.log" -Pattern "Unhandled|Unexplained" -Quiet))
exit $failed
