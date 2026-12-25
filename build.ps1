# 產生單一 EXE：dist\多功能圖片影音製作器V7.1.exe（需安裝 .NET 10 SDK）
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
dotnet publish Pic2Video.csproj -c Release -o obj\publish
if ($LASTEXITCODE -ne 0) { throw '打包失敗' }
New-Item -ItemType Directory -Force dist | Out-Null
Copy-Item obj\publish\Pic2Video.exe 'dist\多功能圖片影音製作器V7.1.exe' -Force
Get-Item dist\*.exe | Select-Object Name, @{ n = 'MB'; e = { [math]::Round($_.Length / 1MB, 1) } }
