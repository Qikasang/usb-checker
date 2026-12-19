实时查看每个 USB 口接了什么设备：连接速度、回报率、流量、电量和硬盘剩余空间。界面支持中文、英文和日文。

See what is on every USB port, live: link speed, polling rate, traffic, battery and free drive space. Available in English, Chinese and Japanese.

各USBポートの接続状況をリアルタイムで表示します。接続速度、ポーリングレート、通信量、バッテリー残量、ドライブの空き容量がわかります。日本語、英語、中国語に対応しています。

**这一版的改动 / What's new / 変更点**

- 修复 0.17.0 的问题：读电量时出错，所有设备（包括罗技）都不显示电量
- Battery Hub 的驱动改在后台读，再慢也不会拖住其他设备的电量
- Fixed 0.17.0 showing no battery at all (including Logitech) because battery reading crashed
- Battery Hub drivers now run in the background and can no longer hold up other devices
- 0.17.0で、バッテリーの読み取りがエラーになり、すべてのデバイス（Logicoolを含む）の残量が表示されなかった問題を修正
- Battery Hubのドライバーはバックグラウンドで読み取るようになり、他のデバイスを待たせなくなりました

0.17.0 的新功能：一百多款键鼠、耳机、手柄的电量（来自 [Battery Hub](https://github.com/battery-hub/battery-hub)）。
New in 0.17.0: battery level for 100+ more mice, keyboards, headsets and controllers (from Battery Hub).

**下载 / Download / ダウンロード**

- **Windows 10 / 11**：UsbChecker-Windows-0.17.1.zip
- **macOS 13+**：UsbChecker-Mac-0.17.1.zip（测试版 / beta / ベータ版）
- UsbChecker-Windows.zip：内容相同，给旧版的软件内更新用 / same app, used by older versions to update themselves / 内容は同じです。旧バージョンのアプリ内更新用です

第一次打开时系统会提醒，处理方法见仓库首页的说明。
Your system will warn you the first time. See the README for how to open the app.
初回起動時に警告が表示されます。開き方はREADMEをご覧ください。
