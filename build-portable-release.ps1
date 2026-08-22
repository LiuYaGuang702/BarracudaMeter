param(
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"
$projectRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$projectFile = Join-Path $projectRoot "BarracudaMeter.csproj"
$msbuild = "C:\Windows\Microsoft.NET\Framework\v4.0.30319\MSBuild.exe"
$targetingPack = "C:\Program Files (x86)\Reference Assemblies\Microsoft\Framework\.NETFramework\v4.8\RedistList\FrameworkList.xml"
$compiled = Join-Path $projectRoot "bin\Release"
$portable = Join-Path $projectRoot "release-portable-x86"
$zipPath = Join-Path $projectRoot "BarracudaMeter-portable-x86.zip"

if (-not (Test-Path -LiteralPath $msbuild)) {
    throw "未找到 MSBuild：$msbuild。开发机构建需要 .NET Framework 4.8 Targeting Pack。"
}
if (-not (Test-Path -LiteralPath $targetingPack)) {
    Write-Warning "未找到 .NET Framework 4.8 Targeting Pack；将使用本机 GAC 中的框架程序集继续构建。发布前请在目标机器上完成一次实际启动验证。"
}

& $msbuild $projectFile /t:Rebuild /p:Configuration=$Configuration /p:Platform=x86 /v:minimal
if ($LASTEXITCODE -ne 0) {
    throw "Barracuda Meter 构建失败。"
}

if (Test-Path -LiteralPath $portable) {
    Remove-Item -LiteralPath $portable -Recurse -Force
}
New-Item -ItemType Directory -Path $portable -Force | Out-Null

Copy-Item -LiteralPath (Join-Path $compiled "BarracudaMeter.exe") -Destination $portable -Force
Copy-Item -LiteralPath (Join-Path $compiled "AWToolLIB2.dll") -Destination $portable -Force
Copy-Item -LiteralPath (Join-Path $projectRoot "Start-BarracudaMeter.cmd") -Destination $portable -Force
Copy-Item -LiteralPath (Join-Path $projectRoot "发布说明.txt") -Destination $portable -Force
Copy-Item -LiteralPath (Join-Path $projectRoot "LICENSE") -Destination $portable -Force
Copy-Item -LiteralPath (Join-Path $projectRoot "THIRD-PARTY-NOTICE.md") -Destination $portable -Force

$bytes = [System.IO.File]::ReadAllBytes((Join-Path $portable "BarracudaMeter.exe"))
$peOffset = [System.BitConverter]::ToInt32($bytes, 0x3C)
$machine = [System.BitConverter]::ToUInt16($bytes, $peOffset + 4)
if ($machine -ne 0x014C) {
    throw ("架构检查失败：期望 x86/0x014C，实际 0x{0:X4}" -f $machine)
}

$selfTest = Join-Path $portable "release-self-test.txt"
& (Join-Path $portable "BarracudaMeter.exe") "--self-test-output=$selfTest"
$deadline = [DateTime]::UtcNow.AddSeconds(10)
while (-not (Test-Path -LiteralPath $selfTest) -and [DateTime]::UtcNow -lt $deadline) {
    Start-Sleep -Milliseconds 100
}
if (-not (Test-Path -LiteralPath $selfTest) -or
    (Get-Content -LiteralPath $selfTest -Raw).Trim() -ne "SELF_TEST=PASS") {
    throw "发布包离线自检失败。"
}
Remove-Item -LiteralPath $selfTest -Force

if (Test-Path -LiteralPath $zipPath) {
    Remove-Item -LiteralPath $zipPath -Force
}
Compress-Archive -Path (Join-Path $portable "*") -DestinationPath $zipPath -CompressionLevel Optimal

Write-Output "BUILD_ARCH=x86"
Write-Output "PE_MACHINE=0x014C"
Write-Output "SELF_TEST=PASS"
Write-Output "PORTABLE_DIR=$portable"
Write-Output "PORTABLE_ZIP=$zipPath"
