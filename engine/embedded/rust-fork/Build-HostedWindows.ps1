[CmdletBinding()]
param(
    [ValidateSet('review', 'locked')][string]$Mode = 'review',
    [switch]$ReviewCompile,
    [switch]$LicenseEvidence
)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_OS -ne 'Windows' -or
    $env:RUNNER_ARCH -ne 'X64' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or
    $env:GITHUB_EVENT_NAME -ne 'workflow_dispatch') {
    throw 'Embedded Engine build is restricted to a manually dispatched, GitHub-hosted Windows x64 runner.'
}
if ($LicenseEvidence -and $Mode -ne 'locked') {
    throw 'License evidence requires the already reviewed locked Engine build.'
}
$root = [IO.Path]::GetFullPath($env:GITHUB_WORKSPACE)
$source = Join-Path $root 'engine-ci-work/upstream'
$review = Join-Path $root 'engine-ci-output/review'
$candidate = Join-Path $root 'engine-ci-output/locked-candidate'
[IO.Directory]::CreateDirectory($review) | Out-Null
$patch = Join-Path $PSScriptRoot 'pulsedeck-auth-stdin-v1.patch'
$approved = Join-Path $PSScriptRoot 'approved-lock'
$sourcePin = '6d879ff831bcf175249c094ff7ada76b1dee7bc2'
$patchPin = '05f1ca97f607a0d5e91cb069798f5bc2a30b923aa2352cc2e780ac61f667f06f'
$publishedCrate = '95f94ff6ed6d4ce3bd4dcf50429420f2ea839957e93978c83b30036e3be13c56'
$compilerPin = 'd080e7dff1b0fc54541545252818f8cccf995d05'
$toolchain = 'nightly-2026-09-28'
$target = 'x86_64-pc-windows-msvc'
$env:CARGO_HOME = Join-Path $env:RUNNER_TEMP 'pulsedeck-cargo'
$env:CARGO_TARGET_DIR = Join-Path $env:RUNNER_TEMP 'pulsedeck-engine-target'
$env:CARGO_REGISTRIES_CRATES_IO_PROTOCOL = 'sparse'
$env:CARGO_RESOLVER_INCOMPATIBLE_RUST_VERSIONS = 'fallback'
$env:RUSTFLAGS = '-C target-feature=+crt-static'
$env:VERGEN_IDEMPOTENT = '1'
$utf8 = [Text.UTF8Encoding]::new($false)
$PSNativeCommandUseErrorActionPreference = $false

function Checked([string]$exe, [string[]]$native) {
    $result = & $exe @native
    if ($LASTEXITCODE -ne 0) { throw "$exe failed (exit $LASTEXITCODE)." }
    return $result
}
function RequireHash([string]$path, [string]$expected) {
    if ($expected -notmatch '\A[0-9a-f]{64}\z' -or
        (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant() -ne $expected) {
        throw 'A required pinned input failed SHA-256 verification.'
    }
}
function WritePlain([string]$path, [string[]]$lines) {
    [IO.File]::WriteAllText($path, ($lines -join [char]10) + [char]10, $utf8)
}

$sha = (Checked 'git' @('-C',$source,'rev-parse','HEAD')).Trim()
if ($sha -ne $sourcePin) { throw 'Official Buttplug commit did not match the pin.' }
$dirty = Checked 'git' @('-C',$source,'status','--porcelain','--untracked-files=no')
if ($dirty) { throw 'Upstream checkout was not pristine.' }
RequireHash $patch $patchPin
Checked 'git' @('-C',$source,'apply','--check',$patch) | Out-Null
Checked 'git' @('-C',$source,'apply',$patch) | Out-Null

# Raw build messages contain paths and build-script environment data. Only the
# sanitized evidence collector output goes under the review artifact.
$evidenceBuild = Join-Path $env:RUNNER_TEMP 'pulsedeck-release-build.jsonl'
$evidenceGraph = Join-Path $env:RUNNER_TEMP 'pulsedeck-release-normal.txt'
if ($LicenseEvidence -and ((Test-Path -LiteralPath $evidenceBuild) -or
    (Test-Path -LiteralPath $evidenceGraph))) { throw 'License evidence inputs must be new.' }

WritePlain (Join-Path $review 'run-inputs.txt') @(
    "mode=$Mode", "pulse_deck_commit=$($env:GITHUB_SHA)", "upstream_commit=$sourcePin",
    "patch_sha256=$patchPin", "published_seed_crate_sha256=$publishedCrate",
    "rust_toolchain=$toolchain", "rust_commit=$compilerPin", "rust_target=$target", "rustflags=$($env:RUSTFLAGS)",
    "backend=pulsedeck-auth-stdin-v1", 'ble_enabled=false', 'not_a_release=true',
    "license_evidence=$($LicenseEvidence.IsPresent.ToString().ToLowerInvariant())"
)

Checked 'rustup' @('toolchain','install',$toolchain,'--profile','minimal') | Out-Host
$compiler = @(Checked 'rustc' @("+$toolchain",'-Vv'))
if ($compiler -notcontains "commit-hash: $compilerPin" -or $compiler -notcontains "host: $target") {
    throw 'Rust compiler commit or target did not match the verified nightly.'
}
WritePlain (Join-Path $review 'compiler.txt') @($compiler + (Checked 'cargo' @("+$toolchain",'-V')))
Checked 'cmake' @('--version') | Out-Host

Push-Location $source
try {
    $lock = Join-Path $source 'Cargo.lock'
    if ($Mode -eq 'review') {
        if (Test-Path -LiteralPath $lock) { throw 'Unexpected upstream workspace lock in bootstrap.' }
        $seedFile = Join-Path $env:RUNNER_TEMP 'intiface-engine-5.0.4.crate'
        $seedUri = 'https://static.crates.io/crates/intiface-engine/intiface-engine-5.0.4.crate'
        Invoke-WebRequest -UseBasicParsing -Uri $seedUri -TimeoutSec 30 -MaximumRedirection 0 -OutFile $seedFile
        RequireHash $seedFile $publishedCrate
        $expectedSeed = 'intiface-engine-5.0.4/Cargo.lock'
        $entryList = Checked 'tar.exe' @('-tf',$seedFile)
        if (@($entryList | Where-Object { $_ -eq $expectedSeed }).Count -ne 1) {
            throw 'The verified crate did not contain exactly one published Cargo.lock.'
        }
        $seed = Checked 'tar.exe' @('-xOf',$seedFile,$expectedSeed)
        WritePlain (Join-Path $review 'published-crate-Cargo.lock') @($seed)
        WritePlain $lock @($seed)
        # Do not use generate-lockfile here: adapt the known registry selections.
        $resolve = Checked 'cargo' @("+$toolchain",'tree','--target',$target,'-p','intiface-engine','-e','normal,build')
        WritePlain (Join-Path $review 'bootstrap-resolved-tree.txt') @($resolve)
    } else {
        $reviewedLock = Join-Path $approved 'Cargo.lock'
        $reviewedPins = Join-Path $approved 'provenance.json'
        if (!(Test-Path -LiteralPath $reviewedLock -PathType Leaf) -or
            !(Test-Path -LiteralPath $reviewedPins -PathType Leaf)) {
            throw 'Locked build requires committed, reviewed approved-lock/Cargo.lock and provenance.json.'
        }
        $pin = Get-Content -LiteralPath $reviewedPins -Raw | ConvertFrom-Json
        if ($pin.schema -ne 1 -or $pin.upstream -ne $sourcePin -or $pin.patchSha256 -ne $patchPin -or
            $pin.rustCommit -ne $compilerPin -or $pin.target -ne $target) {
            throw 'Reviewed dependency provenance does not match the source, patch, or compiler.'
        }
        RequireHash $reviewedLock $pin.lockSha256
        Copy-Item -LiteralPath $reviewedLock -Destination $lock
    }

    $lockBody = Get-Content -LiteralPath $lock -Raw
    foreach ($match in [regex]::Matches($lockBody, '(?m)^source = "([^"]+)"\r?$')) {
        if ($match.Groups[1].Value -ne 'registry+https://github.com/rust-lang/crates.io-index') {
            throw 'Dependency lock contains an unexpected registry or an unapproved remote source.'
        }
    }
    if ($lockBody -notmatch '(?m)^name = "intiface-engine"\r?$' -or
        $lockBody -notmatch '(?m)^name = "tokio-tungstenite"\r?\nversion = "0\.30\.0"\r?$' -or
        $lockBody -notmatch '(?m)^name = "zeroize"\r?\nversion = "1\.9\.1"\r?$') {
        throw 'Dependency graph did not resolve the reviewed Engine/WS/auth dependencies.'
    }
    $lockSha = (Get-FileHash -LiteralPath $lock -Algorithm SHA256).Hash.ToLowerInvariant()
    Copy-Item -LiteralPath $lock -Destination (Join-Path $review 'workspace-Cargo.lock')
    $provenance = [ordered]@{
        schema = 1; upstream = $sourcePin; patchSha256 = $patchPin
        rustCommit = $compilerPin; target = $target; lockSha256 = $lockSha
    }
    WritePlain (Join-Path $review 'provenance-proposed.json') @(ConvertTo-Json -InputObject $provenance)
    $tree = Checked 'cargo' @("+$toolchain",'tree','--locked','--target',$target,'-p','intiface-engine','-e','normal,build')
    WritePlain (Join-Path $review 'locked-engine-tree.txt') @($tree)
    # The entire upstream workspace may retain unrelated SDL members in Cargo.lock.
    # Require SDL to be absent in the Windows Engine's actual link/build graph.
    if (($tree -join [char]10) -match '(?im)\b(?:buttplug_server_hwmgr_sdl_gamepad|sdl3(?:[-_][\w-]+)?) v\d') {
        throw 'SDL gamepad/native code leaked into the Windows Engine dependency graph.'
    }

    if ($Mode -eq 'review' -and !$ReviewCompile) { return }
    # This targeted test has no socket or device I/O; no other Rust tests run here.
    Checked 'cargo' @("+$toolchain",'test','--locked','--target',$target,'-p',
        'buttplug_transport_websocket_tungstenite','--lib','pulsedeck_preupgrade_policy_without_io') | Out-Host
    Checked 'cargo' @("+$toolchain",'test','--locked','--target',$target,'-p','intiface-engine',
        '--lib','pulsedeck_sdl_is_never_registered_and_flag_is_refused') | Out-Host
    if ($LicenseEvidence) {
        $map = Join-Path $env:RUNNER_TEMP 'pulsedeck-link-review.map'
        $rsp = Join-Path $env:RUNNER_TEMP 'pulsedeck-link-review.rsp'
        if ((Test-Path -LiteralPath $map) -or (Test-Path -LiteralPath $rsp)) {
            throw 'Unexpected pre-existing reviewer linker evidence.'
        }
        $releaseJson = @(Checked 'cargo' @("+$toolchain",'rustc','--locked','--release','-p',
            'intiface-engine','--bin','intiface-engine','--target',$target,'--message-format=json',
            '--','-C',"link-arg=/MAP:$map",'-C',"link-arg=/LINKREPROFULLPATHRSP:$rsp"))
        if (!(Test-Path -LiteralPath $map -PathType Leaf) -or !(Test-Path -LiteralPath $rsp -PathType Leaf)) {
            throw 'The linker did not emit both requested evidence files.'
        }
        WritePlain $evidenceBuild $releaseJson
        $runtimeGraph = @(Checked 'cargo' @("+$toolchain",'tree','--locked','--offline','--target',$target,
            '-p','intiface-engine','-e','normal,no-proc-macro','--prefix','none','--charset','ascii'))
        WritePlain $evidenceGraph $runtimeGraph
    } else {
        Checked 'cargo' @("+$toolchain",'build','--locked','--release','-p','intiface-engine','--target',$target) | Out-Host
    }
    RequireHash $lock $lockSha
    $exe = Join-Path $env:CARGO_TARGET_DIR "$target/release/intiface-engine.exe"

    # Version and no-auth downgrade probes only, never start a radio manager.
    if ((Checked $exe @('--pulsedeck-auth-version')) -ne 'pulsedeck-auth-stdin-v1' -or
        (Checked $exe @('--server-version')) -ne '5.0.4') {
        throw 'Wrong Engine version or missing authenticated fork ABI.'
    }
    & $exe 2> (Join-Path $review 'unauthenticated-launch-refused.txt')
    if ($LASTEXITCODE -eq 0) { throw 'Fork accepted an unauthenticated invocation.' }

    # Must reject the SDL flag during validation, before reading stdin or binding.
    # No BLE flag and no credentials are ever passed in these hosted probes.
    $sdlDenial = Join-Path $review 'sdl-flag-refused.txt'
    & $exe --pulsedeck-auth-stdin --websocket-listen-address 127.0.0.1:0 --max-ping-time 2000 --use-sdl-gamepad 2> $sdlDenial
    if ($LASTEXITCODE -eq 0 -or (Get-Content -LiteralPath $sdlDenial -Raw) -notmatch 'Invalid options for authenticated PulseDeck mode') {
        throw 'SDL flag was not explicitly refused before startup.'
    }

    $vswhere = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Microsoft Visual Studio/Installer/vswhere.exe'
    $msvcRoot = Checked $vswhere @('-latest','-products','*','-requires',
        'Microsoft.VisualStudio.Component.VC.Tools.x86.x64','-property','installationPath')
    $msvcVersion = (Get-Content -LiteralPath (Join-Path $msvcRoot 'VC/Auxiliary/Build/Microsoft.VCToolsVersion.default.txt') -Raw).Trim()
    $dumpbin = Join-Path $msvcRoot "VC/Tools/MSVC/$msvcVersion/bin/Hostx64/x64/dumpbin.exe"
    $imports = Checked $dumpbin @('/DEPENDENTS',$exe)
    WritePlain (Join-Path $review 'windows-dependents.txt') @($imports)
    if (($imports -join [char]10) -match '(?im)^\s*(vcruntime\d+[^.\r\n]*|msvcp\d+[^.\r\n]*|concrt\d+[^.\r\n]*|sdl3[^.\r\n]*)\.dll\s*$') {
        throw 'Standalone runtime links a DLL requiring separately installed redistributables or SDL.'
    }

    if ($Mode -eq 'review') { return } # never transfer a bootstrap executable
    [IO.Directory]::CreateDirectory($candidate) | Out-Null
    $dest = Join-Path $candidate 'PulseDeck-IntifaceEngine.exe'
    Copy-Item -LiteralPath $exe -Destination $dest
    Copy-Item -LiteralPath (Join-Path $source 'LICENSE') -Destination (Join-Path $candidate 'LICENSE-Buttplug.txt')
    $exeSha = (Get-FileHash -LiteralPath $dest -Algorithm SHA256).Hash.ToLowerInvariant()
    $descriptor = [ordered]@{
        schema = 1; role = 'non-promoted-ci-candidate'; version = '5.0.4'
        authAbi = 'pulsedeck-auth-stdin-v1'; executable = 'PulseDeck-IntifaceEngine.exe'; sha256 = $exeSha
        bytes = (Get-Item -LiteralPath $dest).Length; source = $provenance
        hardwareFreeOnly = $true; redistributionNotApproved = $true
    }
    WritePlain (Join-Path $candidate 'candidate.json') @(ConvertTo-Json -InputObject $descriptor -Depth 4)
    WritePlain (Join-Path $candidate 'REVIEW-ONLY.txt') @(
        'Not a public distribution or runtime pin. Hosted tests used no Bluetooth.',
        'Before release: audit dependency notices, run authenticated hardware-free integration,',
        'and approve the exact artifact hash independently. Do not fetch it from the product at runtime.'
    )
    if ($LicenseEvidence) {
        # The Windows runner already has Python 3.11+; never install packages.
        # Run after producing the exact candidate descriptor and PE import evidence.
        Checked 'python.exe' @('-I','-B',(Join-Path $root 'tools/Collect-IntifaceLicenseEvidence.py')) | Out-Host
    }
}
finally { Pop-Location }
