# 在编译机上真的装一次商店安装包再打开。会往系统里加一张测试证书，所以只在用完就扔的编译机上运行。
$ErrorActionPreference = 'Stop'
if (-not $env:GITHUB_ACTIONS) { throw '只在 GitHub 编译机上运行' }
trap { Write-Host "::error::$($_.Exception.Message -replace '\s+', ' ')"; exit 1 }
$out = Join-Path (Split-Path $PSScriptRoot) 'out-store'
$id = Get-Content "$PSScriptRoot/identity.json" -Raw | ConvertFrom-Json
$bin = Get-ChildItem "${env:ProgramFiles(x86)}/Windows Kits/10/bin/10.*/x64/signtool.exe" | Select-Object -Last 1

$cert = New-SelfSignedCertificate -Type Custom -Subject $id.publisher -KeyUsage DigitalSignature -CertStoreLocation Cert:\CurrentUser\My -TextExtension '2.5.29.37={text}1.3.6.1.5.5.7.3.3', '2.5.29.19={text}'
Export-Certificate -Cert $cert -FilePath "$out/test.cer" | Out-Null
Import-Certificate -FilePath "$out/test.cer" -CertStoreLocation Cert:\LocalMachine\TrustedPeople | Out-Null
Copy-Item "$out/UsbChecker.msix" "$out/test.msix"
& $bin sign /fd SHA256 /sha1 $cert.Thumbprint "$out/test.msix"
if ($LASTEXITCODE) { exit $LASTEXITCODE }

Import-Module Appx -UseWindowsPowerShell -WarningAction SilentlyContinue
Add-AppxPackage "$out/test.msix"
$package = Get-AppxPackage $id.name
"已安装 $($package.PackageFullName)"

Start-Process "shell:AppsFolder\$($package.PackageFamilyName)!UsbChecker"
Start-Sleep 20
$app = Get-Process UsbChecker -ErrorAction SilentlyContinue
if (-not $app) { Get-WinEvent -FilterHashtable @{LogName = 'Application'; Level = 2 } -MaxEvents 5 | Format-List; throw '从开始菜单打开后没有在运行' }
Write-Host "::notice::窗口标题：$($app.MainWindowTitle)，位置：$($app.Path)"
Add-Type -AssemblyName System.Windows.Forms, System.Drawing
$area = [Windows.Forms.Screen]::PrimaryScreen.Bounds
$shot = New-Object Drawing.Bitmap $area.Width, $area.Height
[Drawing.Graphics]::FromImage($shot).CopyFromScreen($area.Location, [Drawing.Point]::Empty, $area.Size)
$shot.Save("$out/store-screen.png")
if ($app.MainWindowTitle -ne 'USB Checker') { throw '主窗口没有正常出现' }
Stop-Process $app
Start-Sleep 2

# 以商店应用的身份跑自检，看开机启动的开关。编译机上没有鼠标键盘，所以只看这一项
Invoke-CommandInDesktopPackage -PackageFamilyName $package.PackageFamilyName -AppId UsbChecker -Command "$($package.InstallLocation)\UsbChecker.exe" -Args "--dump `"$out\selftest`""
for ($i = 0; $i -lt 90 -and -not (Test-Path "$out/selftest/selftest.txt"); $i++) { Start-Sleep 1 }
Start-Sleep 3
Get-Content "$out/selftest/selftest.txt" -Encoding utf8
$lines = @(Get-Content "$out/selftest/selftest.txt" -Encoding utf8)
Write-Host "::notice::自检通过 $(@($lines -match 'PASS').Count) 项；开机启动：$($lines -match '开机自动启动')；未通过：$($lines -match 'FAIL')"
if (-not (Select-String -Path "$out/selftest/selftest.txt" -Pattern 'PASS.*开机自动启动' -Encoding utf8)) { throw '开机自动启动的开关不正常' }
if (-not (Select-String -Path "$out/selftest/selftest.txt" -Pattern 'PASS.*Battery Hub' -Encoding utf8)) { throw 'Battery Hub 的电量驱动没通过自检' }
if (-not (Select-String -Path "$out/selftest/selftest.txt" -Pattern 'PASS.*读一遍全部电量' -Encoding utf8)) { throw '读电量出错' }
