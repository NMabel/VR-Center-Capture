param(
  [switch]$LaunchIfNeeded,
  [string]$AcRoot = 'X:\SteamLibrary\steamapps\common\assettocorsa',
  [string]$ContentManagerPath = 'X:\Content Manager\Content Manager.exe',
  [string]$OutputDirectory = (Join-Path (Split-Path $PSScriptRoot -Parent) 'debug\ac-vr-runs'),
  [int]$LaunchTimeoutSeconds = 180
)

$ErrorActionPreference = 'Stop'
$documents = Join-Path $env:USERPROFILE 'Documents\Assetto Corsa'
$cfg = Join-Path $documents 'cfg'
$extensionCfg = Join-Path $cfg 'extension'
$moduleCfg = Join-Path $AcRoot 'extension\config'
$cspLogPath = Join-Path $documents 'logs\custom_shaders_patch.log'
$acLogPath = Join-Path $documents 'logs\log.txt'
$launchResult = 'not-requested'

function Read-IniFile([string]$Path) {
  $result = @{}
  if (-not (Test-Path -LiteralPath $Path)) { return $result }
  $section = ''
  foreach ($line in Get-Content -LiteralPath $Path) {
    $trimmed = $line.Trim()
    if (-not $trimmed -or $trimmed.StartsWith(';') -or $trimmed.StartsWith('#')) { continue }
    if ($trimmed -match '^\[(.+?)\]$') {
      $section = $Matches[1].ToUpperInvariant()
      if (-not $result.ContainsKey($section)) { $result[$section] = @{} }
      continue
    }
    $split = $trimmed.IndexOf('=')
    if ($split -lt 1) { continue }
    $key = $trimmed.Substring(0, $split).Trim().ToUpperInvariant()
    $value = $trimmed.Substring($split + 1).Split(';')[0].Trim().Trim('"').Trim("'")
    if (-not $result.ContainsKey($section)) { $result[$section] = @{} }
    $result[$section][$key] = $value
  }
  return $result
}

function Get-IniValue($Ini, [string]$Section, [string]$Key, $Fallback = $null) {
  $sectionKey = $Section.ToUpperInvariant()
  $itemKey = $Key.ToUpperInvariant()
  if ($Ini.ContainsKey($sectionKey) -and $Ini[$sectionKey].ContainsKey($itemKey)) {
    return $Ini[$sectionKey][$itemKey]
  }
  return $Fallback
}

function Get-EffectiveValue($Defaults, $Overrides, [string]$Section, [string]$Key) {
  $override = Get-IniValue $Overrides $Section $Key
  if ($null -ne $override) { return $override }
  return Get-IniValue $Defaults $Section $Key
}

function Get-ProcessSnapshot {
  $names = @('acs.exe', 'AssettoCorsa.exe', 'Content Manager.exe', 'steam.exe',
    'vrserver.exe', 'vrmonitor.exe', 'vrcompositor.exe')
  $found = @(Get-CimInstance Win32_Process | Where-Object { $names -contains $_.Name })
  return @($found | ForEach-Object {
    $startTime = $null
    $cpuSeconds = $null
    $workingSetMB = $null
    try {
      $p = Get-Process -Id $_.ProcessId -ErrorAction Stop
      $startTime = $p.StartTime.ToUniversalTime().ToString('o')
      $cpuSeconds = [Math]::Round($p.CPU, 2)
      $workingSetMB = [Math]::Round($p.WorkingSet64 / 1MB, 1)
    } catch {}
    [pscustomobject]@{
      name = $_.Name
      pid = $_.ProcessId
      executable = $_.ExecutablePath
      startedUtc = $startTime
      cpuSeconds = $cpuSeconds
      workingSetMB = $workingSetMB
    }
  })
}

function Start-ConfiguredRaceIfNeeded {
  $existing = Get-CimInstance Win32_Process -Filter "name='acs.exe'"
  if ($existing) {
    return "already-running pid=$($existing.ProcessId)"
  }
  if (-not $LaunchIfNeeded) { return 'not-running; launch flag not supplied' }

  $race = Read-IniFile (Join-Path $cfg 'race.ini')
  $car = Get-IniValue $race 'RACE' 'MODEL'
  $track = Get-IniValue $race 'RACE' 'TRACK'
  if (-not $car -or -not $track) {
    throw 'Refusing automatic launch: race.ini does not contain both a selected car and track.'
  }
  if (-not (Test-Path -LiteralPath $ContentManagerPath)) {
    throw "Content Manager was not found at $ContentManagerPath"
  }

  $cm = Get-CimInstance Win32_Process -Filter "name='Content Manager.exe'"
  if (-not $cm) {
    Start-Process -FilePath $ContentManagerPath -WorkingDirectory (Split-Path $ContentManagerPath)
  }

  Add-Type -AssemblyName UIAutomationClient
  Add-Type -AssemblyName UIAutomationTypes
  $deadline = (Get-Date).AddSeconds($LaunchTimeoutSeconds)
  while ((Get-Date) -lt $deadline) {
    $existing = Get-CimInstance Win32_Process -Filter "name='acs.exe'"
    if ($existing) { return "started pid=$($existing.ProcessId)" }

    $cmProcess = Get-Process -Name 'Content Manager' -ErrorAction SilentlyContinue |
      Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
    if ($cmProcess) {
      $root = [System.Windows.Automation.AutomationElement]::FromHandle($cmProcess.MainWindowHandle)
      $all = $root.FindAll(
        [System.Windows.Automation.TreeScope]::Descendants,
        [System.Windows.Automation.Condition]::TrueCondition)
      $goText = $null
      for ($i = 0; $i -lt $all.Count; $i++) {
        if ($all.Item($i).Current.Name -eq 'Go!') {
          $goText = $all.Item($i)
          break
        }
      }
      if ($goText) {
        $button = [System.Windows.Automation.TreeWalker]::ControlViewWalker.GetParent($goText)
        $invoke = $null
        if ($button -and $button.TryGetCurrentPattern(
          [System.Windows.Automation.InvokePattern]::Pattern, [ref]$invoke)) {
          $invoke.Invoke()
          $launchResult = "invoked Content Manager Go! for configured car=$car track=$track"
          while ((Get-Date) -lt $deadline) {
            $existing = Get-CimInstance Win32_Process -Filter "name='acs.exe'"
            if ($existing) { return "$launchResult; started pid=$($existing.ProcessId)" }
            Start-Sleep -Seconds 1
          }
          throw "Content Manager Go! was invoked, but acs.exe did not start within $LaunchTimeoutSeconds seconds."
        }
      }
    }
    Start-Sleep -Seconds 1
  }
  throw "Could not find an invokable Content Manager Go! control within $LaunchTimeoutSeconds seconds."
}

$launchResult = Start-ConfiguredRaceIfNeeded

$video = Read-IniFile (Join-Path $cfg 'video.ini')
$exposure = Read-IniFile (Join-Path $cfg 'exposure.ini')
$ffPost = Read-IniFile (Join-Path $cfg 'ff_post_process.ini')
$race = Read-IniFile (Join-Path $cfg 'race.ini')
$vrDefaults = Read-IniFile (Join-Path $moduleCfg 'vr_tweaks.ini')
$vrOverrides = Read-IniFile (Join-Path $extensionCfg 'vr_tweaks.ini')
$weatherDefaults = Read-IniFile (Join-Path $moduleCfg 'weather_fx.ini')
$weatherOverrides = Read-IniFile (Join-Path $extensionCfg 'weather_fx.ini')
$graphicsDefaults = Read-IniFile (Join-Path $moduleCfg 'graphics_adjustments.ini')

$configPaths = @(
  (Join-Path $cfg 'video.ini'),
  (Join-Path $cfg 'exposure.ini'),
  (Join-Path $cfg 'ff_post_process.ini'),
  (Join-Path $cfg 'race.ini'),
  (Join-Path $extensionCfg 'vr_tweaks.ini'),
  (Join-Path $extensionCfg 'weather_fx.ini'),
  (Join-Path $moduleCfg 'vr_tweaks.ini'),
  (Join-Path $moduleCfg 'weather_fx.ini'),
  (Join-Path $moduleCfg 'graphics_adjustments.ini')
)
$configFiles = @($configPaths | Where-Object { Test-Path -LiteralPath $_ } | ForEach-Object {
  $file = Get-Item -LiteralPath $_
  [pscustomobject]@{
    path = $file.FullName
    lastWriteUtc = $file.LastWriteTimeUtc.ToString('o')
    sha256 = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
  }
})

$logEvents = @()
if (Test-Path -LiteralPath $cspLogPath) {
  $logEvents = @(Get-Content -LiteralPath $cspLogPath -Tail 2500 |
    Where-Object {
      $_ -match '\[VMT_DIAG\]|LOADING PP SET|Weather FX: reload settings|Weather FX style|VMT Center Shot Test|YebisPP|VRS helper'
    } | Select-Object -Last 100)
}

$report = [ordered]@{
  collectedUtc = [DateTime]::UtcNow.ToString('o')
  launchResult = $launchResult
  paths = [ordered]@{
    assettoCorsaRoot = $AcRoot
    userConfig = $cfg
    cspLog = $cspLogPath
    acLog = $acLogPath
  }
  processes = Get-ProcessSnapshot
  acVideo = [ordered]@{
    mode = Get-IniValue $video 'CAMERA' 'MODE'
    width = Get-IniValue $video 'VIDEO' 'WIDTH'
    height = Get-IniValue $video 'VIDEO' 'HEIGHT'
    postProcessingEnabled = Get-IniValue $video 'POST_PROCESS' 'ENABLED'
    postProcessingFilter = Get-IniValue $video 'POST_PROCESS' 'FILTER'
    postProcessingQuality = Get-IniValue $video 'POST_PROCESS' 'QUALITY'
    postProcessingFxaa = Get-IniValue $video 'POST_PROCESS' 'FXAA'
    glare = Get-IniValue $video 'POST_PROCESS' 'GLARE'
    dof = Get-IniValue $video 'POST_PROCESS' 'DOF'
    legacyHdrDisabled = Get-IniValue $video 'VIDEO' 'DISABLE_LEGACY_HDR'
    aaQuality = Get-IniValue $video 'VIDEO' 'AAQUALITY'
    aaSamples = Get-IniValue $video 'VIDEO' 'AASAMPLES'
    vsync = Get-IniValue $video 'VIDEO' 'VSYNC'
    refresh = Get-IniValue $video 'VIDEO' 'REFRESH'
    fpsCapMs = Get-IniValue $video 'VIDEO' 'FPS_CAP_MS'
    exposureValue = Get-IniValue $exposure 'EXPOSURE' 'VALUE'
    ffPostProcess = [ordered]@{
      enabled = Get-IniValue $ffPost 'HEADER' 'ENABLED'
      type = Get-IniValue $ffPost 'HEADER' 'TYPE'
      gamma = Get-IniValue $ffPost 'GAMMA' 'VALUE'
    }
  }
  cspVr = [ordered]@{
    singlePassStereoEnabled = Get-EffectiveValue $vrDefaults $vrOverrides 'SINGLE_PASS_STEREO' 'ENABLED'
    singlePostProcessingPass = Get-EffectiveValue $vrDefaults $vrOverrides 'SINGLE_PASS_STEREO' 'USE_SINGLE_POSTPROCESSING_PASS'
    vrsEnabled = Get-EffectiveValue $vrDefaults $vrOverrides 'SINGLE_PASS_STEREO' 'USE_VRS'
    vrsRate = Get-EffectiveValue $vrDefaults $vrOverrides 'SINGLE_PASS_STEREO' 'VRS_RATE'
    vrUserOverrides = $vrOverrides
  }
  cspGraphics = [ordered]@{
    renderScale = Get-IniValue $graphicsDefaults 'RENDER_SCALE' 'SCALE'
    fsrActive = Get-IniValue $graphicsDefaults 'FSR' 'ACTIVE'
    aaMode = Get-IniValue $graphicsDefaults 'ANTIALIASING' 'MODE'
  }
  weather = [ordered]@{
    weatherFxEnabled = Get-EffectiveValue $weatherDefaults $weatherOverrides 'BASIC' 'ENABLED'
    implementation = Get-EffectiveValue $weatherDefaults $weatherOverrides 'BASIC' 'IMPLEMENTATION'
    controller = Get-EffectiveValue $weatherDefaults $weatherOverrides 'BASIC' 'CONTROLLER'
    selectedWeather = Get-IniValue $race 'WEATHER' 'NAME'
    sessionWeatherController = Get-IniValue $race 'LIGHTING' '__CM_WEATHER_CONTROLLER'
    sessionWeatherType = Get-IniValue $race 'LIGHTING' '__CM_WEATHER_TYPE'
    track = Get-IniValue $race 'RACE' 'TRACK'
    car = Get-IniValue $race 'RACE' 'MODEL'
  }
  cspLogEvents = $logEvents
  configFiles = $configFiles
}

New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
$timestamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$outputPath = Join-Path $OutputDirectory "ac-vr-diagnostics-$timestamp.json"
$report | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $outputPath -Encoding UTF8

Write-Output "Launch: $launchResult"
Write-Output "AC: $($report.acVideo.mode), $($report.acVideo.width)x$($report.acVideo.height), PP=$($report.acVideo.postProcessingEnabled), filter=$($report.acVideo.postProcessingFilter), exposure=$($report.acVideo.exposureValue)"
Write-Output "CSP: SPS=$($report.cspVr.singlePassStereoEnabled), VRS=$($report.cspVr.vrsEnabled), rate=$($report.cspVr.vrsRate), weather=$($report.weather.implementation)/$($report.weather.controller)/$($report.weather.selectedWeather)"
Write-Output "Processes: $(($report.processes | ForEach-Object { "$($_.name):$($_.pid)" }) -join ', ')"
Write-Output "Report: $outputPath"
