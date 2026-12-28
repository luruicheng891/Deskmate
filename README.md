# DeskMate · 桌面管家

一个常驻 Windows 桌面的轻量效率工具：**Dock 快速启动** + **启动台** + **文件夹面板（带自建文件预览）** + **桌面便签（AI 润色 & 分级待办）** + **桌面小组件（音乐歌词 / 系统监控）** + **全局搜索** + **可选任务栏接管**。

> 平台：Windows 10 19041+ / Windows 11，x64 · 运行时：.NET 8（安装包自带，无需另装） · 界面：WPF

![DeskMate 桌面全景](docs/screens/hero.png)

## 它在解决什么

桌面堆满文件夹、常用软件散落各处、开一个文件要在资源管理器里翻三层、顺手记个待办还要找外部笔记。
DeskMate 把常用入口收拢到底部/侧边 Dock，搭配启动台、双栏文件夹预览、轻便签与桌面状态小组件，让桌面保持清爽且顺手。

## 核心功能

### Dock（底部 / 左侧 / 右侧）

- 支持应用、文件夹、分组、分隔符，图标可自定义，支持拖拽排序与插入指示线。
- 内置快捷入口：启动台、桌面便签（单击显示/切换，双击新建）、文件夹面板。
- **点击已运行应用 = 切换或最小化窗口**；悬停图标弹出**实时 DWM 缩略图预览**，支持直接切换或关闭单个窗口（发送 `WM_CLOSE`，不强杀进程）。
- 支持自动隐藏、贴边停靠、全屏应用自动让路。

![Dock 实时窗口缩略图预览](docs/screens/dock-preview.png)

### 启动台

- 自动扫描开始菜单、公共桌面、注册表 `App Paths` 与自定义快捷方式目录，支持分类标签与常用排序。
- 支持**拼音首字母搜索**、子串、前缀、CamelCase 匹配。
- 右键支持打开文件位置、固定到 Dock、隐藏并在「已隐藏」页一键恢复。

### 文件夹面板（双栏就地预览）

左边浏览文件夹，右边就地看文件内容，支持框选多选、批量移到回收站、重命名、收藏、桌面文件虚拟归类（图片 / 文档 / 压缩包 / 其他，**不移动桌面原文件**）。

**自建内容预览**（不挂第三方 Shell COM 插件，不锁文件）：
- 文本 / 代码、Markdown、图片、PDF（`Windows.Data.Pdf` 高 DPI 渲染）、ZIP 目录列表、Office（`.docx` / `.xlsx` / `.pptx`）。
- 按住空格可弹出独立大图预览窗口（QuickLook 手感），松手收起。

| PDF 高清就地预览 | 文本 / 代码就地预览 |
| :---: | :---: |
| ![PDF 就地预览](docs/screens/folder-pdf-preview.png) | ![文本就地预览](docs/screens/folder-text-preview.png) |

### 桌面便签（多便签 · AI 润色 · 分级待办）

- 支持多张便签同时存在、5 色主题切换、置顶、Ctrl + 滚轮缩放字号、左下/右下双角自由缩放。
- **分级待办模式**：一键切换待办视图，支持高（红）/ 中（橙）/ 低（蓝）优先级自动排序、双击行内编辑、完成勾选划线。
- **AI 润色（可选）**：兼容 OpenAI 协议（内置 DeepSeek / OpenAI / 硅基流动 / 本地 Ollama 预设），支持润色、精简、整理待办、扩写与一键撤销。API Key 使用 Windows DPAPI 加密存储，导出配置时自动剔除。

| 便签正文与 AI 润色 | 分级待办模式 |
| :---: | :---: |
| ![便签正文模式](docs/screens/sticky-note.png) | ![便签分级待办模式](docs/screens/sticky-todo.png) |

### 桌面小组件

- **音乐小组件**：读取系统 SMTC 媒体信息，自动匹配歌词与封面，支持根据壁纸自动取色、图钉置顶与锁定位置。
- **系统监控小组件**：实时监控 CPU / 内存 / GPU 占用与趋势折线，提供一键安全释放闲置工作集内存。
- 支持 `Win + D` 显示桌面后保持在桌面层可见。

### 全局搜索

默认 `Alt + Space` 呼出，统一检索应用、受管文件夹、桌面文件与目录内文件，同样支持拼音首字母。

### 任务栏遮罩 / 自建任务栏（可选，默认关闭）

- **任务栏遮罩**：仅覆盖系统任务栏左侧图标区，使用壁纸原图自适应帧差填充，不改系统设置。
- **自建任务栏**：可选用自建状态条接管系统任务栏，或启用「保留右侧系统托盘」模式；配套独立看门狗 `DeskMateGuard.exe`，即使主进程异常退出也会自动还原系统任务栏（也可运行 `DeskMate.exe --restore-system` 手动还原）。

## 隐私与网络说明

- **无任何遥测、统计或后台静默上报**。
- 程序仅在以下两种你**主动触发或开启**的场景访问网络：
  1. 在便签中点击 **AI 润色** 时，向你在设置中填写的 `AI 接口地址` 发送当前便签正文。
  2. 开启 **音乐小组件** 时，向公开歌词服务（LRCLIB / 网易云公开接口）请求当前曲目歌词与专辑封面。
- 所有用户数据仅保存在 `%APPDATA%\DeskMate\`，卸载时可自主选择是否一并清理。

## 安装与开发

### 直接安装

前往 [Releases](https://github.com/luruicheng891/Deskmate/releases) 下载 `DeskMate-Setup-1.0.0.exe` 安装（安装到当前用户目录，无需管理员权限）。

> **关于 Windows SmartScreen / 杀软提示**：个人开源项目暂未购买商业代码签名证书，首次运行安装包时 Windows 可能会弹出 SmartScreen 提示，点击「更多信息 → 仍要运行」即可。此外，音乐小组件在读取网易云桌面端播放进度时会以只读方式查询目标进程信息，如安全软件提示拦截可选择放行或关闭音乐小组件。

### 从源码构建

```bash
git clone https://github.com/luruicheng891/Deskmate.git
cd Deskmate
dotnet run --project src/DeskMate.App
```

打包独立安装程序（需要 .NET 8 SDK 与 Inno Setup 6）：

```powershell
powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1
```

运行测试与界面冒烟自检：

```bash
dotnet test -c Release
src/DeskMate.App/bin/Debug/net8.0-windows10.0.22621.0/DeskMate.exe --smoke-test
```

## 已知限制（v1.0）

- 布局与停靠目前主要针对主显示器优化（多显示器独立 Dock 计划在后续版本支持）。
- 暂不枚举 UWP / Microsoft Store 沙盒应用。
- 仅支持现代 Office 格式（`.docx` / `.xlsx` / `.pptx`），不支持旧版二进制 `.doc` / `.xls` / `.ppt`。

## 许可证

本项目采用 [MIT License](LICENSE) 开源。第三方开源组件与致谢见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。
