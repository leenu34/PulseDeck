я╗┐#requires -Version 7.2
<#
.SYNOPSIS
  Seal the reviewed authenticated Intiface Windows x64 build for package CI.
.NOTES
  GitHub-hosted CI only. This copies and hashes files but does not execute the
  engine, compile code, fetch dependencies, sign, or publish anything.
  The input hashes must come from an already reviewed locked build and notice audit.
  The fork ABI, import audit, and integration tests are separate required gates.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$UpstreamTree,
    [Parameter(Mandatory)][string]$EngineExe,
    [Parameter(Mandatory)][ValidatePattern('^[A-F0-9]{64}$')][string]$ApprovedEngineSha256,
    [Parameter(Mandatory)][ValidatePattern('^[A-F0-9]{64}$')][string]$ApprovedCargoLockSha256,
    [Parameter(Mandatory)][string]$DependencyNotices,
    [Parameter(Mandatory)][ValidatePattern('^[A-F0-9]{64}$')][string]$ApprovedNoticesSha256,
    [Parameter(Mandatory)][string]$StdlibCopyright,
    [Parameter(Mandatory)][string]$OutputDirectory
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\IntifaceSeal.ps1"
Assert-IntifaceHostedCI
$pins = Get-IntifacePins
$ApprovedEngineSha256 = $ApprovedEngineSha256.ToUpperInvariant()
$ApprovedCargoLockSha256 = $ApprovedCargoLockSha256.ToUpperInvariant()
$ApprovedNoticesSha256 = $ApprovedNoticesSha256.ToUpperInvariant()
if ($ApprovedCargoLockSha256 -cne $pins.CargoLockSha256) {
    throw 'The supplied lock digest does not match the reviewed Windows fork lock.'
}

$runner = Get-IntifaceDirectory $env:RUNNER_TEMP
$out = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($OutputDirectory))
if (!$out.StartsWith(([IO.Path]::TrimEndingDirectorySeparator($runner) + '\'),
        [StringComparison]::OrdinalIgnoreCase) -or (Test-Path -LiteralPath $out)) {
    throw 'Seal output must be a new directory below RUNNER_TEMP.'
}
[void](Get-IntifaceDirectory ([IO.Path]::GetDirectoryName($out)))

$tree = Get-IntifaceDirectory $UpstreamTree
$engine = Get-IntifaceFile $EngineExe 64MB
$lock = Get-IntifaceFile (Join-Path $tree 'Cargo.lock') 2MB
$license = Get-IntifaceFile (Join-Path $tree 'LICENSE') 64KB
$notices = Get-IntifaceFile $DependencyNotices 2MB
$copyright = Get-IntifaceFile $StdlibCopyright 2MB
Assert-IntifaceStdlibCopyright $copyright.FullName
$repo = Split-Path -Parent $PSScriptRoot
$patch = Get-IntifaceFile (Join-Path $repo 'engine\embedded\rust-fork\pulsedeck-auth-stdin-v1.patch') 1MB
foreach ($pair in @(
    @{File=$engine;Sha=$ApprovedEngineSha256},
    @{File=$lock;Sha=$ApprovedCargoLockSha256},
    @{File=$notices;Sha=$ApprovedNoticesSha256},
    @{File=$patch;Sha=$pins.PatchSha256}
)) {
    if ((Get-FileHash -LiteralPath $pair.File.FullName -Algorithm SHA256).Hash -cne $pair.Sha) {
        throw 'A reviewed engine, lock, patch, or dependency notice digest did not match.'
    }
}
if ($ApprovedEngineSha256 -ceq $pins.StockRuntimeSha256) {
    throw 'The upstream unmodified executable cannot be shipped as the authenticated fork.'
}
Assert-IntifaceUpstreamLicense $license.FullName
Test-IntifaceAmd64Image $engine.FullName

# Checked-out official source, not a pasted notice or mutable branch name.
$git = (Get-Command git.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
$commit = & $git -C $tree rev-parse --verify HEAD
if ($LASTEXITCODE -or $commit -cne $pins.SourceCommit) { throw 'Unexpected upstream commit.' }
& $git -C $tree diff --no-ext-diff --quiet HEAD -- LICENSE
if ($LASTEXITCODE) { throw 'The upstream LICENSE is modified.' }
# Read-only consistency check; the CI build still establishes that this exact patch and lock built the EXE.
& $git -C $tree apply --reverse --check $patch.FullName
if ($LASTEXITCODE) { throw 'The expected fork patch is not applied in the build tree.' }

# Audited full notices are bound by their digest; format checks do not certify license coverage.
# Use the reachable locked Windows build graph, not unrelated workspace members.
Assert-IntifaceDependencyNotices $notices.FullName
[void][IO.Directory]::CreateDirectory((Join-IntifaceRelative $out 'engine/intiface'))
[void][IO.Directory]::CreateDirectory((Join-IntifaceRelative $out 'Info/intiface'))
$files = @(
    foreach ($pair in @(
        @{File=$engine;Relative=$pins.Runtime},
        @{File=$license;Relative=$pins.License},
        @{File=$notices;Relative=$pins.DependencyNotices},
        @{File=$copyright;Relative=$pins.StdlibCopyright}
    )) {
        $dst = Join-IntifaceRelative $out $pair.Relative
        [IO.File]::Copy($pair.File.FullName,$dst,$false)
        [ordered]@{
            Path=$pair.Relative
            Bytes=(Get-Item -LiteralPath $dst).Length
            Sha256=(Get-FileHash -LiteralPath $dst -Algorithm SHA256).Hash
        }
    }
)
if ($files[0].Sha256 -cne $ApprovedEngineSha256 -or $files[2].Sha256 -cne $ApprovedNoticesSha256 -or $files[3].Sha256 -cne $pins.StdlibCopyrightSha256) {
    throw 'A reviewed engine or notice changed during staging.'
}
$json = [ordered]@{
    Schema=2
    SourceCommit=$pins.SourceCommit
    PatchSha256=$pins.PatchSha256
    CargoLockSha256=$pins.CargoLockSha256
    Abi=$pins.Abi
    EngineVersion=$pins.EngineVersion
    Target=$pins.Target
    ToolchainSha256=$pins.ToolchainSha256
    Files=$files
}
$manifest = Join-IntifaceRelative $out $pins.Manifest
$bytes = [Text.UTF8Encoding]::new($false).GetBytes(($json | ConvertTo-Json -Depth 5 -Compress))
$s = [IO.FileStream]::new($manifest,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
try { $s.Write($bytes,0,$bytes.Length); $s.Flush($true) } finally { $s.Dispose() }
$hash = (Get-FileHash -LiteralPath $manifest -Algorithm SHA256).Hash
$seal = Read-IntifaceSeal $out $hash
# CI can pass these outputs to Pack. The runtime trusts its compiled EXE pin, not this file.
if (![string]::IsNullOrWhiteSpace($env:GITHUB_OUTPUT)) {
    @("intiface_manifest_sha256=$($seal.ManifestSha256)",
      "intiface_engine_sha256=$($seal.EngineSha256)",
      "intiface_engine_bytes=$($seal.EngineBytes)") | Add-Content -LiteralPath $env:GITHUB_OUTPUT -Encoding utf8
}
"Intiface seal manifest SHA-256: $($seal.ManifestSha256)"
"Intiface engine: $($seal.EngineBytes) bytes, SHA-256 $($seal.EngineSha256)"
