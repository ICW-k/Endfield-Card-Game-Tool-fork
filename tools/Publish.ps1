# SPDX-License-Identifier: AGPL-3.0-only
[CmdletBinding()]
param([string] $Iscc, [switch] $Versioned, [switch] $DirectoryOnly, [switch] $IncludeSearch, [switch] $IncludeMax, [string] $Python = 'python')
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'src/Endfield.CardGame/Endfield.CardGame.csproj'
$version = ([xml](Get-Content -LiteralPath $project -Raw -Encoding UTF8)).Project.PropertyGroup.Version
$outputName = if ($Versioned) { "portable-$version" } else { 'publish' }
$publish = Join-Path $root "artifacts/$outputName"
if (!(Test-Path -LiteralPath (Join-Path $root 'artifacts/Models/hyperdou.onnx'))) {
    & (Join-Path $PSScriptRoot 'PrepareModels.ps1') -Python $Python
}
# Publish to a clean staging directory. Never mix old DLLs or private files into a build.
$stage = Join-Path $root ('artifacts/stage-' + [Guid]::NewGuid().ToString('N'))
dotnet publish $project -c Release -r win-x64 --self-contained false -p:DebugType=None -p:DebugSymbols=false -o $stage
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }
Get-ChildItem -LiteralPath $stage -File -Filter '*.lib' | ForEach-Object { Remove-Item -LiteralPath $_.FullName }
foreach ($name in 'Endfield.CardGame.exe','Models/hyperdou.onnx','onnxruntime.dll','OpenCvSharpExtern.dll','LICENSE','THIRD-PARTY.md','licenses/HyperDou.txt') {
    if (!(Test-Path -LiteralPath (Join-Path $stage $name) -PathType Leaf)) { throw "Missing $name." }
}
# Optional DouZero-ADP/WP rollouts for the Tianyi search modes. The app falls back
# to the HyperDou prior when these files are absent, so they are not required.
if ($IncludeSearch) {
    foreach ($variant in 'douzero_ADP','douzero_WP') {
        $from = Join-Path $root "artifacts/Models/$variant"
        foreach ($role in 'landlord','landlord_up','landlord_down') {
            if (!(Test-Path -LiteralPath (Join-Path $from "$role.onnx") -PathType Leaf)) { throw "Missing $variant/$role.onnx for -IncludeSearch." }
        }
        $to = Join-Path $stage "Models/$variant"
        [void][IO.Directory]::CreateDirectory($to)
        Copy-Item -Path (Join-Path $from '*.onnx') -Destination $to
    }
}
# Optional HyperDou-Max runtime (Python package, Rust extension, PyTorch weights
# and the JSON sidecar). The app falls back to HyperDou-Net when it is absent.
if ($IncludeMax) {
    $from = Join-Path $root 'artifacts/Models/max'
    # max_sidecar.py has a single source of truth: app/max_sidecar. Sync it into
    # the model folder before staging so the deployed copy can never go stale.
    $sidecarSource = Join-Path $root 'max_sidecar/max_sidecar.py'
    if (!(Test-Path -LiteralPath $sidecarSource -PathType Leaf)) { throw 'Missing max_sidecar/max_sidecar.py.' }
    Copy-Item -LiteralPath $sidecarSource -Destination (Join-Path $from 'max_sidecar.py') -Force
    if ((Get-FileHash -LiteralPath $sidecarSource).Hash -ne (Get-FileHash -LiteralPath (Join-Path $from 'max_sidecar.py')).Hash) {
        throw 'max_sidecar.py sync failed.'
    }
    foreach ($name in 'max_sidecar.py','doudizhu_rs.pyd','hyperdou/__init__.py',
        'weights/hyperdou_net_v1.0_bf16.pt','weights/yomi_ftt_v1.0.pt','weights/search_value_v1.0.pt') {
        if (!(Test-Path -LiteralPath (Join-Path $from $name) -PathType Leaf)) { throw "Missing max/$name for -IncludeMax." }
    }
    $to = Join-Path $stage 'Models/max'
    foreach ($d in 'hyperdou','weights') { [void][IO.Directory]::CreateDirectory((Join-Path $to $d)) }
    Copy-Item -Path (Join-Path $from '*.py') -Destination $to
    Copy-Item -Path (Join-Path $from 'doudizhu_rs.pyd') -Destination $to
    # Never ship a user's python.txt: stage only the commented example and the setup script.
    $example = Join-Path $root 'max_sidecar/python.txt.example'
    if (!(Test-Path -LiteralPath $example -PathType Leaf)) { throw 'Missing max_sidecar/python.txt.example.' }
    Copy-Item -LiteralPath $example -Destination (Join-Path $to 'python.txt.example')
    Copy-Item -LiteralPath (Join-Path $root 'tools/Setup-MaxRuntime.ps1') -Destination (Join-Path $stage 'Setup-MaxRuntime.ps1')
    Copy-Item -Path (Join-Path $from 'hyperdou/*.py') -Destination (Join-Path $to 'hyperdou')
    Copy-Item -Path (Join-Path $from 'weights/*.pt') -Destination (Join-Path $to 'weights')
    if ((Get-FileHash -LiteralPath $sidecarSource).Hash -ne (Get-FileHash -LiteralPath (Join-Path $to 'max_sidecar.py')).Hash) {
        throw 'Staged max_sidecar.py does not match the source.'
    }
}
$files = @(Get-ChildItem -LiteralPath $stage -File -Recurse)
$onnxExpected = if ($IncludeSearch) { 7 } else { 1 }
if (@($files | Where-Object Extension -EQ '.onnx').Count -ne $onnxExpected -or
    ($files | Where-Object { $_.FullName -notlike '*\Models\max\*' -and
        $_.Name -match '^(coreclr|hostfxr|PresentationFramework|System.Private.CoreLib)\.dll$|\.(pdb|pt|ckpt|jsonl|mp4|lib)$' })) {
    throw 'Unexpected payload. Inspect the staging directory.'
}
if (!$DirectoryOnly) {
    if (!$Iscc) {
        $Iscc = @((Get-Command 'ISCC.exe' -ErrorAction SilentlyContinue).Source,
            "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
            (Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Inno Setup 6\ISCC.exe')) |
            Where-Object { $_ -and (Test-Path -LiteralPath $_) } | Select-Object -First 1
    }
    if (!$Iscc) { throw 'Set -Iscc to your Inno Setup 6 compiler, or use -DirectoryOnly.' }
    $translation = Join-Path $root 'artifacts/ref/ChineseSimplified.isl'
    if (!(Test-Path -LiteralPath $translation)) {
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($translation))
        $source = 'https://raw.githubusercontent.com/jrsoftware/issrc/d65fe00f2fbe05acad95cf810c3b28b5402853a4/Files/Languages/ChineseSimplified.isl'
        Invoke-WebRequest -Uri $source -OutFile "$translation.partial" -UseBasicParsing
        Move-Item -LiteralPath "$translation.partial" -Destination $translation
    }
    $script = Join-Path $root 'installer/Endfield.CardGame.iss'
    & $Iscc /Q "/DInputDir=$stage" "/DAppVersion=$version" $script
    if ($LASTEXITCODE -ne 0) { throw 'Inno Setup compilation failed.' }
    $setup = Get-Item -LiteralPath (Join-Path $root "artifacts/installer/Endfield-Card-Game-Tool-$version-win-x64.exe")
    Write-Host ("{0}  ({1:N2} MiB)" -f $setup.FullName, ($setup.Length/1MB))
}
if (Test-Path -LiteralPath $publish) {
    $old = Get-Item -LiteralPath $publish
    if (!$old.PSIsContainer -or $old.LinkType -or $old.FullName -ne [IO.Path]::GetFullPath($publish)) {
        throw "Unexpected output path: $publish"
    }
    if (Test-Path -LiteralPath (Join-Path $publish 'Endfield.CardGame.exe')) {
        Rename-Item -LiteralPath $old.FullName -NewName ('previous-' + [Guid]::NewGuid().ToString('N'))
    } elseif (Get-ChildItem -LiteralPath $publish -Force) {
        throw "An unrelated directory already exists: $publish"
    } else { Remove-Item -LiteralPath $publish }
}
Rename-Item -LiteralPath $stage -NewName $outputName
Write-Host ('{0}  ({1:N2} MiB)' -f $publish, (($files | Measure-Object Length -Sum).Sum/1MB))
