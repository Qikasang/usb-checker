# 生成微软商店的安装包 out-store/UsbChecker.msix。需要 .NET 8 SDK 和 Windows SDK（GitHub 的 Windows 编译机都有）。
# 包名和发布者在 identity.json 里，要和 Partner Center「产品标识」页面上的一字不差。安装包不用自己签名，商店会签。
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$out = Join-Path $root 'out-store'
$files = Join-Path $out 'files'

dotnet publish "$root/UsbChecker/UsbChecker.csproj" -c Release -p:Store=true -o $files
if ($LASTEXITCODE) { exit $LASTEXITCODE }

$id = Get-Content "$PSScriptRoot/identity.json" -Raw | ConvertFrom-Json
$version = [version]([xml](Get-Content "$root/UsbChecker/UsbChecker.csproj" -Raw)).SelectSingleNode('//Version').InnerText
# 商店不接受 0 开头的版本号，所以主版本号统一加 1：0.11.0 在商店里是 1.11.0.0
$storeVersion = "$($version.Major + 1).$($version.Minor).$($version.Build).0"
$manifest = (Get-Content "$PSScriptRoot/AppxManifest.xml" -Raw -Encoding utf8) -creplace 'Name="IDENTITY_NAME"', "Name=`"$($id.name)`"" -creplace 'Publisher="PUBLISHER"', "Publisher=`"$($id.publisher)`"" -creplace '>PUBLISHER_NAME<', ">$($id.publisherName)<" -creplace 'Version="VERSION"', "Version=`"$storeVersion`""
[IO.File]::WriteAllText("$files/AppxManifest.xml", $manifest)
Copy-Item "$PSScriptRoot/Assets" $files -Recurse -Force

$bin = Get-ChildItem "${env:ProgramFiles(x86)}/Windows Kits/10/bin/10.*/x64" -Directory | Where-Object { Test-Path "$_/makeappx.exe" } | Sort-Object { [version]$_.Parent.Name } | Select-Object -Last 1
# 生成资源索引，图标才会按大小自动选
Push-Location $files
& "$bin/makepri.exe" createconfig /cf "$out/priconfig.xml" /dq en-US /o | Out-Null
& "$bin/makepri.exe" new /pr $files /cf "$out/priconfig.xml" /of "$files/resources.pri" /o | Out-Null
Pop-Location
if ($LASTEXITCODE) { exit $LASTEXITCODE }
& "$bin/makeappx.exe" pack /d $files /p "$out/UsbChecker.msix" /o | Select-Object -Last 3
exit $LASTEXITCODE
