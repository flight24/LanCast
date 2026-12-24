# LanCast

LanCast 是一个面向 Windows 10/11 x64 的桌面 DLNA 投屏应用：采集所选显示器的画面和 Windows 默认播放设备的系统声音，由内置 FFmpeg 编码为 H.264 + AAC 实时 MPEG-TS 流，通过局域网投送到电视或 DLNA 媒体播放器。

## 功能

- **三档画质**：`720p · 60 fps`、`1080p · 30 fps`（默认）、`1080p · 60 fps`。H.264 视频目标码率均为 10 Mbps，MPEG-TS 传输速率约 12 Mbps（包含音频和封装，不等于纯视频码率）。
- **画面采集**：WGC（Windows Graphics Capture）采集显示器，OpenCV 只处理原始 BGRA 像素与缩放，不调用 VideoCapture/VideoWriter。画面按比例缩放到目标尺寸内，不放大低分辨率显示器；60 fps 为编码目标，不修改显示器刷新率。
- **系统声音**：WASAPI Loopback 采集默认播放设备，经本机命名管道交给 FFmpeg，输出 48 kHz 双声道 AAC（目标 192 kbps）。没有声音时补静音以维持时钟，不采集麦克风。
- **编码器**：启动投送前通过内置 FFmpeg 实际试探并校验输出，优先级为 `h264_nvenc` → `h264_qsv` → `h264_amf` → `h264_mf` → `libopenh264`。
- **低延迟**：NVENC 使用 P4 预设与低延迟/零前瞻设置；无 B 帧，VBV 缓冲约 200 ms，关键帧间隔约半秒。每个客户端发送队列最多保留 2 个 MPEG-TS 分块，队列满时暂停读取编码输出而不丢弃 TS 包。
- **设备发现**：在每张活动 IPv4 网卡上发送 SSDP M-SEARCH，覆盖有线以太网与 Wi-Fi。每 5 秒自动搜索一次，已有搜索未结束时跳过；保留当前选择，投送期间固定控制原接收设备。
- **DLNA 协议匹配**：读取接收端 `GetProtocolInfo` 的 Sink 能力，优先选用其声明的 `video/MP2T` / 实时 MPEG-TS 协议；能力列表缺失时尝试通用 MPEG-TS，明确不支持时提示不匹配。
- **隐私**：不包含遥测或使用数据上报，不保存屏幕画面与音频内容；程序窗口会从自身预览采集中排除。画面与声音只通过同机临时 HTTP 服务发送到局域网接收设备。

## 环境要求

- Windows 10 版本 2004 及以上，或 Windows 11，x64。
- 从源码构建需要 [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)。
- 首次还原需要联网访问 NuGet。运行和发布不要求另行安装 FFmpeg、OpenCV 或 .NET 运行时。
- 硬件编码依赖显卡驱动；驱动不支持对应编码器时会自动回退到内置 OpenH264 软件编码。

## 构建与运行

在仓库根目录执行：

```powershell
dotnet restore .\LanCast.csproj
dotnet run --project .\LanCast.csproj -c Release
```

发布自包含 Windows x64 单文件版本：

```powershell
dotnet publish .\LanCast.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true `
  -p:IncludeAllContentForSelfExtract=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:DebugType=None -p:DebugSymbols=false `
  -o .\publish
```

发布后，用户只需要 `publish\LanCast.exe` 和同目录的 `publish\licenses\`。`bin/`、`obj/` 和 `publish/` 已被 `.gitignore` 排除，无需提交。

项目只使用相对路径和 .NET 路径 API，不依赖作者电脑上的目录。运行时 FFmpeg 从 `%LOCALAPPDATA%\LanCast\ffmpeg-n8.1.4-lgpl-20261205` 解压使用，该目录由程序按当前用户自动创建。

## 使用

1. 启动 LanCast，确认电脑和电视连接同一局域网。
2. 选择要投送的显示器和串流画质，等待自动发现 DLNA 设备，或点击“搜索电视”。
3. 选中电视，点击“将屏幕投送到设备”；结束时点击“停止投送”。改变画质前需要先停止投送；切换 Windows 默认播放设备后也需要重新投送。
4. 若 Windows 防火墙弹出提示，允许 LanCast 在**专用网络**上通信。

## 常见问题

- **找不到电视**：确认电视已开机并启用 DLNA / 媒体投放功能；确认 Windows 网络配置为“专用网络”，且路由器未开启 AP 隔离或组播过滤。
- **电视提示“未知错误”或无法播放**：部分电视能被发现，但只接受媒体文件，不支持实时 MPEG-TS 推流。请检查电视的媒体接收能力，或改用电视支持的投屏协议。
- **投送成功但没有声音**：确认声音正从 Windows 默认播放设备输出；如果电视端有独立音量，也请检查电视音量。
- **卡顿或延迟较高**：先停止投送，再尝试较低画质档位，并检查电脑与电视之间的网络质量。
- **未发现任何设备**：检查有线或 Wi-Fi 网卡是否已连接且具有 IPv4 地址，必要时点击“搜索电视”重新扫描。

## 项目结构

```text
LanCast.csproj                 项目与发布配置
App.xaml / App.xaml.cs         WPF 应用入口与全局样式
MainWindow.xaml / .xaml.cs     主界面、预览、设备刷新和投送控制
DlnaDiscovery.cs               SSDP 搜索与设备描述解析
DlnaController.cs              DLNA AVTransport / ConnectionManager 控制
ScreenStreamServer.cs          本地 HTTP MPEG-TS 服务与编码管线
WgcScreenCapture.cs            WGC + OpenCV 屏幕采集
SystemAudioCapture.cs          WASAPI Loopback 系统音频采集
FfmpegRuntime.cs               内置 FFmpeg 解压与完整性校验
StreamQuality.cs               三档画质参数
LicensesWindow.*               应用内第三方许可证查看器
app.ico                        应用图标
vendor/ffmpeg/                 内置 FFmpeg 压缩资源与第三方许可证
```

## 内置 FFmpeg 与第三方组件

- FFmpeg 8.1 LGPL x64 Windows 构建，版本 `n8.1.4-3-gdda796fddf`。压缩后的 `ffmpeg.exe.gz` 位于 `vendor/ffmpeg/`，编译时作为嵌入资源打包；首次投送时解压到当前用户的本地应用数据目录并做 SHA-256 校验。
- 内置 `ffmpeg.exe` SHA-256：`d30204d25b85f6f26b6044702d7ba2d2a1285f906fb8bb47223d018acd1ffe12`。
- 构建发行包 SHA-256：`9d96424dd6d50e5a6992a09c9af0a74ada29c434478d6e5b5bac6980a839b2af`。
- FFmpeg 未修改，通过标准输入/输出管道与 LanCast 通信，未链接进 LanCast 程序集。上游源码、对应构建配方和许可证文本见 [`vendor/ffmpeg/THIRD-PARTY-NOTICES.md`](vendor/ffmpeg/THIRD-PARTY-NOTICES.md)。
- 其他组件：OpenCvSharp / OpenCV 4.14.0.20261127（Apache-2.0，仅用于原始像素缩放）、SharpDX.Direct3D11 4.2.0（MIT）、NAudio.Wasapi / NAudio.Core 2.2.1（MIT）。
- 重新分发 LanCast 发布包时请保留 `licenses/`；FFmpeg、OpenH264 等第三方组件受其各自许可证约束，H.264 相关专利规则因地区而异。

---

# LanCast (English)

LanCast is a desktop DLNA screen-casting application for Windows 10/11 x64. It captures a selected display and system audio from the Windows default playback device, encodes them with its bundled FFmpeg into a live H.264 + AAC MPEG-TS stream, and casts the stream over the local network to a TV or DLNA media renderer.

## Features

- **Three quality presets**: `720p · 60 fps`, `1080p · 30 fps` (default), and `1080p · 60 fps`. All presets target a 10 Mbps H.264 video bitrate; the MPEG-TS transport rate is about 12 Mbps (including audio and container overhead, not pure video bitrate).
- **Screen capture**: Windows Graphics Capture (WGC) captures the display, while OpenCV is used only for raw BGRA pixel handling and resizing — no VideoCapture/VideoWriter calls. The image is scaled proportionally to fit within the target dimensions and is never upscaled from a lower-resolution display. 60 fps is an encoding target; it does not change the monitor refresh rate.
- **System audio**: WASAPI Loopback captures the default playback device and sends audio to FFmpeg through a local named pipe. Output is 48 kHz stereo AAC (target 192 kbps). Silence is inserted when nothing is playing to keep the audio clock running. The microphone is never captured.
- **Encoders**: Before casting starts, the bundled FFmpeg probes each encoder and validates its output. Priority order: `h264_nvenc` → `h264_qsv` → `h264_amf` → `h264_mf` → `libopenh264`.
- **Low latency**: NVENC uses the P4 preset with low-latency/zero-lookahead settings; no B-frames, an approximately 200 ms VBV buffer, and a keyframe interval of about half a second. Each client send queue holds at most two MPEG-TS chunks; when the queue is full, reading from the encoder is paused instead of dropping TS packets.
- **Device discovery**: SSDP M-SEARCH is sent on every active IPv4 network adapter, covering both Ethernet and Wi-Fi. Devices are refreshed automatically every 5 seconds, and overlapping scans are skipped. The current selection is preserved, and the active receiver stays fixed while casting.
- **DLNA protocol matching**: Reads the receiver's `GetProtocolInfo` Sink capabilities and prefers its declared `video/MP2T` / live MPEG-TS format. If the capability list is missing, generic MPEG-TS is attempted; if the receiver explicitly lacks support, a mismatch message is shown.
- **Privacy**: No telemetry or usage-data reporting, and no screen or audio content is saved. The application window is excluded from its own preview capture. Video and audio are sent only through a temporary local HTTP server to the receiver on the local network.

## Requirements

- Windows 10 version 2004 or later, or Windows 11, x64.
- [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0) for building from source.
- Internet access to NuGet is required for the first restore. Running and publishing do not require separate installations of FFmpeg, OpenCV, or the .NET runtime.
- Hardware encoding depends on the graphics driver. If the driver does not support an encoder, LanCast automatically falls back to the bundled OpenH264 software encoder.

## Build and Run

Run from the repository root:

```powershell
dotnet restore .\LanCast.csproj
dotnet run --project .\LanCast.csproj -c Release
```

Publish a self-contained single-file Windows x64 build:

```powershell
dotnet publish .\LanCast.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true `
  -p:IncludeAllContentForSelfExtract=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:DebugType=None -p:DebugSymbols=false `
  -o .\publish
```

After publishing, users only need `publish\LanCast.exe` and the `publish\licenses\` directory next to it. `bin/`, `obj/`, and `publish/` are ignored by `.gitignore` and do not need to be committed.

The project uses only relative paths and .NET path APIs, with no dependency on directories on the author's computer. At runtime, FFmpeg is extracted to `%LOCALAPPDATA%\LanCast\ffmpeg-n8.1.4-lgpl-20261205`, a directory created automatically for the current user.

## Usage

1. Start LanCast and make sure the computer and TV are on the same local network.
2. Select the display to cast and the streaming quality, then wait for DLNA devices to be discovered automatically or click "搜索电视" (Search for TVs).
3. Select a TV and click "将屏幕投送到设备" (Cast screen to device); click "停止投送" (Stop casting) when finished. Stop casting before changing quality. Restart casting after switching the Windows default playback device.
4. If Windows Firewall prompts, allow LanCast to communicate on **private networks**.

## Troubleshooting

- **No TV found**: Make sure the TV is powered on with DLNA / media casting enabled. Confirm the Windows network profile is set to "Private network" and that the router does not have AP isolation or multicast filtering enabled.
- **The TV reports "Unknown error" or cannot play**: Some TVs are discoverable but accept only media files, not live MPEG-TS streaming. Check the TV's media receiver capabilities or use a casting protocol the TV supports.
- **Casting works but there is no sound**: Make sure audio is playing through the Windows default playback device, and check the TV volume if it has independent volume controls.
- **Stuttering or high latency**: Stop casting, try a lower quality preset, and check the network connection between the computer and the TV.
- **No devices discovered**: Check that the Ethernet or Wi-Fi adapter is connected and has an IPv4 address, then click "搜索电视" to scan again if needed.

## Project Structure

```text
LanCast.csproj                 Project and publish configuration
App.xaml / App.xaml.cs         WPF application entry point and global styles
MainWindow.xaml / .xaml.cs     Main UI, preview, device refresh, and casting controls
DlnaDiscovery.cs               SSDP discovery and device description parsing
DlnaController.cs              DLNA AVTransport / ConnectionManager control
ScreenStreamServer.cs          Local HTTP MPEG-TS server and encoding pipeline
WgcScreenCapture.cs            WGC + OpenCV screen capture
SystemAudioCapture.cs          WASAPI Loopback system audio capture
FfmpegRuntime.cs               Bundled FFmpeg extraction and integrity verification
StreamQuality.cs               Three quality presets
LicensesWindow.*               In-app third-party license viewer
app.ico                        Application icon
vendor/ffmpeg/                 Bundled compressed FFmpeg and third-party licenses
```

## Bundled FFmpeg and Third-Party Components

- FFmpeg 8.1 LGPL x64 Windows build, version `n8.1.4-3-gdda796fddf`. The compressed `ffmpeg.exe.gz` is stored in `vendor/ffmpeg/` and embedded as a resource at build time. On the first cast it is extracted to the current user's local application data directory and verified with SHA-256.
- Bundled `ffmpeg.exe` SHA-256: `d30204d25b85f6f26b6044702d7ba2d2a1285f906fb8bb47223d018acd1ffe12`.
- Build archive SHA-256: `9d96424dd6d50e5a6992a09c9af0a74ada29c434478d6e5b5bac6980a839b2af`.
- FFmpeg is unmodified and communicates with LanCast via standard input/output pipes; it is not linked into the LanCast assembly. Upstream source, corresponding build recipes, and license texts are listed in [`vendor/ffmpeg/THIRD-PARTY-NOTICES.md`](vendor/ffmpeg/THIRD-PARTY-NOTICES.md).
- Other components: OpenCvSharp / OpenCV 4.14.0.20261127 (Apache-2.0, used only for raw pixel resizing), SharpDX.Direct3D11 4.2.0 (MIT), NAudio.Wasapi / NAudio.Core 2.2.1 (MIT).
- Keep the `licenses/` directory when redistributing LanCast builds. FFmpeg, OpenH264, and other third-party components are governed by their respective licenses; H.264 patent rules vary by region.
