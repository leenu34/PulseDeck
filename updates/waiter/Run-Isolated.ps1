# Production must never call this. Run only on a GitHub-hosted Windows runner,
# not a self-hosted runner or the owner's Windows desktop.
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_OS -ne 'Windows' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
    throw 'This executable proof is restricted to a GitHub-hosted Windows runner.'
}
$root = $PSScriptRoot
$cache = Join-Path $root '.proof-cache'
[IO.Directory]::CreateDirectory($cache) | Out-Null
$env:DOTNET_CLI_HOME = $cache
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:NUGET_PACKAGES = Join-Path $cache 'packages'
$env:TEMP = $cache
$env:TMP = $cache
$config = Join-Path $root '../NuGet.Config'
dotnet publish (Join-Path $root 'ReadyFixture.csproj') -c Release -r win-x64 --self-contained false --configfile $config --disable-build-servers -p:BaseIntermediateOutputPath=.proof-cache/fixture-obj/ -p:BaseOutputPath=.proof-cache/fixture-bin/ -o (Join-Path $cache 'ready-fixture') -v minimal
if ($LASTEXITCODE) { exit $LASTEXITCODE }
dotnet build (Join-Path $root 'WaiterProof.Tests.csproj') -c Release --configfile $config --disable-build-servers -v minimal
if ($LASTEXITCODE) { exit $LASTEXITCODE }
$env:PD_WAITER_READY_FIXTURE = Join-Path $cache 'ready-fixture/ReadyFixture.exe'
& (Join-Path $root 'bin/Release/net10.0-windows/WaiterProof.Tests.exe')
exit $LASTEXITCODE
