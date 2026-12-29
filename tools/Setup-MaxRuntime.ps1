# SPDX-License-Identifier: AGPL-3.0-only
<#
.SYNOPSIS
    为 HyperDou-Max 实验模式配置本机 Python 3.12 + PyTorch 运行时，并生成本机 Models/max/python.txt。

.DESCRIPTION
    只在本机读写 Models/max/python.txt（该文件已被 .gitignore 忽略，不会进入仓库或发布包）。
    脚本会依次探测：
      -PythonExe 参数 -> HYPERDOU_PYTHON 环境变量 -> 现有 Models/max/python.txt
      -> py -3.12 启动器 -> PATH 中的 python / python3
      -> Models/max/python/python.exe -> Models/max/.venv/Scripts/python.exe
    并用 `python -c "import torch"` 验证；成功后把绝对路径写入 Models/max/python.txt。

.PARAMETER CreateVenv
    没有可用解释器时，用 Python 3.12 在 Models/max/.venv 创建虚拟环境并安装 torch（CPU 版）。

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\Setup-MaxRuntime.ps1
    powershell -ExecutionPolicy Bypass -File .\Setup-MaxRuntime.ps1 -CreateVenv
#>
[CmdletBinding()]
param(
    [string] $PythonExe,
    [string] $MaxDir,
    [switch] $CreateVenv,
    [string] $TorchVersion = '2.7.0',
    [string] $TorchIndexUrl = 'https://download.pytorch.org/whl/cpu'
)

$ErrorActionPreference = 'Stop'

function Resolve-MaxDir {
    param([string] $Hint)
    $candidates = @()
    if ($Hint) { $candidates += $Hint }
    $candidates += (Join-Path $PSScriptRoot 'Models/max')
    $candidates += (Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts/Models/max')
    $candidates += (Join-Path (Split-Path -Parent $PSScriptRoot) 'Models/max')
    foreach ($c in $candidates) {
        if (Test-Path -LiteralPath (Join-Path $c 'max_sidecar.py') -PathType Leaf) {
            return (Resolve-Path -LiteralPath $c).Path
        }
    }
    throw '找不到 Models/max（需要包含 max_sidecar.py）。请把本脚本放在主程序目录，或用 -MaxDir 指定目录。'
}

function Test-Torch {
    param([string] $Exe)
    if (-not $Exe) { return $false }
    if (-not (Test-Path -LiteralPath $Exe -PathType Leaf)) { return $false }
    try {
        & $Exe -c 'import torch' 2>$null | Out-Null
        return ($LASTEXITCODE -eq 0)
    } catch {
        return $false
    }
}

function Get-PythonFromLauncher {
    param([string] $Version = '3.12')
    $py = Get-Command py -ErrorAction SilentlyContinue
    if (-not $py) { return $null }
    try {
        $out = & $py.Source "-$Version" -c 'import sys; print(sys.executable)' 2>$null
        if ($LASTEXITCODE -eq 0 -and $out) {
            $p = ($out | Select-Object -First 1).ToString().Trim()
            if (Test-Path -LiteralPath $p -PathType Leaf) { return $p }
        }
    } catch { }
    return $null
}

$max = Resolve-MaxDir $MaxDir
Write-Host "Models/max: $max"
$note = Join-Path $max 'python.txt'

$candidates = New-Object System.Collections.Generic.List[string]
if ($PythonExe) { $candidates.Add($PythonExe) }
if ($env:HYPERDOU_PYTHON) { $candidates.Add($env:HYPERDOU_PYTHON) }
if (Test-Path -LiteralPath $note -PathType Leaf) {
    $line = Get-Content -LiteralPath $note |
        ForEach-Object { $_.Trim() } |
        Where-Object { $_ -and -not $_.StartsWith('#') } |
        Select-Object -First 1
    if ($line) { $candidates.Add($line) }
}
$fromLauncher = Get-PythonFromLauncher '3.12'
if ($fromLauncher) { $candidates.Add($fromLauncher) }
foreach ($name in 'python', 'python3') {
    $cmd = Get-Command $name -ErrorAction SilentlyContinue
    if ($cmd -and $cmd.Source) { $candidates.Add($cmd.Source) }
}
$candidates.Add((Join-Path $max 'python\python.exe'))
$candidates.Add((Join-Path $max '.venv\Scripts\python.exe'))

$found = $null
foreach ($c in $candidates) {
    if (Test-Torch $c) {
        $found = (Resolve-Path -LiteralPath $c).Path
        break
    }
}

if (-not $found -and $CreateVenv) {
    $base = Get-PythonFromLauncher '3.12'
    if (-not $base) {
        foreach ($name in 'python', 'python3') {
            $cmd = Get-Command $name -ErrorAction SilentlyContinue
            if ($cmd -and $cmd.Source) {
                $ver = & $cmd.Source -c "import sys; print('%d.%d' % sys.version_info[:2])" 2>$null
                if ($LASTEXITCODE -eq 0 -and $ver -and $ver.Trim() -eq '3.12') { $base = $cmd.Source; break }
            }
        }
    }
    if (-not $base) {
        throw '未找到 Python 3.12。请先安装 Python 3.12 x64（python.org，勾选 py launcher），再重新运行本脚本。'
    }
    $venv = Join-Path $max '.venv'
    Write-Host "创建虚拟环境：$venv"
    & $base -m venv $venv
    if ($LASTEXITCODE -ne 0) { throw '创建虚拟环境失败。' }
    $venvPython = Join-Path $venv 'Scripts\python.exe'
    Write-Host "安装 torch==$TorchVersion（$TorchIndexUrl）..."
    & $venvPython -m pip install --upgrade pip | Out-Null
    & $venvPython -m pip install "torch==$TorchVersion" --index-url $TorchIndexUrl
    if ($LASTEXITCODE -ne 0) { throw '安装 torch 失败，请检查网络，或手动安装后在 python.txt 写入解释器路径。' }
    if (Test-Torch $venvPython) { $found = $venvPython }
}

if (-not $found) {
    Write-Host ''
    Write-Host '未找到带 torch 的 Python 3.12。可任选其一：' -ForegroundColor Yellow
    Write-Host '  1) 安装 Python 3.12 x64（https://www.python.org/downloads/），然后运行：'
    Write-Host '     powershell -ExecutionPolicy Bypass -File .\Setup-MaxRuntime.ps1 -CreateVenv'
    Write-Host '  2) 设置环境变量 HYPERDOU_PYTHON 指向已装 torch 的 python.exe'
    Write-Host '  3) 新建 Models\max\python.txt，写入一行 python.exe 绝对路径'
    Write-Host '未配置时 Max 模式不可用，应用会自动使用默认的 HyperDou-Net。'
    exit 1
}

[IO.File]::WriteAllText($note, $found + "`r`n", (New-Object System.Text.UTF8Encoding($false)))
Write-Host "已写入 $note"
Write-Host "解释器：$found"
& $found -c "import sys, torch; print('Python', sys.version.split()[0], '/ torch', torch.__version__)"
Write-Host 'Max 运行时已就绪。' -ForegroundColor Green
