[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_OS -cne 'Windows' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or !$env:RUNNER_TEMP) {
    throw 'Readiness tests may run only in the isolated Windows GitHub job.'
}
$base = (Resolve-Path -LiteralPath $env:RUNNER_TEMP).ProviderPath
if ((Get-Item -LiteralPath $base).Attributes -band [IO.FileAttributes]::ReparsePoint) {
    throw 'Unexpected runner temp directory.'
}
$run = Join-Path $base ('candidate-check-' + [Guid]::NewGuid().ToString('N'))
if (Test-Path -LiteralPath $run) { throw 'Fixture path already exists.' }
$bin = Join-Path $run 'build'
$project = Join-Path $PSScriptRoot 'UpdateReadyMock.csproj'
[void][IO.Directory]::CreateDirectory($bin)

dotnet build $project -c Release -o $bin -p:ContinuousIntegrationBuild=true -p:NuGetAudit=false
if ($LASTEXITCODE) { throw "Readiness fixture build: $LASTEXITCODE" }

$required = @(
    'UpdateReadyMock.exe',
    'UpdateReadyMock.dll',
    'UpdateReadyMock.deps.json',
    'UpdateReadyMock.runtimeconfig.json'
)
foreach ($file in $required) {
    $artifact = Get-Item -LiteralPath (Join-Path $bin $file)
    if ($artifact.PSIsContainer -or ($artifact.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Unexpected readiness fixture artifact.'
    }
}
foreach ($name in @('Old', 'PulseDeck-v0.1.0-alpha.9')) {
    $dir = Join-Path $run $name
    [void][IO.Directory]::CreateDirectory($dir)
    foreach ($file in $required) {
        $leaf = if ($file -ceq 'UpdateReadyMock.exe') { 'PulseDeck.exe' } else { $file }
        Copy-Item -LiteralPath (Join-Path $bin $file) -Destination (Join-Path $dir $leaf)
    }
}
$old = Join-Path $run 'Old'
$p = Start-Process -FilePath (Join-Path $old 'PulseDeck.exe') -WorkingDirectory $old -WindowStyle Hidden -Wait -PassThru -RedirectStandardOutput (Join-Path $run 'ready.stdout') -RedirectStandardError (Join-Path $run 'ready.stderr')
Get-Content -LiteralPath (Join-Path $run 'ready.stdout'), (Join-Path $run 'ready.stderr')
if ($p.ExitCode -ne 0) { throw "Readiness fixture failed: $($p.ExitCode)" }