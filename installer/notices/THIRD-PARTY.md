# SavePop 第三方组件

以下组件随 Windows 离线安装包分发。SavePop 通过独立进程调用这些下载和处理工具。对应的许可和版权声明位于本目录，二进制文件的 SHA-256 位于 `bundled-components.json`。

## .NET Windows Desktop Runtime

安装目录中的 `dotnet` 只包含 Windows x64 桌面端所需的运行时。确切版本见 `bundled-components.json`。Windows 二进制适用 Microsoft .NET Library License，原文及第三方声明见 `dotnet-LICENSE.txt` 和 `dotnet-ThirdPartyNotices.txt`。

.NET 下载与源码

- [Microsoft .NET 10 下载](https://dotnet.microsoft.com/download/dotnet/10.0)
- [dotnet/runtime](https://github.com/dotnet/runtime)
- [dotnet/wpf](https://github.com/dotnet/wpf)
- [Microsoft 的 .NET 许可信息](https://github.com/dotnet/core/blob/main/license-information.md)

## yt-dlp 2026.12.12

这是未经修改的 [yt-dlp Windows x64 官方发行文件](https://github.com/yt-dlp/yt-dlp/releases/tag/2026.12.12)。yt-dlp 自身的许可见 `yt-dlp-LICENSE.txt`。包含第三方组件的官方 PyInstaller 可执行文件整体适用 GPL v3 或更新版本，全文见 `GPL-3.0.txt`，各组件的声明见 `yt-dlp-THIRD_PARTY_LICENSES.txt`。

对应版本的源码和构建文件

- [yt-dlp 2026.12.12 源码](https://github.com/yt-dlp/yt-dlp/tree/2026.12.12)
- [官方 Windows 发行文件构建流程及其配置](https://github.com/yt-dlp/yt-dlp/blob/2026.12.12/.github/workflows/build.yml)
- [对应版本的 YouTube EJS 组件](https://github.com/yt-dlp/ejs/tree/0.9.0)
- [所用 Python 3.14.11 的源码](https://www.python.org/downloads/release/python-31411/)
- Python 依赖的上游版权、项目地址和分发许可见 `yt-dlp-THIRD_PARTY_LICENSES.txt`。发行文件报告的主要可选依赖版本包括 PyCryptodome 3.24.2、Brotli 1.2.1、certifi 2026.11.20、curl_cffi 0.17.0、Mutagen 1.48.1、requests 2.34.2、urllib3 2.8.0、websockets 17.4 和 yt-dlp-ejs 0.9.0。

## FFmpeg 和 ffprobe 9.1 Essentials

这两个文件来自未经修改的 [Gyan.dev FFmpeg 9.1 Essentials x64 发行包](https://github.com/GyanD/codexffmpeg/releases/tag/9.1)。发行包按 GNU GPL 第 3 版分发，全文见 `GPL-3.0.txt`。构建版本、配置和所含外部库请参阅随包附带的原版 `FFmpeg-README.txt`。

对应版本的源码和外部库

- [FFmpeg 源码提交 74e4393595](https://github.com/FFmpeg/FFmpeg/tree/74e4393595)
- [构建提供方的外部库及其上游项目](https://www.gyan.dev/ffmpeg/builds/#libraries)

## Node.js v24.24.0

这是未经修改的官方 Windows x64 独立可执行文件，用于 yt-dlp 的 YouTube JavaScript 提取支持。许可证和第三方声明见 `Node.js-LICENSE.txt`。

- [官方 Node.js v24.24.0 发布和 SHA-256](https://nodejs.org/en/blog/release/v24.24.0)
- [Node.js v24.24.0 源码](https://github.com/nodejs/node/tree/v24.24.0)
