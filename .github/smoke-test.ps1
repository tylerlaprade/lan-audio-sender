param(
    [Parameter(Mandatory = $true)]
    [string] $Executable,

    [Parameter(Mandatory = $true)]
    [string] $ReceiverPageSource
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$port = 8787
$pageUrl = "http://localhost:$port"
$loopbackUrl = "http://127.0.0.1:$port"
$headerBytes = 24
$packetFrames = 240
$sampleRate = 48000
$listenSeconds = 5
$toneMeterThreshold = 0.1
$minimumShare = 0.9
$contentTypes = @{
    '.html' = 'text/html'
    '.js' = 'application/javascript'
    '.css' = 'text/css'
}

$workingDirectory = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) "lan-audio-smoke-$PID")
$stdoutPath = Join-Path $workingDirectory 'stdout.txt'
$stderrPath = Join-Path $workingDirectory 'stderr.txt'

function Get-Status {
    Invoke-RestMethod -Uri "$pageUrl/status" -TimeoutSec 5
}

function Assert-ReceiverFile([string] $path, [IO.FileInfo] $source) {
    $response = Invoke-WebRequest -Uri "$pageUrl$path" -TimeoutSec 5
    $expectedType = $contentTypes[$source.Extension]
    $actualType = [string] $response.Headers['Content-Type']
    if (-not $actualType.StartsWith($expectedType)) {
        throw "$path came back as '$actualType', not $expectedType."
    }

    $expected = [Convert]::ToBase64String([IO.File]::ReadAllBytes($source.FullName))
    $actual = [Convert]::ToBase64String($response.RawContentStream.ToArray())
    if ($actual -cne $expected) {
        throw "$path does not match wwwroot/$($source.Name)."
    }

    Write-Host "Served $path ($actualType) byte for byte from wwwroot/$($source.Name)."
}

function Assert-AudioPacket([byte[]] $packet) {
    $magic = [Text.Encoding]::ASCII.GetString($packet, 0, 4)
    $packetSampleRate = [BitConverter]::ToUInt32($packet, 16)
    $frames = [BitConverter]::ToUInt16($packet, 20)
    $expectedLength = $headerBytes + $packetFrames * 2 * 2
    if ($magic -cne 'LAT1' -or $packetSampleRate -ne $sampleRate -or $frames -ne $packetFrames -or $packet.Length -ne $expectedLength) {
        throw "Malformed audio packet: magic '$magic', $packetSampleRate Hz, $frames frames, $($packet.Length) bytes."
    }
}

function Get-PacketPeak([byte[]] $packet) {
    $samples = [int16[]]::new(($packet.Length - $headerBytes) / 2)
    [Buffer]::BlockCopy($packet, $headerBytes, $samples, 0, $packet.Length - $headerBytes)
    $peak = 0
    foreach ($sample in $samples) {
        $peak = [Math]::Max($peak, [Math]::Abs([int] $sample))
    }
    $peak
}

$sender = Start-Process -FilePath (Resolve-Path $Executable) `
    -WorkingDirectory $workingDirectory `
    -RedirectStandardOutput $stdoutPath `
    -RedirectStandardError $stderrPath `
    -NoNewWindow `
    -PassThru
# Holding the handle keeps ExitCode readable after the process exits.
$null = $sender.Handle

try {
    $deadline = (Get-Date).AddSeconds(90)
    while ($true) {
        if ($sender.HasExited) {
            throw "The sender exited with code $($sender.ExitCode) before it served /status."
        }
        try {
            $status = Get-Status
            break
        }
        catch [System.Net.Http.HttpRequestException] {
            if ((Get-Date) -gt $deadline) {
                throw 'The sender did not serve /status within 90 seconds.'
            }
            Start-Sleep -Milliseconds 500
        }
    }
    Write-Host 'The sender started from an empty working directory with no arguments and served /status.'

    $banner = Get-Content -Raw $stdoutPath
    if ($banner -notmatch 'Capture:\s+10 ms requested WASAPI buffer' -or $banner -notmatch 'Queue:\s+30 ms send queue') {
        throw "The sender did not start with the 10 ms capture buffer and 30 ms send queue defaults."
    }
    if ($status.targetCaptureQueueMs -ne 30) {
        throw "/status reports a $($status.targetCaptureQueueMs) ms send queue, not 30 ms."
    }
    Write-Host 'With no arguments it uses the 10 ms capture buffer and 30 ms send queue.'

    $sources = Get-ChildItem -File -Path $ReceiverPageSource
    Assert-ReceiverFile '/' ($sources | Where-Object Name -eq 'index.html')
    foreach ($source in $sources) {
        Assert-ReceiverFile "/$($source.Name)" $source
    }

    $socket = [Net.WebSockets.ClientWebSocket]::new()
    $timeout = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(10))
    $null = $socket.ConnectAsync([Uri] "ws://localhost:$port/ws", $timeout.Token).GetAwaiter().GetResult()
    $buffer = [byte[]]::new(4096)
    $received = $socket.ReceiveAsync([ArraySegment[byte]]::new($buffer), $timeout.Token).GetAwaiter().GetResult()
    if ($received.MessageType -ne [Net.WebSockets.WebSocketMessageType]::Binary) {
        throw "/ws sent a $($received.MessageType) message instead of an audio packet."
    }
    Assert-AudioPacket ([byte[]] $buffer[0..($received.Count - 1)])
    $socket.Abort()
    Write-Host 'The browser receiver path /ws streams LAT1 audio packets.'

    $packages = Join-Path $env:USERPROFILE '.nuget\packages'
    Get-ChildItem "$packages\naudio.core\*\lib\netstandard2.0\NAudio.Core.dll", "$packages\naudio.wasapi\*\lib\netstandard2.0\NAudio.Wasapi.dll" |
        ForEach-Object { Add-Type -Path $_.FullName }
    $meter = [NAudio.CoreAudioApi.MMDeviceEnumerator]::new().GetDefaultAudioEndpoint('Render', 'Multimedia').AudioMeterInformation

    $udp = [Net.Sockets.UdpClient]::new([Net.IPEndPoint]::new([Net.IPAddress]::Loopback, 0))
    $udp.Client.ReceiveTimeout = 2000
    $udpPort = $udp.Client.LocalEndPoint.Port
    $remote = [Net.IPEndPoint]::new([Net.IPAddress]::Any, 0)
    $null = Invoke-WebRequest -Method Post -Uri "$pageUrl/tone/start" -TimeoutSec 5
    $statusBefore = Get-Status
    $packets = 0
    $peak = 0
    $meterPeak = 0.0
    $listenStart = Get-Date
    $deadline = $listenStart.AddSeconds($listenSeconds)
    $nextSubscription = $listenStart
    while ((Get-Date) -lt $deadline) {
        if ((Get-Date) -ge $nextSubscription) {
            $null = Invoke-WebRequest -Method Post -Uri "$loopbackUrl/udp/subscribe" `
                -ContentType 'application/json' -Body (@{ port = $udpPort } | ConvertTo-Json) -TimeoutSec 5
            $nextSubscription = (Get-Date).AddSeconds(2)
        }
        $packet = $udp.Receive([ref] $remote)
        Assert-AudioPacket $packet
        $packets++
        $peak = [Math]::Max($peak, (Get-PacketPeak $packet))
        $meterPeak = [Math]::Max($meterPeak, $meter.MasterPeakValue)
    }
    $statusAfter = Get-Status
    $listened = ((Get-Date) - $listenStart).TotalSeconds
    $null = Invoke-WebRequest -Method Post -Uri "$pageUrl/tone/stop" -TimeoutSec 5
    $udp.Dispose()

    if ($meterPeak -lt $toneMeterThreshold) {
        throw "The default output's meter peaked at $meterPeak while the test tone should have been playing."
    }
    Write-Host "The test tone played on the default output at meter peak $([Math]::Round($meterPeak, 3))."

    $capturedFrames = $statusAfter.captureFrames - $statusBefore.captureFrames
    $capturedSeconds = $capturedFrames / $sampleRate
    if ($capturedSeconds -lt $minimumShare * $listened) {
        throw "Loopback capture delivered $capturedSeconds s of audio in $listened s."
    }
    Write-Host "Loopback capture ran on the default output and delivered $([Math]::Round($capturedSeconds, 2)) s of audio in $([Math]::Round($listened, 2)) s, with MMCSS active: $($statusAfter.captureMmcssActive)."

    $expectedPackets = $listened * $sampleRate / $packetFrames
    if ($packets -lt $minimumShare * $expectedPackets) {
        throw "UDP delivered $packets packets in $listened s, fewer than the $([Math]::Floor($expectedPackets)) the 5 ms packet clock sends."
    }
    Write-Host "UDP delivered $packets LAT1 packets in $([Math]::Round($listened, 2)) s, the full 5 ms packet rate, with $($statusAfter.senderUnderflows) sender underflows."

    if ($peak -gt 0) {
        Write-Host "The UDP packets carried sound at peak $peak of 32767."
    }
    else {
        Write-Host 'The UDP packets carried digital silence. Loopback capture on this machine recorded only silence while the output meter showed the test tone, so this test cannot prove that captured sound reaches a receiver.'
    }
}
finally {
    if (-not $sender.HasExited) {
        Stop-Process -Id $sender.Id
        $sender.WaitForExit()
    }
    Write-Host '--- sender stdout ---'
    Get-Content -Path $stdoutPath -ErrorAction SilentlyContinue | Write-Host
    Write-Host '--- sender stderr ---'
    Get-Content -Path $stderrPath -ErrorAction SilentlyContinue | Write-Host
}
