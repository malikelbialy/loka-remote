# LokaPad live monitor: prints one JSON line every few seconds for the agent to read
# (CPU, RAM, GPU, battery, brightness and what's playing). Exits when the agent is gone.
param(
    [Parameter(Mandatory = $true)][int]$ParentPid,
    [int]$IntervalMs = 2000
)

$ErrorActionPreference = 'SilentlyContinue'
[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding $false

# Now playing comes from Windows' media session (the same one the volume flyout shows).
$manager = $null
try {
    Add-Type -AssemblyName System.Runtime.WindowsRuntime
    $asTask = [System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
        $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and
        $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1'
    } | Select-Object -First 1
    function Await($operation, [Type]$resultType) {
        $task = $asTask.MakeGenericMethod($resultType).Invoke($null, @($operation))
        $null = $task.Wait(-1)
        $task.Result
    }
    $managerType = [Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager, Windows.Media.Control, ContentType = WindowsRuntime]
    $propsType = [Windows.Media.Control.GlobalSystemMediaTransportControlsSessionMediaProperties, Windows.Media.Control, ContentType = WindowsRuntime]
    $manager = Await ($managerType::RequestAsync()) $managerType
} catch {
    $manager = $null
}

$smi = (Get-Command nvidia-smi.exe -ErrorAction SilentlyContinue).Source

function Get-Reading {
    $out = [ordered]@{}

    try {
        $cpu = Get-CimInstance Win32_PerfFormattedData_PerfOS_Processor -Filter "Name='_Total'"
        $out.cpu = [int]$cpu.PercentProcessorTime
        $os = Get-CimInstance Win32_OperatingSystem
        $out.ram = [int][math]::Round(100 * (1 - $os.FreePhysicalMemory / $os.TotalVisibleMemorySize))
    } catch { }

    try {
        $battery = Get-CimInstance Win32_Battery | Select-Object -First 1
        if ($battery) {
            $out.battery = [int]$battery.EstimatedChargeRemaining
            $out.plugged = ($battery.BatteryStatus -ne 1)  # 1 = running on battery
        }
    } catch { }

    try {
        if ($smi) {
            $gpu = (& $smi --query-gpu=temperature.gpu,utilization.gpu --format=csv,noheader,nounits | Select-Object -First 1) -split ','
            $out.gpu_temp = [int]$gpu[0].Trim()
            $out.gpu_load = [int]$gpu[1].Trim()
        }
    } catch { }

    try {
        $light = Get-CimInstance -Namespace root/WMI -ClassName WmiMonitorBrightness | Select-Object -First 1
        if ($light) { $out.brightness = [int]$light.CurrentBrightness }
    } catch { }

    $out.media = $null
    try {
        if ($manager) {
            $session = $manager.GetCurrentSession()
            if ($session) {
                $props = Await ($session.TryGetMediaPropertiesAsync()) $propsType
                $out.media = [ordered]@{
                    title   = $props.Title
                    artist  = $props.Artist
                    app     = $session.SourceAppUserModelId
                    playing = ($session.GetPlaybackInfo().PlaybackStatus.ToString() -eq 'Playing')
                }
            }
        }
    } catch { }

    return $out
}

while ($true) {
    if (-not (Get-Process -Id $ParentPid -ErrorAction SilentlyContinue)) { break }
    try {
        [Console]::Out.WriteLine((Get-Reading | ConvertTo-Json -Compress -Depth 3))
        [Console]::Out.Flush()
    } catch {
        break  # the agent closed the pipe
    }
    Start-Sleep -Milliseconds $IntervalMs
}
