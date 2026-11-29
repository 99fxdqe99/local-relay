# 用 .NET Framework 自带的 csc 编译，无第三方依赖
$csc64 = "$env:SystemRoot\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$csc32 = "$env:SystemRoot\Microsoft.NET\Framework\v4.0.30319\csc.exe"

if (Test-Path $csc64) { $csc = $csc64 }
elseif (Test-Path $csc32) { $csc = $csc32 }
else {
    Write-Host "找不到 csc.exe，请确认装了 .NET Framework 4.x" -ForegroundColor Red
    exit 1
}

Push-Location $PSScriptRoot
& $csc /target:exe /codepage:65001 /out:LocalRelay.exe /r:System.dll src\RelayCore.cs src\Program.cs
$code = $LASTEXITCODE
Pop-Location

if ($code -eq 0) {
    Write-Host "编译成功: LocalRelay.exe" -ForegroundColor Green
} else {
    Write-Host "编译失败，退出码 $code" -ForegroundColor Red
}
exit $code
