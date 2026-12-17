# 第三方组件与许可说明

本程序「IPFS 媒体库」（程序集 `IPFSMediaLibrary`，版本 0.5.7）整体以 **GNU General Public License v3.0 或更高版本（GPL-3.0-or-later）** 发布，许可证全文见根目录 `LICENSE`，也可从 <https://www.gnu.org/licenses/gpl-3.0.html> 获取。

本程序使用了以下第三方组件。各组件的版权归其各自作者所有，本程序仅在遵守其许可条款的前提下使用。

## 组件清单

| 组件 | 版本 | 许可证 | 获取地址 |
|---|---|---|---|
| Avalonia | 12.1.4 | MIT | https://www.nuget.org/packages/Avalonia |
| Avalonia.Desktop | 12.1.4 | MIT | https://www.nuget.org/packages/Avalonia.Desktop |
| Avalonia.Themes.Fluent | 12.1.4 | MIT | https://www.nuget.org/packages/Avalonia.Themes.Fluent |
| Avalonia.Fonts.Inter | 12.1.4 | MIT | https://www.nuget.org/packages/Avalonia.Fonts.Inter |
| CommunityToolkit.Mvvm | 8.4.2 | MIT | https://www.nuget.org/packages/CommunityToolkit.Mvvm |
| LibVLCSharp | 3.10.2 | LGPL-2.1-or-later | https://www.nuget.org/packages/LibVLCSharp |
| LibVLCSharp.Avalonia | 3.10.2 | LGPL-2.1-or-later | https://www.nuget.org/packages/LibVLCSharp.Avalonia |
| VideoLAN.LibVLC.Windows（VLC 3.0.24 原生库与插件） | 3.0.24 | LGPL-2.1-or-later（部分插件为 GPLv2-or-later） | https://www.nuget.org/packages/VideoLAN.LibVLC.Windows |
| sqlite-net-pcl | 1.11.285 | MIT | https://www.nuget.org/packages/sqlite-net-pcl |
| SQLitePCLRaw.core | 3.0.3 | Apache-2.0 | https://www.nuget.org/packages/SQLitePCLRaw.core |
| SQLitePCLRaw.provider.e_sqlite3 | 3.0.3 | Apache-2.0 | https://www.nuget.org/packages/SQLitePCLRaw.provider.e_sqlite3 |
| SkiaSharp | 3.119.4 | MIT | https://www.nuget.org/packages/SkiaSharp |
| HarfBuzzSharp | 8.3.1.3 | MIT | https://www.nuget.org/packages/HarfBuzzSharp |
| Microsoft .NET 8 运行时 | 8.0 | MIT | https://github.com/dotnet/runtime |
| kubo（IPFS 节点，随包为 `Node/ipfs.exe`） | 0.43.1 | Apache-2.0 / MIT（双许可） | https://github.com/ipfs/kubo |

## 许可证全文

- GPL-3.0：`LICENSE`、`licenses/GPL-3.0.txt`
- LGPL-2.1：`licenses/LGPL-2.1.txt`
- Apache-2.0：`licenses/Apache-2.0.txt`

## libvlc（LGPL-2.1-or-later）合规说明

1. 本程序以**未修改的独立动态链接库**形式分发 libvlc：`libvlc/win-x64` 目录下的 `libvlc.dll`、`libvlccore.dll` 与 `plugins` 目录。未对 VLC 原生代码做任何修改。
2. 用户可以自行替换上述动态库文件，以使用修改后的 libvlc 版本；本程序不阻止或限制此类替换。
3. libvlc 与 VLC 插件均以独立文件形式随包提供，不进行静态链接或单文件封装。
4. VLC 3.0.24 对应源码可从 <https://download.videolan.org/pub/videolan/vlc/3.0.24/> 获取。
5. LibVLCSharp 源码可从 <https://code.videolan.org/videolan/LibVLCSharp> 获取。
6. VLC 插件中包含部分 GPLv2-or-later 模块；本程序整体已按 GPL-3.0-or-later 发布，与该类模块兼容。

## kubo（Apache-2.0 / MIT）说明

1. 本程序以**未修改的原始可执行文件**形式分发 kubo 0.43.1：`Node/ipfs.exe`。本程序不修改、不静态链接该程序，仅通过命令行与 HTTP API 调用。
2. kubo 由 Protocol Labs / IPFS 社区开发，采用 Apache License 2.0 与 MIT 双许可，接收者可任选其一遵守。
3. kubo 对应源码可从 <https://github.com/ipfs/kubo> 获取；0.43.1 版本标签为 `v0.43.1`。
4. 用户可以用任意兼容版本的 `ipfs.exe` 替换 `Node/ipfs.exe`，本程序不阻止或限制此类替换。
5. 程序目录下的 `Repo` 由 kubo 创建与维护，其中的节点密钥与数据归使用者所有。

## MIT 许可证文本

以下 MIT 许可条款适用于上表中标记为 MIT 的组件，各组件版权归其各自版权持有人所有：

```text
Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```
