<img src="docs/logo.png" alt="logo" width="96">

# USB Checker

实时查看每个 USB 口接了什么 · See what is on every USB port · USBポートの接続状況をひと目で

[中文](#中文) | [English](#english) | [日本語](#日本語)

## 中文

![USB Checker](docs/main.png)

实时查看电脑的 USB 口都接了什么设备。动一下鼠标、敲一下键盘，对应设备的图标就会亮一下。支持 Windows 和 macOS。界面有中文、英文和日文。

### 下载

到 [Releases](../../releases) 页面下载：

| 系统 | 文件 | 怎么打开 |
| --- | --- | --- |
| Windows 10 / 11（64 位） | `UsbChecker-Windows.zip` | 解压后双击 `UsbChecker.exe`，不用安装，也不需要管理员权限 |
| macOS 13 或更新 | `UsbChecker-Mac.zip` | 解压后双击 USB Checker |

程序没有代码签名证书，第一次打开时系统会提醒：

- **Windows**：出现「Windows 已保护你的电脑」时，点「更多信息」，再点「仍要运行」。
- **macOS**：先双击一次，被拦下后到「系统设置 → 隐私与安全性」底部点「仍要打开」。之后系统会请求「输入监控」权限，图标闪烁要靠它，允许后重新打开程序。

### 功能

| | Windows | macOS |
| --- | :---: | :---: |
| USB 设备树、厂商、连接速度、端口号 | ✓ | ✓ |
| 插拔后自动刷新 | ✓ | ✓ |
| 有输入时图标闪烁、每秒输入次数 | ✓ | ✓ |
| 实时流量，集线器上各设备的分流比例 | ✓ | 不含声卡 |
| USB 硬盘、U 盘、SD 卡的读写速度和剩余空间 | ✓ | ✓ |
| 贴边侧边栏，可改大小，可锁定防误触 | ✓ | ✓ |
| 自定义显示哪些设备和信息 | ✓ | ✓ |
| 中文、英文、日文界面 | ✓ | ✓ |
| 给设备起自己的名字 | ✓ | ✓ |
| 罗技无线设备电量 | ✓ | ✓ |
| 蓝牙设备电量 | ✓ | 仅苹果键鼠 |
| 空闲端口、传输端点、轮询间隔 | ✓ | 暂无 |

macOS 版是新写的，测试还不充分，遇到问题欢迎提 Issue。

**侧边栏**：点「缩成侧边栏」或最小化。点锁图标后，鼠标点击会直接穿过侧边栏；按住锁图标约 0.6 秒解锁。拖侧边栏靠屏幕内侧的边、底边或下角可以改大小，双击这些位置恢复默认。点小窗上的横线按钮可以隐藏到后台，Windows 上单击托盘图标、macOS 上点菜单栏图标里的「显示小窗」恢复。

**切换语言**：点主窗口右上角的地球按钮。默认跟随系统语言。

**给设备改名**：在主窗口选中设备，在右侧「自定义名称」里输入，立即生效；清空就恢复原名。两个型号完全相同的设备会共用一个名字。

<img src="docs/sidebar.png" alt="侧边栏" width="260">

### 隐私

程序不联网。它只统计每个设备有多少次输入，不读取按了哪个键，也不记录。罗技电量用只读查询获取，不改设备设置。

### 已知限制

- 实时流量按键盘鼠标、U 盘和移动硬盘、声卡的数据量计算，是估算值，不含 USB 协议开销。摄像头、网卡、蓝牙的流量测不到。
- 显示的轮询间隔是理论最低延迟，不是实测延迟。
- 除罗技外，其他品牌的 2.4G 接收器用私有协议，读不到电量。
- SD 卡要插在 USB 读卡器上才能显示。有些笔记本的内置读卡器不走 USB，不会出现。

### 自己编译

Windows（需要 .NET 8 SDK）：

```powershell
dotnet publish UsbChecker/UsbChecker.csproj -c Release -o dist
```

macOS（需要 Xcode 命令行工具），详见 [mac/README.md](mac/README.md)：

```bash
bash mac/build.command
```

Windows 版排查问题：`UsbChecker.exe --dump <目录>` 会把设备树、窗口截图和自检结果写到该目录后退出。

翻译都在 [lang/strings.json](lang/strings.json)，两个系统共用，欢迎改进。

## English

![USB Checker](docs/main-en.png)

See what is plugged into each USB port, live. Move the mouse or press a key and the icon of that device lights up. Runs on Windows and macOS. The interface is available in English, Chinese and Japanese.

### Download

Get the latest version from [Releases](../../releases):

| System | File | How to open |
| --- | --- | --- |
| Windows 10 / 11 (64-bit) | `UsbChecker-Windows.zip` | Unzip and double-click `UsbChecker.exe`. No installation or administrator rights needed. |
| macOS 13 or later | `UsbChecker-Mac.zip` | Unzip and double-click USB Checker. |

The app has no code-signing certificate, so your system will warn you the first time:

- **Windows**: when "Windows protected your PC" appears, click "More info", then "Run anyway".
- **macOS**: double-click once. After it is blocked, go to System Settings → Privacy & Security and click "Open Anyway" near the bottom. macOS then asks for Input Monitoring permission, which the lighting icons depend on. Allow it and reopen the app.

### Features

| | Windows | macOS |
| --- | :---: | :---: |
| USB device tree, vendor, link speed, port number | ✓ | ✓ |
| Refreshes when devices are plugged in or removed | ✓ | ✓ |
| Icon lights up on input, inputs per second | ✓ | ✓ |
| Live traffic, and how a hub's traffic is split between its devices | ✓ | Without audio devices |
| Read/write speed and free space of USB drives and SD cards | ✓ | ✓ |
| Resizable sidebar docked to the screen edge, with a lock against accidental clicks | ✓ | ✓ |
| Choose which devices and details to show | ✓ | ✓ |
| English, Chinese and Japanese interface | ✓ | ✓ |
| Give devices your own names | ✓ | ✓ |
| Battery level of Logitech wireless devices | ✓ | ✓ |
| Battery level of Bluetooth devices | ✓ | Apple keyboards and mice only |
| Free ports, transfer endpoints, polling interval | ✓ | Not yet |

The macOS version is new and has not been tested much. Please open an issue if something goes wrong.

**Sidebar**: click "Sidebar" or minimize the window. After you click the lock icon, mouse clicks pass straight through the sidebar. Hold the lock icon for about 0.6 seconds to unlock. Drag the inner edge, bottom edge or lower corner to resize it, and double-click there to restore the default size. The dash button hides the sidebar to the background. To bring it back, click the tray icon on Windows, or choose "Show sidebar" from the menu bar icon on macOS.

**Changing the language**: click the globe button at the top right of the main window. By default the app follows your system language.

**Renaming a device**: select it in the main window and type in the "Custom name" box on the right. The change applies immediately, and clearing the box restores the original name. Two devices of exactly the same model share one name.

### Privacy

The app does not connect to the internet. It only counts how many inputs each device sends. It does not read or record which keys you press. Logitech battery levels come from read-only queries that do not change device settings.

### Known limits

- Live traffic is an estimate based on the data of keyboards, mice, USB drives and audio devices, without USB protocol overhead. Cameras, network adapters and Bluetooth cannot be measured.
- The polling interval is the theoretical minimum latency, not a measured one.
- Apart from Logitech, 2.4 GHz receivers use private protocols, so their battery level cannot be read.
- SD cards are shown only in a USB card reader. Some built-in laptop readers do not use USB and will not appear.

### Build it yourself

Windows (needs the .NET 8 SDK):

```powershell
dotnet publish UsbChecker/UsbChecker.csproj -c Release -o dist
```

macOS (needs the Xcode Command Line Tools):

```bash
bash mac/build.command
```

To troubleshoot on Windows, `UsbChecker.exe --dump <folder>` writes the device tree, window screenshots and self-test results to that folder and exits.

Translations live in [lang/strings.json](lang/strings.json) and are shared by both versions. Improvements are welcome.

## 日本語

![USB Checker](docs/main-ja.png)

パソコンの各USBポートに何が接続されているかをリアルタイムで表示します。マウスを動かしたりキーを押したりすると、そのデバイスのアイコンが光ります。WindowsとmacOSに対応しています。画面表示は日本語、英語、中国語に対応しています。

### ダウンロード

[Releases](../../releases) からダウンロードしてください。

| システム | ファイル | 開き方 |
| --- | --- | --- |
| Windows 10 / 11（64ビット） | `UsbChecker-Windows.zip` | 解凍して `UsbChecker.exe` をダブルクリックします。インストールも管理者権限も不要です。 |
| macOS 13以降 | `UsbChecker-Mac.zip` | 解凍してUSB Checkerをダブルクリックします。 |

コード署名証明書がないため、初回起動時に警告が表示されます。

- **Windows**：「WindowsによってPCが保護されました」と表示されたら、「詳細情報」→「実行」をクリックします。
- **macOS**：一度ダブルクリックし、ブロックされたら「システム設定 → プライバシーとセキュリティ」の下部にある「このまま開く」をクリックします。その後「入力監視」の許可を求められます。アイコンを光らせるために必要なので、許可してからアプリを開き直してください。

### 機能

| | Windows | macOS |
| --- | :---: | :---: |
| USBデバイスツリー、メーカー、接続速度、ポート番号 | ✓ | ✓ |
| 抜き差し時の自動更新 | ✓ | ✓ |
| 入力時にアイコンが点灯、1秒あたりの入力回数 | ✓ | ✓ |
| リアルタイムの通信量、ハブ上の各デバイスの割合 | ✓ | オーディオ機器を除く |
| USBドライブとSDカードの読み書き速度と空き容量 | ✓ | ✓ |
| 画面端のサイドバー（サイズ変更可、誤操作防止のロック付き） | ✓ | ✓ |
| 表示するデバイスと項目の選択 | ✓ | ✓ |
| 日本語、英語、中国語の画面表示 | ✓ | ✓ |
| デバイスに好きな名前を付ける | ✓ | ✓ |
| ロジクール製ワイヤレス機器のバッテリー残量 | ✓ | ✓ |
| Bluetooth機器のバッテリー残量 | ✓ | Apple製キーボードとマウスのみ |
| 空きポート、転送エンドポイント、ポーリング間隔 | ✓ | 未対応 |

macOS版は新しく、まだ十分にテストされていません。問題があればIssueでお知らせください。

**サイドバー**：「サイドバー」をクリックするか、ウィンドウを最小化します。ロックアイコンをクリックすると、マウスのクリックがサイドバーを通り抜けるようになります。ロックアイコンを約0.6秒長押しすると解除できます。画面内側の端、下端、または下の角をドラッグするとサイズを変更でき、ダブルクリックで元のサイズに戻ります。横線のボタンでバックグラウンドに隠せます。Windowsではトレイアイコンをクリック、macOSではメニューバーアイコンの「サイドバーを表示」で元に戻ります。

**言語の切り替え**：メインウィンドウ右上の地球アイコンをクリックします。初期設定ではシステムの言語に合わせます。

**デバイス名の変更**：メインウィンドウでデバイスを選び、右側の「カスタム名」欄に入力するとすぐに反映されます。空にすると元の名前に戻ります。まったく同じ型番のデバイスが2台ある場合は、同じ名前になります。

### プライバシー

このアプリはインターネットに接続しません。デバイスごとの入力回数を数えるだけで、どのキーが押されたかを読み取ることも記録することもありません。ロジクール製品のバッテリー残量は読み取り専用の問い合わせで取得し、デバイスの設定は変更しません。

### 既知の制限

- リアルタイムの通信量は、キーボード、マウス、USBドライブ、オーディオ機器のデータ量から計算した推定値で、USBプロトコルのオーバーヘッドは含みません。カメラ、ネットワークアダプター、Bluetoothは測定できません。
- ポーリング間隔は理論上の最小遅延であり、実測値ではありません。
- ロジクール以外の2.4GHzレシーバーは独自プロトコルを使うため、バッテリー残量を取得できません。
- SDカードはUSBカードリーダーに挿した場合のみ表示されます。ノートPCの内蔵リーダーにはUSBを使わないものがあり、その場合は表示されません。

### 自分でビルドする

Windows（.NET 8 SDKが必要）：

```powershell
dotnet publish UsbChecker/UsbChecker.csproj -c Release -o dist
```

macOS（Xcodeコマンドラインツールが必要）：

```bash
bash mac/build.command
```

Windows版で問題を調べるには、`UsbChecker.exe --dump <フォルダー>` を実行すると、デバイスツリー、ウィンドウのスクリーンショット、自己診断の結果がそのフォルダーに保存され、アプリが終了します。

翻訳は [lang/strings.json](lang/strings.json) にまとめてあり、両方のバージョンで共用しています。改善の提案を歓迎します。

## License · 许可证 · ライセンス

[MIT](LICENSE) © 2026 petter Q
