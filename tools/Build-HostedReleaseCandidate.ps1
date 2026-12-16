#requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Import','Pack')][string]$Phase,
    [Parameter(Mandatory)][ValidatePattern('^[a-f0-9]{40}$')][string]$ExpectedCommit,
    [Parameter(Mandatory)][ValidatePattern('^[1-9][0-9]{1,19}$')][string]$EngineRunId,
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{64}$')][string]$ApprovedEngineSha256,
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{64}$')][string]$ApprovedEvidenceSha256,
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{64}$')][string]$ApprovedNoticesSha256,
    [switch]$EnableReleaseOta
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
. "$PSScriptRoot\IntifaceSeal.ps1"
Assert-IntifaceHostedCI
$repository = 'leenu34/PulseDeck'
if ($env:GITHUB_EVENT_NAME -cne 'workflow_dispatch' -or $env:RUNNER_OS -cne 'Windows' -or
    $env:RUNNER_ARCH -cne 'X64' -or $env:GITHUB_REPOSITORY -cne $repository -or
    $env:GITHUB_SHA -cne $ExpectedCommit -or $env:GITHUB_RUN_ID -cnotmatch '^[1-9][0-9]{1,19}$' -or
    $env:GITHUB_RUN_ATTEMPT -cnotmatch '^[1-9][0-9]{0,5}$') { throw 'Wrong repository, dispatch, or reviewed commit.' }

function Call-Checked([string]$Program,[string[]]$Arguments) {
    $rows = & $Program @Arguments
    if ($LASTEXITCODE -ne 0) { throw 'Hosted command failed; no candidate promoted.' }
    $rows
}
function Exact-Ordinary([string]$Path,[long]$Maximum,[string]$Digest) {
    $one = Get-IntifaceFile $Path $Maximum
    if ((Get-FileHash -LiteralPath $one.FullName -Algorithm SHA256).Hash -cne $Digest.ToUpperInvariant()) {
        throw 'Independent candidate or input SHA-256 mismatch.'
    }
    $one
}
function Read-BoundedJson([string]$Path,[long]$Maximum) {
    $one = Get-IntifaceFile $Path $Maximum
    [Text.UTF8Encoding]::new($false,$true).GetString([IO.File]::ReadAllBytes($one.FullName)) |
        ConvertFrom-Json -AsHashtable -Depth 16
}

$root = Get-IntifaceDirectory $env:GITHUB_WORKSPACE
$git = (Get-Command git.exe -CommandType Application | Select-Object -First 1).Source
$commit = [string](Call-Checked $git @('-C',$root,'rev-parse','--verify','HEAD'))
if ($commit -cne $ExpectedCommit) { throw 'Checked-out source differs from the reviewed commit.' }
$runner = Get-IntifaceDirectory $env:RUNNER_TEMP
$workingName = "pulsedeck-release-$($env:GITHUB_RUN_ID)-$($env:GITHUB_RUN_ATTEMPT)"
$work = Join-IntifaceRelative $runner $workingName
$incomingRun = Join-Path $work 'previous-run.json'
$engineInput = Join-Path $work 'engine'
$reviewInput = Join-Path $work 'evidence'
$notices = Exact-Ordinary (Join-Path $root 'tools\release-data\intiface\THIRD-PARTY-NOTICES.txt') 2MB $ApprovedNoticesSha256
Assert-IntifaceDependencyNotices $notices.FullName

if ($Phase -ceq 'Import') {
    if (Test-Path -LiteralPath $work) { throw 'A pending review workspace already exists.' }
    [void][IO.Directory]::CreateDirectory($engineInput)
    [void][IO.Directory]::CreateDirectory($reviewInput)
    $gh = (Get-Command gh.exe -CommandType Application | Select-Object -First 1).Source
    if ([string]::IsNullOrWhiteSpace($env:GH_TOKEN)) { throw 'An Actions read token is required only for import.' }
    $run = (Call-Checked $gh @('api',"repos/$repository/actions/runs/$EngineRunId") | Out-String) |
        ConvertFrom-Json -AsHashtable -Depth 16
    if ([string]$run.id -cne $EngineRunId -or $run.event -cne 'workflow_dispatch' -or
        $run.conclusion -cne 'success' -or $run.status -cne 'completed' -or
        $run.repository.full_name -cne $repository -or $run.head_repository.full_name -cne $repository -or
        $run.path -cnotmatch '^\.github/workflows/windows-embedded-engine\.yml(?:@[A-Za-z0-9_./-]{1,180})?$' -or
        $run.head_sha -cnotmatch '^[a-f0-9]{40}$') { throw 'Not a successful official Engine workflow run.' }
    Call-Checked $gh @('run','download',$EngineRunId,'--repo',$repository,
        '--name',"embedded-engine-locked-candidate-$EngineRunId",'--dir',$engineInput) | Out-Null
    Call-Checked $gh @('run','download',$EngineRunId,'--repo',$repository,
        '--name',"embedded-engine-lock-review-$EngineRunId",'--dir',$reviewInput) | Out-Null
    [ordered]@{Id=$EngineRunId;SourceCommit=$run.head_sha;ReviewWorkflow='windows-embedded-engine.yml'} |
        ConvertTo-Json -Compress | Set-Content -LiteralPath $incomingRun -Encoding utf8
    'Imported the review artifacts from the exact selected run. No executable started.'
    return
}

if (![string]::IsNullOrWhiteSpace($env:GH_TOKEN) -or ![string]::IsNullOrWhiteSpace($env:GITHUB_TOKEN)) {
    throw 'Do not expose GitHub credentials to the package build.'
}
[void](Get-IntifaceDirectory $work)
$run = Read-BoundedJson $incomingRun 4KB
if ($run.Id -cne $EngineRunId -or $run.SourceCommit -cnotmatch '^[a-f0-9]{40}$' -or
    $run.ReviewWorkflow -cne 'windows-embedded-engine.yml') { throw 'Missing verified prior run receipt.' }
Assert-IntifaceChildren $engineInput @('PulseDeck-IntifaceEngine.exe','LICENSE-Buttplug.txt','candidate.json','REVIEW-ONLY.txt')
$engine = Exact-Ordinary (Join-Path $engineInput 'PulseDeck-IntifaceEngine.exe') 64MB $ApprovedEngineSha256
$descriptor = Read-BoundedJson (Join-Path $engineInput 'candidate.json') 8KB
$evidence = Exact-Ordinary (Join-Path $reviewInput 'license-evidence\review.json') 4MB $ApprovedEvidenceSha256
$report = Read-BoundedJson $evidence.FullName 4MB
$pins = Get-IntifacePins
$rustFork = Join-Path $root 'engine\embedded\rust-fork'
$provenance = Read-BoundedJson (Join-Path $rustFork 'approved-lock\provenance.json') 8KB
foreach ($bound in @($descriptor.source,$report.fork,$provenance)) {
    if ($bound.schema -ne 1 -or $bound.upstream -cne $pins.SourceCommit -or $bound.target -cne $pins.Target -or
        $bound.patchSha256 -ine $pins.PatchSha256 -or $bound.lockSha256 -ine $pins.CargoLockSha256 -or
        $bound.rustCommit -cne 'd080e7dff1b0fc54541545252818f8cccf995d05') {
        throw 'Engine source, reviewed audit, or lock provenance differs.'
    }
}
if ($descriptor.role -cne 'non-promoted-ci-candidate' -or $descriptor.authAbi -cne $pins.Abi -or
    $descriptor.version -cne $pins.EngineVersion -or $descriptor.executable -cne $engine.Name -or
    $descriptor.sha256 -ine $ApprovedEngineSha256 -or $descriptor.bytes -ne $engine.Length -or
    $descriptor.hardwareFreeOnly -ne $true -or $descriptor.redistributionNotApproved -ne $true -or
    $report.role -cne 'review-only' -or $report.hostedRunId -cne $EngineRunId -or
    $report.checkoutCommit -cne $run.SourceCommit -or $report.engineSha256 -ine $ApprovedEngineSha256 -or
    $report.engineBytes -ne $engine.Length -or $report.redistributionApproved -ne $false) {
    throw 'License evidence does not describe the approved Engine bytes from that run.'
}

$versionNodes = ([xml](Get-Content -Raw -LiteralPath (Join-Path $root 'app\PulseDeck.csproj'))).SelectNodes('/Project/PropertyGroup/Version')
if ($versionNodes.Count -ne 1 -or $versionNodes[0].InnerText -cne '0.1.0-alpha.9') {
    throw 'This bootstrap workflow is pinned to PulseDeck 0.1.0-alpha.9.'
}
$upstream = Get-IntifaceDirectory (Join-Path $root 'engine-ci-work\upstream')
if ([string](Call-Checked $git @('-C',$upstream,'rev-parse','--verify','HEAD')) -cne $pins.SourceCommit -or
    @(Call-Checked $git @('-C',$upstream,'status','--porcelain','--untracked-files=all')).Count -ne 0) {
    throw 'Expected a pristine pinned upstream checkout.'
}
$patch = Exact-Ordinary (Join-Path $rustFork 'pulsedeck-auth-stdin-v1.patch') 1MB $pins.PatchSha256
$lock = Exact-Ordinary (Join-Path $rustFork 'approved-lock\Cargo.lock') 2MB $pins.CargoLockSha256
Call-Checked $git @('-C',$upstream,'apply','--check',$patch.FullName) | Out-Null
Call-Checked $git @('-C',$upstream,'apply',$patch.FullName) | Out-Null
[IO.File]::Copy($lock.FullName, (Join-Path $upstream 'Cargo.lock'), $false)
$upstreamLicense = Get-IntifaceFile (Join-Path $upstream 'LICENSE') 64KB
$priorLicense = Get-IntifaceFile (Join-Path $engineInput 'LICENSE-Buttplug.txt') 64KB
if ((Get-FileHash -LiteralPath $upstreamLicense.FullName).Hash -cne
    (Get-FileHash -LiteralPath $priorLicense.FullName).Hash) { throw 'Upstream and reviewed Engine licenses differ.' }
$sealed = Join-IntifaceRelative $work 'sealed'
$sealArgs = @{
    UpstreamTree=$upstream; EngineExe=$engine.FullName; ApprovedEngineSha256=$ApprovedEngineSha256
    ApprovedCargoLockSha256=$pins.CargoLockSha256; DependencyNotices=$notices.FullName
    ApprovedNoticesSha256=$ApprovedNoticesSha256; OutputDirectory=$sealed
}
& "$PSScriptRoot\Seal-IntifaceBundle.ps1" @sealArgs
$sealDigest = (Get-FileHash -LiteralPath (Join-IntifaceRelative $sealed $pins.Manifest)).Hash
[void](Read-IntifaceSeal $sealed $sealDigest)

# Official Alpha.8 is used solely as a pinned source of tosu and shipped notices.
$baselineFilename = 'PulseDeck-0.1.0-alpha.8-win-x64.zip'
$baselineSha = 'A8F7130070D20230C71EBB14F3DD3C231C3C74AB95529FBB46A7E26C05393D74'
$baselineBytes = 111537846L
$baselineUri = [uri]"https://github.com/$repository/releases/download/v0.1.0-alpha.8/$baselineFilename"
$baseline = Join-Path $work $baselineFilename

function Save-OfficialBaseline([uri]$First,[string]$Destination,[long]$ExpectedBytes) {
    $handler = [Net.Http.HttpClientHandler]::new()
    $handler.AllowAutoRedirect = $false
    $handler.UseCookies = $false
    $client = [Net.Http.HttpClient]::new($handler)
    $client.Timeout = [Threading.Timeout]::InfiniteTimeSpan
    $deadline = [Threading.CancellationTokenSource]::new([TimeSpan]::FromMinutes(10))
    try {
        $url = $First
        for ($hop=0; $hop -lt 4; $hop++) {
            if ($url.Scheme -cne 'https' -or !$url.IsDefaultPort -or $url.UserInfo.Length -ne 0 -or
                $url.Fragment.Length -ne 0 -or ($url.AbsoluteUri -cne $First.AbsoluteUri -and
                $url.IdnHost -cne 'release-assets.githubusercontent.com')) { throw 'Unexpected release asset host.' }
            $response = $client.GetAsync($url,[Net.Http.HttpCompletionOption]::ResponseHeadersRead,
                $deadline.Token).GetAwaiter().GetResult()
            try {
                if ([int]$response.StatusCode -in 301,302,303,307,308 -and $response.Headers.Location) {
                    $url = [uri]::new($url, $response.Headers.Location)
                    continue
                }
                $declared = $response.Content.Headers.ContentLength
                if ([int]$response.StatusCode -ne 200 -or ($null -ne $declared -and $declared -ne $ExpectedBytes)) {
                    throw 'Unexpected official baseline response.'
                }
                $body = $response.Content.ReadAsStream($deadline.Token)
                try {
                    $out = [IO.FileStream]::new($Destination,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
                    try {
                        $buffer = [byte[]]::new(1MB)
                        $size = 0L
                        for (;;) {
                            $n = $body.ReadAsync($buffer,0,$buffer.Length,$deadline.Token).GetAwaiter().GetResult()
                            if ($n -eq 0) { break }
                            $size += $n
                            if ($size -gt $ExpectedBytes) { throw 'Official baseline exceeded pinned byte count.' }
                            $out.Write($buffer,0,$n)
                        }
                        if ($size -ne $ExpectedBytes) { throw 'Official baseline is incomplete.' }
                    } finally { $out.Dispose() }
                } finally { $body.Dispose() }
                return
            } finally { $response.Dispose() }
        }
        throw 'Too many official baseline redirects.'
    } finally { $deadline.Dispose(); $client.Dispose() }
}

Save-OfficialBaseline $baselineUri $baseline $baselineBytes
[void](Exact-Ordinary $baseline $baselineBytes $baselineSha)

# Prewarm the pinned SDK/runtime and managed dependencies from the official feed.
$env:NUGET_PACKAGES = Join-Path $work 'nuget-packages'
$env:NUGET_HTTP_CACHE_PATH = Join-Path $work 'nuget-http'
$env:NUGET_PLUGINS_CACHE_PATH = Join-Path $work 'nuget-plugins'
$env:NUGET_SCRATCH = Join-Path $work 'nuget-scratch'
$env:DOTNET_CLI_HOME = Join-Path $work 'dotnet-home'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = 'true'
$env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = 'false'
$env:TEMP = $env:TMP = Join-Path $work 'tools-temp'
foreach ($directory in @($env:NUGET_PACKAGES,$env:DOTNET_CLI_HOME,$env:TEMP)) {
    [void][IO.Directory]::CreateDirectory($directory)
}
$online = Join-Path $work 'nuget-official.config'
'<configuration><packageSources><clear/><add key="nuget.org" value="https://api.nuget.org/v3/index.json" /></packageSources></configuration>' |
    Set-Content -LiteralPath $online -Encoding utf8
'{"sdk":{"version":"10.0.203","rollForward":"disable","allowPrerelease":false}}' |
    Set-Content -LiteralPath (Join-Path $work 'global.json') -Encoding utf8

Push-Location $work
try {
    $dotnet = (Get-Command dotnet.exe -CommandType Application | Select-Object -First 1).Source
    if ([string](Call-Checked $dotnet @('--version')) -cne '10.0.203') { throw 'Unexpected hosted .NET SDK.' }
    $modeProperty = "-p:PulseDeckReleaseOtaEnabled=$($EnableReleaseOta.IsPresent.ToString().ToLowerInvariant())"
    $normalProperties = @($modeProperty,'-p:PulseDeckEnableEngineProbe=false','-p:PulseDeckOtaWpfFixture=false')
    $official = @('--configfile',$online,'--packages',$env:NUGET_PACKAGES,'--disable-build-servers')
    $appArgs = @('restore',(Join-Path $root 'app\PulseDeck.csproj'),'-r','win-x64','-p:SelfContained=true',
        '-p:RuntimeFrameworkVersion=10.0.7','-p:PublishSingleFile=true','-p:IncludeNativeLibrariesForSelfExtract=true',
        '-p:Configuration=Release','--artifacts-path',(Join-Path $work 'prewarm-app'))
    Call-Checked $dotnet ($appArgs + $official + $normalProperties) | Out-Host
    $validator = Join-Path $root 'updates\tool\ReleaseTool.csproj'
    $validatorBuild = Join-Path $work 'validator-build'
    Call-Checked $dotnet (@('restore',$validator,'-p:Configuration=Release','--artifacts-path',$validatorBuild) +
        $official + @('-p:PulseDeckReleaseOtaEnabled=false','-p:PulseDeckOtaWpfFixture=false')) | Out-Host

    $tag = "ci-alpha9-$($env:GITHUB_RUN_ID)-$($env:GITHUB_RUN_ATTEMPT)"
    $packArgs = @{
        InputZip=$baseline; Tag=$tag; WithOtaSource=$true; WithEmbeddedSource=$true
        EmbeddedSealDirectory=$sealed; EmbeddedSealManifestSha256=$sealDigest
        EnableReleaseOta=$EnableReleaseOta.IsPresent
    }
    & "$PSScriptRoot\Pack.ps1" @packArgs | Out-Null
    $packedFolder = Get-IntifaceDirectory (Join-Path (Join-Path $root 'release') $tag)
    $record = Read-BoundedJson (Join-Path $packedFolder 'package.json') 16KB
    $zip = Exact-Ordinary (Join-Path $packedFolder 'PulseDeck-0.1.0-alpha.9-win-x64.zip') 512MB $record.SHA256
    $inventory = Exact-Ordinary (Join-Path $packedFolder 'payload.csv') 1MB $record.PayloadSHA256
    if ($record.EmbeddedIntifaceManifestSHA256 -cne $sealDigest -or $record.EmbeddedIntifaceExeSHA256 -ine $ApprovedEngineSha256 -or
        $record.ReleaseOtaEnabled -ne $EnableReleaseOta.IsPresent -or $record.Bytes -ne $zip.Length) {
        throw 'Pack results disagree with the reviewed inputs.'
    }
    & "$PSScriptRoot\Pack.ps1" -VerifyOnly -InputZip $zip.FullName -EmbeddedSealDirectory $sealed -EmbeddedSealManifestSha256 $sealDigest |
        Out-Null

    # Validate actual archive layout with the client signer/parser code. The resulting
    # unsigned scratch manifest and the validator binary are never uploaded.
    Call-Checked $dotnet @('build',$validator,'-c','Release','--no-restore','--disable-build-servers',
        '--artifacts-path',$validatorBuild,'-p:PulseDeckReleaseOtaEnabled=false','-p:PulseDeckOtaWpfFixture=false') | Out-Host
    $validators = @(Get-ChildItem -LiteralPath (Join-Path $validatorBuild 'bin') -Filter 'ReleaseTool.dll' -File -Recurse)
    if ($validators.Count -ne 1) { throw 'Unexpected release parser build output.' }
    $validation = Join-IntifaceRelative $work 'archive-validation'
    [void][IO.Directory]::CreateDirectory($validation)
    [IO.File]::Copy($zip.FullName, (Join-Path $validation $zip.Name), $false)
    Call-Checked $dotnet @($validators[0].FullName,'prepare',$repository,'0.1.0-alpha.9',$validation) | Out-Host

    $output = Join-IntifaceRelative $work 'output'
    [void][IO.Directory]::CreateDirectory($output)
    [IO.File]::Copy($zip.FullName,(Join-Path $output $zip.Name),$false)
    [IO.File]::Copy($inventory.FullName,(Join-Path $output 'payload.csv'),$false)
    [ordered]@{
        Schema=1;Role='non-published-release-candidate';Commit=$ExpectedCommit;Version='0.1.0-alpha.9'
        File=$zip.Name;Bytes=$zip.Length;SHA256=$record.SHA256;LauncherSHA256=$record.ExeSHA256
        PayloadSHA256=$record.PayloadSHA256;InputAlpha8SHA256=$baselineSha
        EngineRunId=$EngineRunId;EngineRunCommit=$run.SourceCommit;EngineSHA256=$ApprovedEngineSha256.ToUpperInvariant()
        LicenseEvidenceSHA256=$ApprovedEvidenceSha256.ToUpperInvariant();NoticesSHA256=$ApprovedNoticesSha256.ToUpperInvariant()
        EngineSealSHA256=$sealDigest;ReleaseOtaEnabled=$EnableReleaseOta.IsPresent
        EngineProbe=$false;OtaFixture=$false;PortableArchiveValidated=$true
        Signed=$false;Published=$false
    } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $output 'candidate-review.json') -Encoding utf8
    [void](Exact-Ordinary (Join-Path $output $zip.Name) 512MB $record.SHA256)
    "Hosted candidate only: SHA-256 $($record.SHA256). Nothing signed or published."
} finally { Pop-Location }
