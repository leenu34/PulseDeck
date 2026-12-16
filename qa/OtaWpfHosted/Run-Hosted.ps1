param([switch]$IncludeStartup)

$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_OS -cne 'Windows' -or
    $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or -not $IsWindows) {
    throw 'The real WPF OTA fixture may only run on GitHub-hosted Windows.'
}
if ($env:RUNNER_TEMP -notmatch '\A[A-Za-z]:\\' -or $env:GITHUB_WORKSPACE -notmatch '\A[A-Za-z]:\\') {
    throw 'Missing local GitHub runner paths.'
}
$tempRoot = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($env:RUNNER_TEMP))
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$workspace = [IO.Path]::GetFullPath($env:GITHUB_WORKSPACE)
if ($repo -ine $workspace) { throw 'Fixture must run from the checked-out GitHub workspace.' }
foreach ($directory in @($tempRoot, $repo)) {
    for ($cursor = [IO.DirectoryInfo]::new($directory); $null -ne $cursor; $cursor = $cursor.Parent) {
        if (-not $cursor.Exists -or ($cursor.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'Unexpected missing or linked runner path.'
        }
    }
}
$root = Join-Path $tempRoot ('ota-e2e-' + [Guid]::NewGuid().ToString('N'))
if ([IO.File]::Exists($root) -or [IO.Directory]::Exists($root)) { throw 'Fixture root collision.' }
[IO.Directory]::CreateDirectory($root) | Out-Null
$env:DOTNET_CLI_HOME = Join-Path $root 'dotnet-home'
$env:NUGET_PACKAGES = Join-Path $root 'nuget'
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = 'true'
$build = Join-Path $root 'harness'
$buildArgs = @('build', (Join-Path $PSScriptRoot 'OtaWpfHosted.csproj'), '-c', 'Release',
    '--disable-build-servers', '--configfile', (Join-Path $repo 'updates/NuGet.Config'),
    '--artifacts-path', (Join-Path $root 'harness-artifacts'), '-o', $build, '-v', 'minimal')
dotnet @buildArgs
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$harnessArgs = @((Join-Path $build 'OtaWpfHosted.dll'), $repo, $root)
if ($IncludeStartup) { $harnessArgs += 'include-startup' }
dotnet @harnessArgs
exit $LASTEXITCODE
