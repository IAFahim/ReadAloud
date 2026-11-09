# ReadAloud doctor - prints everything needed to debug a problem with ReadAloud.
# Run it from PowerShell:  powershell -ExecutionPolicy Bypass -File C:\Users\Nibir\ReadAloud\doctor.ps1

$log = Join-Path $env:TEMP 'readaloud.log'
$settings = Join-Path $HOME '.config\readaloud\settings.json'

Write-Host '=== ReadAloud process ===' -ForegroundColor Cyan
Get-Process -Name 'ReadAloud' -ErrorAction SilentlyContinue |
    Select-Object Id, StartTime, CPU, Responding | Format-Table -AutoSize

Write-Host '=== Settings ===' -ForegroundColor Cyan
if (Test-Path $settings) { Get-Content $settings } else { Write-Host "missing: $settings" }

Write-Host '=== Log (last 60 lines) ===' -ForegroundColor Cyan
if (Test-Path $log) { Get-Content $log -Tail 60 } else { Write-Host "no log yet: $log" }

Write-Host '=== Voice ===' -ForegroundColor Cyan
$piper = Join-Path $HOME 'ReadAloud\piper\piper\piper.exe'
$voices = Join-Path $HOME 'ReadAloud\piper\voices'
Write-Host ("piper: " + (Test-Path $piper))
if (Test-Path $voices) { Get-ChildItem $voices -Filter *.onnx | Select-Object Name, Length | Format-Table -AutoSize }
Add-Type -AssemblyName System.Speech
try {
    $s = New-Object System.Speech.Synthesis.SpeechSynthesizer
    $names = @($s.GetInstalledVoices() | ForEach-Object { $_.VoiceInfo.Name })
    if ($names.Count -eq 0) { Write-Host 'SAPI voices: none (Piper is used instead)' }
    else { Write-Host ('SAPI voices: ' + ($names -join ', ')) }
} catch {
    Write-Host 'SAPI voices: none (Piper is used instead)'
}

Write-Host '=== Voice test ===' -ForegroundColor Cyan
& (Join-Path $HOME 'ReadAloud\windows\publish\ReadAloud.exe') --say 'Read aloud is alive.'
Write-Host '(if you heard nothing, the voice did not play)'
