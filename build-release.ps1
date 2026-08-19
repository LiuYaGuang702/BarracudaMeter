param([string]$Configuration = "Release")

$ErrorActionPreference = "Stop"
$projectRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$projectFile = Join-Path $projectRoot "BarracudaMeter.csproj"
$msbuild = "C:\Windows\Microsoft.NET\Framework\v4.0.30319\MSBuild.exe"
$targetingPack = "C:\Program Files (x86)\Reference Assemblies\Microsoft\Framework\.NETFramework\v4.8\RedistList\FrameworkList.xml"
if (-not (Test-Path -LiteralPath $targetingPack)) {
    throw "未找到 .NET Framework 4.8 Targeting Pack：$targetingPack"
}
$compiled = Join-Path $projectRoot "bin\Release"
$output = Join-Path $projectRoot "release-x86"

& $msbuild $projectFile /t:Rebuild /p:Configuration=$Configuration /p:Platform=x86 /v:minimal
if ($LASTEXITCODE -ne 0) {
    throw "Barracuda Meter 构建失败。"
}

New-Item -ItemType Directory -Path $output -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $compiled "BarracudaMeter.exe") -Destination $output -Force
Copy-Item -LiteralPath (Join-Path $compiled "AWToolLIB2.dll") -Destination $output -Force

$exePath = Join-Path $output "BarracudaMeter.exe"
$bytes = [System.IO.File]::ReadAllBytes($exePath)
$peOffset = [System.BitConverter]::ToInt32($bytes, 0x3C)
$machine = [System.BitConverter]::ToUInt16($bytes, $peOffset + 4)
if ($machine -ne 0x014C) {
    throw ("架构检查失败：期望x86/0x014C，实际0x{0:X4}" -f $machine)
}

Write-Output "BUILD_ARCH=x86"
Write-Output "PE_MACHINE=0x014C"
Write-Output "BUILD_OUTPUT=$output"
