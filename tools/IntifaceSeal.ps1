я╗┐# Windows GitHub-hosted CI only. No downloads, process launch, or runtime trust decisions.
Set-StrictMode -Version Latest

function Assert-IntifaceHostedCI {
    if (!$IsWindows -or ![Environment]::Is64BitProcess -or
        $env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
        [string]::IsNullOrWhiteSpace($env:RUNNER_TEMP)) {
        throw 'Embedded Intiface sealing is only supported on Windows GitHub-hosted CI.'
    }
}

function Get-IntifacePins {
    [pscustomobject]@{
        SourceCommit = '6d879ff831bcf175249c094ff7ada76b1dee7bc2'
        PatchSha256 = '05F1CA97F607A0D5E91CB069798F5BC2A30B923AA2352CC2E780AC61F667F06F'
        CargoLockSha256 = 'EB6915B8E3694DD239E2E98279B273E37FBBC74A7B7F14EB8F4C3F360624B2BD'
        Abi = 'pulsedeck-auth-stdin-v1'
        EngineVersion = '5.0.4'
        StockRuntimeSha256 = '06500F5B85D8534BAE845D83B231453B821B4F86EAECC461A34AF2C8407A93B7'
        UpstreamLicenseLfSha256 = '414538A0C5426B40A2BCDBA36F7D0FB75C8EB37ACD2697D744E3B78A74B4758E'
        Target = 'x86_64-pc-windows-gnullvm'
        Manifest = 'Info/intiface/engine.json'
        Runtime = 'engine/intiface/PulseDeck-IntifaceEngine.exe'
        License = 'Info/intiface/LICENSE.txt'
        DependencyNotices = 'Info/intiface/THIRD-PARTY-NOTICES.txt'
        ToolchainSha256 = '3A8A99A53BA23F48E8F9C41214E3170A97AEB1B0B7D9DD2EB4E2C514669A2797'
        StdlibCopyright = 'Info/intiface/COPYRIGHT-library.html'
        StdlibCopyrightSha256 = '626556344C12679D7CAB2C1AA2CE80DE01937B62C2C88C62F0650A469BE18799'
    }
}

function Get-IntifaceDirectory([string]$Path) {
    $directory = Get-Item -LiteralPath $Path -Force
    if (!$directory.PSIsContainer -or $directory.PSProvider.Name -cne 'FileSystem') {
        throw 'Expected an ordinary local CI directory.'
    }
    for ($parent = $directory; $null -ne $parent; $parent = $parent.Parent) {
        if ($parent.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Linked CI directory.' }
    }
    $directory.FullName
}

function Get-IntifaceFile([string]$Path, [long]$Maximum) {
    $file = Get-Item -LiteralPath $Path -Force
    if ($file.PSIsContainer -or $file.PSProvider.Name -cne 'FileSystem' -or
        ($file.Attributes -band ([IO.FileAttributes]::ReparsePoint -bor [IO.FileAttributes]::Device)) -or
        $file.Length -lt 1 -or $file.Length -gt $Maximum) { throw 'Bad Intiface input file or file length.' }
    [void](Get-IntifaceDirectory $file.DirectoryName)
    $file
}

function Join-IntifaceRelative([string]$Root, [string]$Relative) {
    if ($Relative -cnotmatch '^[A-Za-z0-9._/-]+$' -or
        @($Relative.Split('/') | Where-Object { $_ -in @('', '.', '..') }).Count -ne 0) {
        throw 'Unsafe Intiface archive path.'
    }
    $candidate = [IO.Path]::GetFullPath([IO.Path]::Combine($Root, $Relative.Replace('/', '\')))
    if (!$candidate.StartsWith(([IO.Path]::TrimEndingDirectorySeparator($Root) + '\'),
        [StringComparison]::OrdinalIgnoreCase)) { throw 'Intiface archive path escaped the output root.' }
    $candidate
}

function Assert-IntifaceKeys($Object, [string[]]$Keys) {
    if ($Object -isnot [Collections.IDictionary] -or $Object.Count -ne $Keys.Count) {
        throw 'Unexpected Intiface seal fields.'
    }
    foreach ($key in $Keys) {
        if ($key -cnotin @($Object.Keys)) { throw 'Unexpected Intiface seal fields.' }
    }
}

function Assert-IntifaceChildren([string]$Root, [string[]]$Expected) {
    $actual = @(Get-ChildItem -LiteralPath (Get-IntifaceDirectory $Root) -Force |
        ForEach-Object Name | Sort-Object -CaseSensitive)
    if (Compare-Object @($Expected | Sort-Object -CaseSensitive) $actual -CaseSensitive) {
        throw 'Unexpected file or directory in the sealed Intiface input.'
    }
}

function Test-IntifaceAmd64Image([string]$Path) {
    # PE header inspection only; this does not establish protocol ABI or linked dependencies.
    $file = Get-IntifaceFile $Path 64MB
    $s = [IO.File]::Open($file.FullName, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        $r = [IO.BinaryReader]::new($s, [Text.Encoding]::ASCII, $true)
        try {
            if ($s.Length -lt 256 -or $r.ReadUInt16() -ne 0x5A4D) { throw 'Invalid engine DOS header.' }
            $s.Position = 0x3c
            $offset = $r.ReadUInt32()
            if ($offset -lt 64 -or $offset -gt 1MB -or $offset + 26 -gt $s.Length) { throw 'Invalid engine PE offset.' }
            $s.Position = $offset
            if ($r.ReadUInt32() -ne 0x4550 -or $r.ReadUInt16() -ne 0x8664) { throw 'Engine is not PE AMD64.' }
            $s.Position = $offset + 20
            $optionalLength = $r.ReadUInt16()
            $characteristics = $r.ReadUInt16()
            if ($optionalLength -lt 112 -or $offset + 24 + $optionalLength -gt $s.Length -or
                ($characteristics -band 2) -eq 0 -or ($characteristics -band 0x2000) -ne 0 -or
                $r.ReadUInt16() -ne 0x20b) { throw 'Engine is not a PE32+ executable.' }
        } finally { $r.Dispose() }
    } finally { $s.Dispose() }
}

function Assert-IntifaceUpstreamLicense([string]$Path) {
    $file = Get-IntifaceFile $Path 64KB
    $utf8 = [Text.UTF8Encoding]::new($false,$true)
    $text = $utf8.GetString([IO.File]::ReadAllBytes($file.FullName))
    $normalized = $text.Replace(([string][char]13 + [char]10), [string][char]10)
    $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($utf8.GetBytes($normalized)))
    if ($digest -cne (Get-IntifacePins).UpstreamLicenseLfSha256) {
        throw 'Official Intiface license was changed or omitted.'
    }
}

function Assert-IntifaceDependencyNotices([string]$Path) {
    $file = Get-IntifaceFile $Path 2MB
    $noticeText = [Text.UTF8Encoding]::new($false,$true).GetString([IO.File]::ReadAllBytes($file.FullName))
    if ([string]::IsNullOrWhiteSpace($noticeText.TrimStart([char]0xFEFF)) -or
        $noticeText -match '[\x00-\x08\x0B\x0C\x0E-\x1F\x7F]' -or
        $noticeText -match '(?i)\b[A-Z]:[\\/](?:Users|a|agent|actions-runner)[\\/]') {
        throw 'Expected reviewed UTF-8 dependency notice text without private or CI paths.'
    }
}

function Assert-IntifaceStdlibCopyright([string]$Path) {
    $file = Get-IntifaceFile $Path 2MB
    if ((Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash -cne (Get-IntifacePins).StdlibCopyrightSha256) {
        throw 'The packaged Rust standard library copyright file differs from the pinned toolchain.'
    }
}

function Read-IntifaceSeal([string]$Directory, [string]$ExpectedManifestSha256) {
    Assert-IntifaceHostedCI
    if ($ExpectedManifestSha256 -cnotmatch '^[A-Fa-f0-9]{64}$') { throw 'Supply the approved Intiface manifest SHA-256.' }
    $ExpectedManifestSha256 = $ExpectedManifestSha256.ToUpperInvariant()
    $root = Get-IntifaceDirectory $Directory
    $pins = Get-IntifacePins
    Assert-IntifaceChildren $root @('engine','Info')
    Assert-IntifaceChildren (Join-Path $root 'engine') @('intiface')
    Assert-IntifaceChildren (Join-Path $root 'engine\intiface') @('PulseDeck-IntifaceEngine.exe')
    Assert-IntifaceChildren (Join-Path $root 'Info') @('intiface')
    Assert-IntifaceChildren (Join-Path $root 'Info\intiface') @('engine.json','LICENSE.txt','THIRD-PARTY-NOTICES.txt','COPYRIGHT-library.html')
    $manifest = Get-IntifaceFile (Join-IntifaceRelative $root $pins.Manifest) 8KB
    $bytes = [IO.File]::ReadAllBytes($manifest.FullName)
    $observed = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes))
    if ($observed -cne $ExpectedManifestSha256) { throw 'Intiface manifest SHA-256 mismatch.' }
    $json = [Text.UTF8Encoding]::new($false,$true).GetString($bytes) | ConvertFrom-Json -AsHashtable -Depth 6
    Assert-IntifaceKeys $json @('Schema','SourceCommit','PatchSha256','CargoLockSha256','Abi','EngineVersion','Target','ToolchainSha256','Files')
    if (($json.Schema -isnot [long] -and $json.Schema -isnot [int]) -or $json.Schema -cne 2 -or $json.SourceCommit -cne $pins.SourceCommit -or
        $json.PatchSha256 -cne $pins.PatchSha256 -or $json.Abi -cne $pins.Abi -or
        $json.EngineVersion -cne $pins.EngineVersion -or $json.Target -cne $pins.Target -or $json.ToolchainSha256 -cne $pins.ToolchainSha256 -or
        $json.CargoLockSha256 -isnot [string] -or $json.CargoLockSha256 -cne $pins.CargoLockSha256 -or
        $json.Files -isnot [Array] -or $json.Files.Count -ne 4) { throw 'Unapproved Intiface engine identity.' }
    $limits = [ordered]@{}
    $limits.Add($pins.Runtime,64MB)
    $limits.Add($pins.License,64KB)
    $limits.Add($pins.DependencyNotices,2MB)
    $limits.Add($pins.StdlibCopyright,2MB)
    $expectedOrder = @($limits.Keys)
    $files = @(
        for ($i=0; $i -lt $expectedOrder.Count; $i++) {
            $entry = $json.Files[$i]
            Assert-IntifaceKeys $entry @('Path','Bytes','Sha256')
            $relative = $expectedOrder[$i]
            if ($entry.Path -cne $relative -or ($entry.Bytes -isnot [long] -and $entry.Bytes -isnot [int]) -or
                $entry.Sha256 -isnot [string] -or $entry.Sha256 -cnotmatch '^[A-F0-9]{64}$') {
                throw 'Invalid sealed Intiface file entry.'
            }
            $file = Get-IntifaceFile (Join-IntifaceRelative $root $relative) $limits[$relative]
            if ($file.Length -ne $entry.Bytes -or (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash -cne $entry.Sha256) {
                throw 'Sealed Intiface file bytes differ.'
            }
            [pscustomobject]@{Path=$relative; Bytes=[long]$entry.Bytes; Sha256=$entry.Sha256; Source=$file.FullName}
        }
        [pscustomobject]@{Path=$pins.Manifest; Bytes=[long]$manifest.Length; Sha256=$observed; Source=$manifest.FullName}
    )
    if ($files[0].Sha256 -ceq $pins.StockRuntimeSha256) { throw 'Official unmodified Engine is not the authenticated fork.' }
    Test-IntifaceAmd64Image $files[0].Source
    Assert-IntifaceUpstreamLicense $files[1].Source
    Assert-IntifaceDependencyNotices $files[2].Source
    Assert-IntifaceStdlibCopyright $files[3].Source
    [pscustomobject]@{Files=$files; EngineSha256=$files[0].Sha256; EngineBytes=$files[0].Bytes; ManifestSha256=$observed}
}
