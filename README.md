# Focus!Minecraft Launcher

[![启动器 ZIP 累计下载量](https://raw.githubusercontent.com/Voltucit/FocusMinecraft-Launcher/download-stats/downloads.svg)](https://github.com/Voltucit/FocusMinecraft-Launcher/releases)

FMLauncher 是一款面向 Windows 的 Minecraft Java 版启动器。你可以为原版生存和模组整合包分别设置 Java、内存和游戏目录，在同一个窗口里找 Mod、管理存档，或邀请朋友联机。

[下载 Windows x64 版](https://github.com/Voltucit/FocusMinecraft-Launcher/releases/latest) · [更新日志](CHANGELOG.md) · [问题反馈](https://github.com/Voltucit/FocusMinecraft-Launcher/issues)

## 第一次启动

1. 在 Windows 10 或 11（x64）上安装 [.NET 10 桌面运行时](https://dotnet.microsoft.com/zh-cn/download/dotnet/10.0)（.NET Desktop Runtime，x64）。已安装可跳过这一步。
2. 从发布页下载 `FMLauncher-<版本号>-win-x64.zip`，解压到有写入权限的文件夹，运行 `FocusMinecraftLauncher.exe`。
3. 打开「账号」，登录 Microsoft 账号或添加离线账号。
4. 在主页打开「版本选择」，按下表添加游戏。

| 你想玩什么 | 操作 |
| --- | --- |
| 新装原版或模组版 | 点击「安装游戏」，选择 Minecraft 版本，按需搭配 Forge、NeoForge、Fabric 或 OptiFine。 |
| 已经装好的游戏 | 点击「添加已有文件夹」，选择 `.minecraft`、`versions` 或单个版本目录。 |
| 下载好的整合包 | 点击「导入整合包」，选择 Modrinth 的 `.mrpack` 或 CurseForge 的 `.zip`。也可以直接把整合包拖进窗口。 |

选好版本后，回到主页点击「开始游戏」。启动器会匹配可用的 Java，检查游戏文件并补全缺失或损坏的资源。缺少合适的 Java 时，可以按提示下载，或手动选择本机的 `java.exe`。

## 找 Mod，搭配整合包

在「下载 → Mod」按游戏版本和加载器筛选。开启中文名后，输入“自定义联机”就能找到“自定义局域网联机”。来源选「全部」时，同一个 Mod 在 Modrinth 和 CurseForge 上的发布版本会汇总到「选择版本」里，方便查找适合旧版游戏的文件。

在「版本设置」里可以批量启用或禁用 Mod，检查 Mod、资源包和光影包的更新。调整整合包前，可以在「备份」里将 Mod、配置和存档一起打包，之后按需还原。也可以开启启动前自动备份。

## 探索存档，和朋友联机

- **查看地图**　打开「版本设置 → 存档管理 → 查看地图」，拖动或缩放主世界地图，定位玩家最后的位置，右键标记基地和探索目标。
- **邀请朋友**　在「联机」页创建房间，点击「复制邀请信息」发给朋友。朋友在「加入房间」里粘贴邀请信息即可加入。房间内可以查看成员和连接延迟。
- **分享整合包**　在「版本设置 → 导出」中选择要分享的文件，将当前游戏打包发给朋友。

## 个性化与快捷启动

- 在「设置 → 主题 → 主页布局」选择「自定义布局」，点击「编辑布局」即可在主页拖动和缩放组件。编辑组件时先显示常用设置，搜索框也能找到高级设置。
- 在「设置 → 启动器皮肤」管理主页方案。把 `.fmlskin` 文件拖入主窗口即可预览，点击「完成」后应用。
- 在「账号」页拖动 3D 玩家模型，从不同角度预览皮肤、披风和行走动作。
- 在「设置 → 主题」选择背景，也可以使用 Wallpaper Engine 壁纸，开启静态模式后只显示预览画面。
- 在「设置 → 其他 → 启动器」开启「最小化到系统托盘」。最小化后，单击托盘图标即可切换版本、查看下载进度或启动游戏，双击可还原完整窗口。

## 常用操作

| 需要做什么 | 在哪里操作 |
| --- | --- |
| 继续上次中断的安装 | 在「任务记录」中点击「继续安装」，复用已通过校验的文件。 |
| 找到当前版本的存档和 Mod | 打开「版本设置 → 概览 → 游戏文件夹」，存档在 `saves`，Mod 在 `mods`。 |
| 清理缓存 | 在「设置 → 其他 → 资源缓存」查看磁盘占用，预览并选择要清理的内容。 |
| 更新启动器 | 在「更多」中点击「检查更新」，下载完成后选择「重启并更新」。 |

检查和下载启动器更新时优先直连 GitHub。直连缓慢或失败时，启动器可通过 [GH-Proxy](https://gh-proxy.com/docs/github-accelerator) 获取公开的更新附件。节点会收到你的 IP 地址和请求路径。启动器会验证更新清单的签名、更新包和解压后的文件。

## 反馈问题

安装或启动失败时，点「查看错误详情」查看出错阶段、原因和处理建议。提交 [Issue](https://github.com/Voltucit/FocusMinecraft-Launcher/issues/new) 时，请附上启动器版本、游戏版本、复现步骤和错误编号。需要提供日志时，可以先预览诊断包，确认内容后再导出 ZIP。

## 源码与许可

Copyright (c) 2026 Voltucit

FMLauncher 及其更新器采用 [GNU 通用公共许可证第 3 版](LICENSE)，仅适用第 3 版（`GPL-3.0-only`）。你可以使用、修改、销售和分发启动器。分发改版时，请保留版权和许可声明，注明修改及日期，并按同一协议向接收者提供完整的对应源码，包括必要的构建脚本。此前已按 MIT 许可发布的副本仍适用原许可。

在 [发布页](https://github.com/Voltucit/FocusMinecraft-Launcher/releases) 找到对应版本，选择 **Source code (zip)** 下载源码。自行构建时使用 Windows、.NET 10 SDK 和自己的 Microsoft 应用客户端 ID，通过环境变量 `FMLAUNCHER_MICROSOFT_CLIENT_ID` 提供该 ID。


