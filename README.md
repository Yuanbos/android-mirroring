# 同屏控制台

独立的 Windows x64 Android 多机投屏和操作工具。通过已授权的 ADB 接入有线和 Wi‑Fi 手机，不需要业务后台。设备、设置、工作流及操作结果存放在本地 SQLite。

## 工程入口

- **Windows 桌面端**位于 src/AndroidMirroring.Desktop，使用 .NET 10 与 WPF。
- **视频解码模块**位于 src/AndroidMirroring.Media，使用 FFmpeg 和 D3D11VA，支持硬解优先和软件回退。
- **Android 元素服务**位于 android/app。只有读取元素树或执行元素步骤时才需要安装 APK 并由用户启用无障碍权限。投屏在 Windows 端发起。

## 构建与启动

1. 准备 .NET 10 SDK 和 Visual Studio 2026 或 Build Tools，安装 C++ 桌面工具和 Windows SDK。
2. 将 FFmpeg x64 共享开发包路径设为 FFMPEG_ROOT。包根目录需要 include、lib、bin 目录。
3. 用 Visual Studio 或开发者终端以 Release、x64 构建 AndroidMirroring.sln。只构建 WPF 可用命令中的桌面项目路径。
4. 从官方 Android Platform Tools 获取 adb.exe。依据 packaging/dependencies.json 下载匹配的 scrcpy-server。执行包装脚本时指定 ADB 目录、官方 scrcpy-server 文件和包含原生 DLL 与 FFmpeg 运行库的目录。

```powershell
msbuild AndroidMirroring.sln -restore -m -p:Configuration=Release -p:Platform=x64
dotnet build src/AndroidMirroring.Desktop/AndroidMirroring.Desktop.csproj -p:Platform=x64
dotnet run --project tests/AndroidMirroring.Desktop.Tests/AndroidMirroring.Desktop.Tests.csproj -p:Platform=x64
.\packaging\publish.ps1 -AdbDirectory '<ADB目录>' -ScrcpyServer '<官方服务端文件>' -NativeDirectory 'src/AndroidMirroring.Media/bin/x64/Release'
```

开发时可以设置 ANDROID_MIRRORING_ADB、ANDROID_MIRRORING_SCRCPY_SERVER、ANDROID_MIRRORING_MEDIA 来指向外部依赖。ADB 和媒体库也可以随应用放入发布目录。默认数据目录为 %LocalAppData%\AndroidMirroring。

发布脚本默认从 artifacts/android/AndroidMirroring.Agent-debug.apk 取元素服务安装包。也可通过 -ElementAgentApk 指定 Android 模块的构建产物。桌面程序从 EXE 所在目录读取该 APK。

## 发现设备

打开「连接设备」后，控制台会列出本机 ADB 识别的 USB 直连手机、已连接的网络设备和发现的网络 ADB 广播。USB 设备用数据线接电脑后在手机上允许 USB 调试，从「有线」页中选择即可，无需填写 IP 或端口。

手机通过网口接入交换机时，要先启用并授权网络 ADB。选中发现的网络设备可自动填写地址和端口。局域网未转发广播或机型未广播时，可手动输入已知的手机地址。无线调试需要先在 Android 系统中配对，以系统显示的连接端口为准。

设备墙持续使用普通预览。选中设备后，右侧先显示普通画面，等独立的高清会话收到首帧再切换。换机只更换这一路高清会话，高清不可用时继续使用普通预览。

## API 管理

从左侧「API 管理 → API 密钥」创建密钥、设置权限，再启用密钥与 API 服务。两者默认停用。新建密钥使用新版授权规则，已有密钥在首次保存新版权限后切换。

- 设备分组与设备选择各自留空时不限该条件，两项都有选择时取交集。选择「未分组」可将范围限定到未加入设备分组的设备。
- API Key 按 OpenAPI 分类逐接口授权。APK 统一检查文件格式、签名及受保护应用。升级时保留现有密钥、APK 和日志，曾受包规则限制的 APK 接口权限需重新勾选。
- 「API 管理 → ADB 命令启停」按 AOSP 一级命令分组。即时和延时 ADB 接口接收设备编号及 `adbArgs`，需要相应接口权限、全局开关和密钥的模式授权。APK 命令走专用接口，桌面批量 ADB 使用独立的本地模板。
- 设备查询和受控只读 Shell 支持即时、延时两种方式。导航、连接和诊断有各自的接口权限。普通重启和等待在线走延时。主机级命令从本机 ADB 维护入口使用。
- 文件传输使用 `POST /api/v3/adb/files` 上传 UTF-8 文本、JSON 或 CSV，单个文件最多 16 MiB。设备传回文件和诊断报告通过生成的文件编号下载。
- 在「基础配置 → 上传与验签」检查验签环境。Java 和 Android SDK Build Tools 的路径分别留空时自动管理，优先复用可用的本机安装，缺失时在应用目录补装。首次安装 Build Tools 需要确认 Android SDK 许可。验签工具就绪前，上传返回 `503 APK_TOOLS_UNAVAILABLE`。

- 本机 HTTP 默认监听 127.0.0.1:8765。在「API 管理 → 服务」的 HTTPS 证书区选择现有证书、生成本机证书或导入 PFX，并填写与证书匹配的访问地址。私钥保存在 Windows 个人证书库，客户端需要信任证书或签发机构。经公网网关访问时，将 Windows API 绑定到私有隧道地址，并在控制台登记网关的隧道 IP。配置防火墙仅允许该网关访问，并让网关覆盖 X-Forwarded-For 和 X-Forwarded-Proto 为实际客户端 IP 和协议。
- 客户端通过 `Authorization` 请求头携带 Bearer API Key。使用 `POST /api/v3/apks` 的 `multipart/form-data` 中的 `file` 字段上传一个 APK。服务端按包名、版本代码、拆分信息和完整签名证书集合去重。首次上传返回 201，重复上传返回 200 和原 `apkId`。上传拆分组件或依赖组件的基础 APK 需在密钥权限中开启「允许上传拆分 APK」，再用 `POST /api/v3/apk-sets` 创建可安装集合。
- 使用 `POST /api/v3/apk-install-tasks` 安装单个 APK 或集合。调用需要「提交安装任务」权限、相应命令的全局开关和密钥的「APK 安装方式」。卸载由 `POST /api/v3/app-uninstall-tasks` 提交，按 `Location` 查询 `GET /api/v3/app-uninstall-tasks/{taskId}`。卸载提交和查询分别授权。安装与卸载任务重试请沿用 `Idempotency-Key`。接口示例可在「接口文档」复制。
- 回调按密钥指定 HTTPS 目标。X-Mirror-Signature 以 sha256= 开头，后面为 HMAC-SHA-256 的十六进制结果。签名输入是 X-Mirror-Timestamp 的 Unix 秒、一个点及原始 JSON 请求体的 UTF-8 字节。回调签名密钥用 Base64URL 解码。接收方可用 X-Mirror-Event-Id 去重。
- 「请求日志」按密钥和来源 IP 显示脱敏参数、响应与回调。默认保留最近 2,000 条请求和 4,000 条已结束回调记录，可在「基础配置 → 日志保留」调整。待投递和发送中的回调按独立队列容量管理。公网网关直接拦截的请求可查网关日志。

## 真机验收顺序

1. 先连接一台已授权的手机，验证 ADB、投屏首帧、横竖屏、单机反控和断线恢复。
2. 有线测试先关闭手机 Wi‑Fi，使用网口转接器验证实际传输。无线测试先完成 Android 的系统无线调试配对。手机重启后再次验证两个端点。
3. 在桌面「元素」页点击「安装元素服务」。安装后在手机上启用「同屏元素服务」的无障碍权限，打开测试应用，再回到电脑刷新元素树并核对定位条件。
4. 先做只读模板「读取设备型号」的单台试跑，再测试多设备回执。最后按 5、10、25、50 台扩容，记录视频首帧、硬件解码、操控反馈及重连情况。

手机或系统窗口未暴露的元素无法由元素服务读取。投屏和读取元素可以与其他已启用的服务共存，给同一手机发送手势时应避免外部自动化同时操作。命令发出后断线且无法确认结果时，应用保留待核实记录，用户确认后再继续。
