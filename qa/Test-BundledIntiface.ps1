#requires -Version 7.4
[CmdletBinding(DefaultParameterSetName='Engine')]
param(
    [Parameter(Mandatory,ParameterSetName='Engine')][string]$EnginePath,
    [Parameter(Mandatory,ParameterSetName='Package')][string]$PackageRoot,
    [Parameter(Mandatory)][ValidatePattern('\A[0-9A-Fa-f]{64}\z')][string]$ExpectedEngineSha256,
    [Parameter(Mandatory,ParameterSetName='Package')][ValidatePattern('\A[0-9A-Fa-f]{64}\z')][string]$ExpectedAppSha256
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (!$IsWindows -or $env:GITHUB_ACTIONS -cne 'true' -or
    $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows') {
    throw 'Embedded Intiface smoke must run on a GitHub-hosted Windows runner only.'
}

function Assert-Condition([bool]$Condition, [string]$Failure) {
    if (!$Condition) { throw $Failure }
}

function Get-VerifiedExecutable([string]$Path, [string]$Digest) {
    $file = Get-Item -LiteralPath $Path
    Assert-Condition ($file -is [IO.FileInfo] -and $file.Extension -ieq '.exe' -and
        !(($file.Attributes -band [IO.FileAttributes]::ReparsePoint))) 'Expected a regular executable.'
    $isRunnerArtifact = $false
    foreach ($root in @($env:GITHUB_WORKSPACE, $env:RUNNER_TEMP)) {
        if (![string]::IsNullOrWhiteSpace($root)) {
            $prefix = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($root)) + '\'
            if ($file.FullName.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { $isRunnerArtifact = $true }
        }
    }
    Assert-Condition $isRunnerArtifact 'Executable is outside the hosted runner workspace or temporary folder.'
    for ($parent = $file.Directory; $null -ne $parent; $parent = $parent.Parent) {
        Assert-Condition (!(($parent.Attributes -band [IO.FileAttributes]::ReparsePoint))) 'Linked executable directory.'
    }
    Assert-Condition ((Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash -ieq $Digest) 'CI artifact SHA-256 mismatch.'
    return $file.FullName
}

function Assert-ExternalBackendAbsent {
    Assert-Condition (@(Get-Process -Name 'IntifaceCentral','intiface_central','intiface-central','intiface-engine','PulseDeck-IntifaceEngine' -ErrorAction SilentlyContinue).Count -eq 0) 'An unexpected Central or Engine process is already running on the isolated runner.'
    Assert-Condition (@(Get-NetTCPConnection -LocalPort 12345 -State Listen -ErrorAction SilentlyContinue).Count -eq 0) 'Default external Intiface listener is unexpectedly present on the isolated runner.'
}

function Start-OwnedProcess([string]$Path,[string[]]$Arguments) {
    $info = [Diagnostics.ProcessStartInfo]::new($Path)
    $info.WorkingDirectory = [Environment]::SystemDirectory
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardInput = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.StandardInputEncoding = [Text.UTF8Encoding]::new($false)
    $info.Environment['RUST_LOG'] = 'off'
    $info.Environment['RUST_BACKTRACE'] = '0'
    foreach ($argument in $Arguments) { $info.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::Start($info)
    if ($null -eq $process) { throw 'CI probe process did not start.' }
    return @{ Process = $process; Output = $process.StandardOutput.ReadToEndAsync()
        Error = $process.StandardError.ReadToEndAsync() }
}

function Stop-OwnedProcess($Run) {
    if ($null -eq $Run) { return }
    $p = $Run.Process
    try {
        try { $p.StandardInput.Close() } catch [IO.IOException] {}
        if (!$p.WaitForExit(3000)) {
            try { $p.Kill($true) } catch [InvalidOperationException] { if (!$p.HasExited) { throw } }
            Assert-Condition ($p.WaitForExit(3000)) 'Runner child did not stop.'
        }
    }
    finally { $p.Dispose() }
}

function Invoke-ExitOnlyAssertion([string]$Exe,[string]$Argument,[string]$Expected) {
    $run = Start-OwnedProcess $Exe @($Argument)
    try {
        $run.Process.StandardInput.Close()
        Assert-Condition ($run.Process.WaitForExit(6000)) 'Engine version probe timed out.'
        $response = $run.Output.WaitAsync([TimeSpan]::FromSeconds(2)).GetAwaiter().GetResult().Trim()
        Assert-Condition ($run.Process.ExitCode -eq 0 -and $response -ceq $Expected) 'Engine version or authentication capability did not match the reviewed fork.'
    }
    finally { Stop-OwnedProcess $run }
}

function Get-OwnedListener($Run) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        Assert-Condition (!$Run.Process.HasExited) 'Engine exited before opening its owned listener.'
        $listeners = @(Get-NetTCPConnection -OwningProcess $Run.Process.Id -State Listen -ErrorAction SilentlyContinue)
        if ($listeners.Count -gt 0) {
            Assert-Condition ($listeners.Count -eq 1 -and $listeners[0].LocalAddress -ceq '127.0.0.1' -and
                $listeners[0].LocalPort -gt 0 -and $listeners[0].LocalPort -ne 12345) 'Expected exactly one owned ephemeral IPv4 loopback endpoint.'
            return [int]$listeners[0].LocalPort
        }
        Start-Sleep -Milliseconds 100
    } while ($clock.Elapsed.TotalSeconds -lt 12)
    throw 'Timed out waiting for the owned Engine listener.'
}

function New-DirectHttpHandler {
    $handler = [Net.Http.SocketsHttpHandler]::new()
    $handler.UseProxy = $false
    $handler.UseCookies = $false
    $handler.AllowAutoRedirect = $false
    $handler.ConnectTimeout = [TimeSpan]::FromSeconds(2)
    return $handler
}

function Assert-UpgradeDenied([int]$Port, [string]$Authorization, [string]$Origin) {
    $client = [Net.Http.HttpClient]::new((New-DirectHttpHandler))
    $request = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Get, "http://127.0.0.1:$Port/pulsedeck")
    $budget = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(4))
    $result = $null
    try {
        $request.Version = [Version]'1.1'
        $request.VersionPolicy = [Net.Http.HttpVersionPolicy]::RequestVersionExact
        $request.Headers.Connection.Add('Upgrade')
        [void]$request.Headers.TryAddWithoutValidation('Upgrade','websocket')
        [void]$request.Headers.TryAddWithoutValidation('Sec-WebSocket-Version','13')
        $nonce = [Security.Cryptography.RandomNumberGenerator]::GetBytes(16)
        [void]$request.Headers.TryAddWithoutValidation('Sec-WebSocket-Key',[Convert]::ToBase64String($nonce))
        if ($Authorization) { [void]$request.Headers.TryAddWithoutValidation('Authorization',$Authorization) }
        if ($Origin) { [void]$request.Headers.TryAddWithoutValidation('Origin',$Origin) }
        $result = $client.SendAsync($request,[Net.Http.HttpCompletionOption]::ResponseHeadersRead,$budget.Token).GetAwaiter().GetResult()
        Assert-Condition ([int]$result.StatusCode -eq 403) 'Unexpected pre-upgrade status: expected HTTP 403.'
        $body = $result.Content.ReadAsStreamAsync($budget.Token).GetAwaiter().GetResult()
        $oneByte = [byte[]]::new(1)
        Assert-Condition ($body.ReadAsync($oneByte,0,1,$budget.Token).GetAwaiter().GetResult() -eq 0) 'The pre-upgrade rejection contained a response body.'
    }
    finally {
        if ($null -ne $result) { $result.Dispose() }
        $budget.Dispose(); $request.Dispose(); $client.Dispose()
    }
}

function Invoke-ReadOnlyMessage($Socket,[string]$Json,[string]$Name,[int]$Id,[Threading.CancellationToken]$Token) {
    $bytes = [Text.Encoding]::UTF8.GetBytes($Json)
    [void]$Socket.SendAsync([ArraySegment[byte]]::new($bytes),[Net.WebSockets.WebSocketMessageType]::Text,$true,$Token).GetAwaiter().GetResult()
    $buffer = [byte[]]::new(8192)
    $reply = [IO.MemoryStream]::new()
    try {
        do {
            $frame = $Socket.ReceiveAsync([ArraySegment[byte]]::new($buffer),$Token).GetAwaiter().GetResult()
            Assert-Condition ($frame.MessageType -eq [Net.WebSockets.WebSocketMessageType]::Text -and
                $reply.Length + $frame.Count -le 16384) 'Invalid CI protocol reply.'
            $reply.Write($buffer,0,$frame.Count)
        } until ($frame.EndOfMessage)
        $packets = @([Text.Encoding]::UTF8.GetString($reply.ToArray()) | ConvertFrom-Json -AsHashtable)
        Assert-Condition ($packets.Count -eq 1 -and $packets[0].Count -eq 1 -and
            $packets[0].Contains($Name) -and $packets[0][$Name]['Id'] -eq $Id) 'Unexpected read-only protocol reply.'
        return $packets[0][$Name]
    }
    finally { $reply.Dispose() }
}

function Assert-OwnedExit($Run,[bool]$ExpectClean,[string]$Scenario) {
    Assert-Condition ($Run.Process.WaitForExit(8000)) "$Scenario did not retire the owned Engine."
    Assert-Condition (($Run.Process.ExitCode -eq 0) -eq $ExpectClean) "$Scenario returned an unexpected process status."
    Assert-Condition (@(Get-NetTCPConnection -OwningProcess $Run.Process.Id -State Listen -ErrorAction SilentlyContinue).Count -eq 0) 'Owned Engine listener survived process exit.'
}

function Invoke-OwnerEofSmoke([string]$Exe,[string[]]$Arguments,[ValidateSet('short','waiting','connected')][string]$Phase) {
    $run = $null; $socket = $null; $transport = $null; $budget = $null
    $seed = [Security.Cryptography.RandomNumberGenerator]::GetBytes(32)
    try {
        $run = Start-OwnedProcess $Exe $Arguments
        $stdin = $run.Process.StandardInput
        $count = if ($Phase -ceq 'short') { 17 } else { $seed.Length }
        $stdin.BaseStream.Write($seed,0,$count)
        $stdin.BaseStream.Flush()
        if ($Phase -cne 'short') {
            $port = Get-OwnedListener $run
            if ($Phase -ceq 'connected') {
                $socket = [Net.WebSockets.ClientWebSocket]::new()
                $socket.Options.HttpVersion = [Version]'1.1'
                $socket.Options.HttpVersionPolicy = [Net.Http.HttpVersionPolicy]::RequestVersionExact
                $socket.Options.KeepAliveInterval = [TimeSpan]::Zero
                $socket.Options.SetRequestHeader('Authorization','Bearer ' + [Convert]::ToHexString($seed).ToLowerInvariant())
                $transport = [Net.Http.HttpMessageInvoker]::new((New-DirectHttpHandler))
                $budget = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(4))
                [void]$socket.ConnectAsync([Uri]"ws://127.0.0.1:$port/pulsedeck",$transport,$budget.Token).GetAwaiter().GetResult()
                $response = Invoke-ReadOnlyMessage $socket '[{"RequestServerInfo":{"Id":1,"ClientName":"PulseDeck hosted EOF smoke","ProtocolVersionMajor":4,"ProtocolVersionMinor":0}}]' 'ServerInfo' 1 $budget.Token
                Assert-Condition ($response['ProtocolVersionMajor'] -eq 4) 'Expected a live v4 session before testing owner EOF.'
            }
        }
        $stdin.Close()
        # Do not close the client first: connected case verifies independent owner-pipe lifetime.
        Assert-OwnedExit $run ($Phase -cne 'short') "Owner EOF during $Phase"
        Write-Output "PASS: owner EOF during $Phase."
    }
    finally {
        [Array]::Clear($seed,0,$seed.Length)
        if ($null -ne $budget) { $budget.Dispose() }
        if ($null -ne $socket) { $socket.Dispose() }
        if ($null -ne $transport) { $transport.Dispose() }
        Stop-OwnedProcess $run
    }
}

function Invoke-EngineSmoke([string]$Exe) {
    Invoke-ExitOnlyAssertion $Exe '--pulsedeck-auth-version' 'pulsedeck-auth-stdin-v1'
    Invoke-ExitOnlyAssertion $Exe '--server-version' '5.0.4'
    # Deliberately omit every hardware/network-device communication manager, even BLE.
    $argsEngine = @('--pulsedeck-auth-stdin','--websocket-listen-address','127.0.0.1:0','--max-ping-time','2000')
    $engine = $null; $socket = $null; $transport = $null; $budget = $null
    $seed = [Security.Cryptography.RandomNumberGenerator]::GetBytes(32)
    $foreign = [Security.Cryptography.RandomNumberGenerator]::GetBytes(32)
    try {
        $engine = Start-OwnedProcess $Exe $argsEngine
        $pipe = $engine.Process.StandardInput.BaseStream
        $pipe.Write($seed,0,$seed.Length)
        $pipe.Flush()
        $port = Get-OwnedListener $engine
        $bearer = 'Bearer ' + [Convert]::ToHexString($seed).ToLowerInvariant()
        $wrongBearer = 'Bearer ' + [Convert]::ToHexString($foreign).ToLowerInvariant()
        Assert-Condition ($wrongBearer -cne $bearer) 'Independent fixture credentials were not distinct.'
        Assert-UpgradeDenied $port '' ''
        Assert-UpgradeDenied $port $wrongBearer ''
        Assert-UpgradeDenied $port $bearer 'https://foreign.example.invalid'
        Assert-UpgradeDenied $port $bearer 'null'
        Write-Output 'PASS: missing/incorrect credential and foreign/null Origin rejected before upgrade.'
        $socket = [Net.WebSockets.ClientWebSocket]::new()
        $socket.Options.HttpVersion = [Version]'1.1'
        $socket.Options.HttpVersionPolicy = [Net.Http.HttpVersionPolicy]::RequestVersionExact
        $socket.Options.KeepAliveInterval = [TimeSpan]::Zero
        $socket.Options.SetRequestHeader('Authorization',$bearer)
        $transport = [Net.Http.HttpMessageInvoker]::new((New-DirectHttpHandler))
        $budget = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(4))
        [void]$socket.ConnectAsync([Uri]"ws://127.0.0.1:$port/pulsedeck",$transport,$budget.Token).GetAwaiter().GetResult()
        # The only application messages are version and device enumeration; never scan, arm or send device commands.
        $info = Invoke-ReadOnlyMessage $socket '[{"RequestServerInfo":{"Id":1,"ClientName":"PulseDeck hosted smoke","ProtocolVersionMajor":4,"ProtocolVersionMinor":0}}]' 'ServerInfo' 1 $budget.Token
        Assert-Condition ($info['ProtocolVersionMajor'] -eq 4) 'Reviewed fork did not negotiate Buttplug v4.'
        $devices = Invoke-ReadOnlyMessage $socket '[{"RequestDeviceList":{"Id":2}}]' 'DeviceList' 2 $budget.Token
        Assert-Condition ($devices.Contains('Devices') -and $devices['Devices'] -is [System.Collections.IDictionary] -and
            $devices['Devices'].Count -eq 0) 'The hardware-free CI Engine must enumerate zero devices.'
        [void]$socket.CloseOutputAsync([Net.WebSockets.WebSocketCloseStatus]::NormalClosure,'',$budget.Token).GetAwaiter().GetResult()
        Assert-OwnedExit $engine $true 'Closing the one authorized session'
        Write-Output 'PASS: owned authenticated loopback v4 handshake, zero devices, and clean single-session teardown.'
    }
    finally {
        [Array]::Clear($seed,0,$seed.Length)
        [Array]::Clear($foreign,0,$foreign.Length)
        if ($null -ne $budget) { $budget.Dispose() }
        if ($null -ne $socket) { $socket.Dispose() }
        if ($null -ne $transport) { $transport.Dispose() }
        Stop-OwnedProcess $engine
    }
}

function Invoke-PackagedAppSmoke([string]$Exe) {
    $path = Join-Path $env:RUNNER_TEMP ("PulseDeck-engine-ci-" + [Guid]::NewGuid().ToString('N') + '.json')
    Assert-Condition (!(Test-Path -LiteralPath $path)) 'Unexpected existing smoke result.'
    $run = $null
    try {
        $run = Start-OwnedProcess $Exe @('--ci-embedded-intiface-smoke',$path)
        $run.Process.StandardInput.Close()
        Assert-Condition ($run.Process.WaitForExit(30000)) 'Packaged app hardware-free probe did not exit.'
        Assert-Condition ($run.Process.ExitCode -eq 0) 'Packaged app did not confirm an authenticated hardware-free Engine session.'
        $result = Get-Item -LiteralPath $path
        Assert-Condition ($result -is [IO.FileInfo] -and $result.Length -gt 0 -and $result.Length -le 4096 -and
            !(($result.Attributes -band [IO.FileAttributes]::ReparsePoint))) 'Expected a small regular smoke result.'
        $report = [IO.File]::ReadAllText($path) | ConvertFrom-Json -AsHashtable
        Assert-Condition ($report['Protocol'] -eq 4 -and $report['EmptyInventory'] -is [bool] -and
            $report['EmptyInventory'] -and ($report['ManagerFlags'] -is [long] -or $report['ManagerFlags'] -is [int]) -and $report['ManagerFlags'] -eq 0 -and
            $report['ScanStarted'] -is [bool] -and !$report['ScanStarted'] -and $report['EofExit'] -is [bool] -and
            $report['EofExit']) 'Packaged app did not report all no-device/no-scan/shutdown evidence.'
        Assert-ExternalBackendAbsent
        Write-Output 'PASS: packaged CI app used its verified bundled Engine without Central, managers or scanning; owned Engine shut down.'
    }
    finally {
        Stop-OwnedProcess $run
        if (Test-Path -LiteralPath $path -PathType Leaf) { Remove-Item -LiteralPath $path }
    }
}

Assert-ExternalBackendAbsent
if ($PSCmdlet.ParameterSetName -ceq 'Package') {
    $EnginePath = Join-Path $PackageRoot 'engine\intiface\PulseDeck-IntifaceEngine.exe'
    $launcher = Get-VerifiedExecutable (Join-Path $PackageRoot 'PulseDeck.exe') $ExpectedAppSha256
}
$engineExe = Get-VerifiedExecutable $EnginePath $ExpectedEngineSha256
Invoke-EngineSmoke $engineExe
foreach ($phase in @('short','waiting','connected')) {
    Invoke-OwnerEofSmoke $engineExe @('--pulsedeck-auth-stdin','--websocket-listen-address','127.0.0.1:0','--max-ping-time','2000') $phase
}
Assert-ExternalBackendAbsent
if ($PSCmdlet.ParameterSetName -ceq 'Package') { Invoke-PackagedAppSmoke $launcher }
else { Write-Output 'Engine-only mode: the packaged app path has not been tested.' }
