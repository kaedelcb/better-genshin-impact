# Optional Windows UIAutomation smoke. Runs only on the isolated preview's own build and data root.
[CmdletBinding()]
param([Parameter(Mandatory)][string] $Artifacts, [ValidateRange(1024,65535)][int] $Port = 8969)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$output = [IO.Path]::GetFullPath($Artifacts)
if ((Split-Path $output -Leaf) -ne 'artifacts' -or
    (Split-Path (Split-Path $output -Parent) -Parent) -ne (Join-Path $root 'Build/validation-runs')) { throw 'Expected an isolated preview artifacts directory.' }
$exe = @(Get-ChildItem -LiteralPath (Join-Path $output 'bin/MultiplayerHoeingAssistant') -Filter 'MultiplayerHoeingAssistant.exe' -File -Recurse)
if ($exe.Count -ne 1) { throw 'No unique isolated assistant EXE.' }
$origin = "http://127.0.0.1:$Port"
if (-not (Invoke-RestMethod -Uri "$origin/api/team/available" -TimeoutSec 5).enabled) { throw 'The isolated loopback team preview is not ready.' }
$env:NEXUS_TEAM_DEV_ORIGIN = $origin
$env:NEXUS_TEAM_PUBLIC_ORIGIN = ''
$env:TEMP = Join-Path $output 'tmp'
$env:TMP = $env:TEMP
$automation = [Windows.Automation.AutomationElement]
$scope = [Windows.Automation.TreeScope]::Descendants
function Wait-Element([Diagnostics.Process] $Process, [string] $Name, [bool] $Button, [int] $Seconds = 30) {
    $nameProperty = [Windows.Automation.PropertyCondition]::new($automation::NameProperty, $Name)
    $condition = $nameProperty
    if ($Button) {
        $buttonProperty = [Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [Windows.Automation.ControlType]::Button)
        $condition = [Windows.Automation.AndCondition]::new($nameProperty, $buttonProperty)
    }
    $deadline = [DateTime]::UtcNow.AddSeconds($Seconds)
    do {
        if ($Process.HasExited) { throw "Isolated assistant exited before '$Name'." }
        $Process.Refresh()
        if ($Process.MainWindowHandle -ne [IntPtr]::Zero) {
            try {
                $window = $automation::FromHandle($Process.MainWindowHandle)
                $result = $window.FindFirst($scope, $condition)
                if ($result -and -not $result.Current.IsOffscreen) { return $result }
            } catch [Windows.Automation.ElementNotAvailableException] { }
        }
        Start-Sleep -Milliseconds 250
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Could not observe '$Name' in the isolated assistant window."
}
function Invoke-Button($Element) { $Element.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke() }
foreach ($observer in @($false, $true)) {
    $mode = if ($observer) { 'monitor-disconnected' } else { 'local-executor' }
    $data = Join-Path $output ("team-preview/assistant-smoke-$mode")
    if (Test-Path -LiteralPath $data) { throw "Refusing to overwrite $data" }
    [IO.Directory]::CreateDirectory($data) | Out-Null
    # Synthetic first-run settings only; no existing User, credentials or real network targets.
    @{ disclaimerAccepted = $true; autoLaunchOnBoot = $false; standaloneMode = $true; observerMode = $observer; serverUrl = '' } |
        ConvertTo-Json | Set-Content -LiteralPath (Join-Path $data 'assistant-config.json') -Encoding UTF8
    $env:NEXUSBGI_DATA_ROOT = $data
    $process = Start-Process -FilePath $exe[0].FullName -WorkingDirectory $exe[0].DirectoryName -ArgumentList '--no-auto-launch' -PassThru
    try {
        Invoke-Button (Wait-Element $process '组队广场' $true)
        $null = Wait-Element $process '在浏览器打开' $true
        $null = Wait-Element $process '联机教程' $false
        Invoke-Button (Wait-Element $process '返回上一页' $true)
        $null = Wait-Element $process '组队广场' $true
        Write-Output "WPF team smoke PASS ($mode): opened embedded guide navigation and returned to home."
    } finally {
        if (-not $process.HasExited) {
            $null = $process.CloseMainWindow()
            if (-not $process.WaitForExit(3000)) { Stop-Process -Id $process.Id -ErrorAction Stop; $process.WaitForExit() }
        }
        $process.Dispose()
    }
}
