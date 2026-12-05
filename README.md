# Z-File-Selector

> 跨平台文件选择器：Rust 高效选择内核 + 平台原生界面组件。应用声明支持的扩展名，用户混合选择文件与文件夹，内核多线程扫描、增量呈现，最终交付一份可直接使用的路径清单。

**开发者**: zsz · **版本**: v0.2.0 · **许可证**: [GPL-3.0-or-later](LICENSE)

---

## 许可证

本程序基于 **GNU General Public License v3.0 (GPLv3)** 开源协议发布。

Copyright (C) 2026 zsz

This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public License as published by the Free Software Foundation, either version 3 of the License, or (at your option) any later version.

本程序分发时附带希望其有用的保证，但不提供任何担保；甚至不提供适销性或特定用途适用性的默示担保。详见 [LICENSE](LICENSE)。

---

## 系统要求

| 组件 | 要求 |
|---|---|
| Windows 桌面组件 / Demo | Windows 10 2004（19041）及以上，64 位 |
| 内核（Rust） | 无运行时依赖，单个 `file_selector_core.dll`（x86_64） |
| 自行编译内核 | Rust 1.85 及以上（stable） |
| 自行编译 Windows 组件 | .NET SDK 10 + Windows App SDK 1.7 |

## 下载安装

- 可复用组件随源码提供（见「目录结构」），在自己的 WinUI 3 项目中直接引用即可。
- Demo 可执行程序（自包含，解压即用）在 [Releases](https://github.com/zsz-of/Z-File-Selector/releases) 页面下载：解压后运行 `FileSelector.Demo.exe`，无需安装任何运行时。

## 项目简介

许多工具只需要用户「给一堆文件」，但让用户一个个挑文件既慢又容易漏。Z-File-Selector 把这件事做成一个可嵌入的组件：

- **两种输出模式**
  - **输出文件**：应用声明支持的扩展名；用户可混合添加文件夹与文件。直接选中的文件原样保留，文件夹被递归扫描，只收录扩展名匹配的文件。最终交付：文件路径清单。
  - **输出文件夹**：只能选择文件夹，直接交付文件夹路径清单。
- **高效内核（Rust）**：多线程并行扫描（默认 2 个文件夹同时扫描，最多 32，由应用指定）、增量事件推送、可随时取消；扫描线程与界面完全隔离。
- **增量界面**：列表按「名称 / 文件类型 / 状态」排序（名称按自然数顺序，文件夹永远排在文件前），列宽可拖动，文件太多也不会卡顿。

技术栈：Rust（内核）+ C# / WinUI 3（Windows 组件）+ C ABI / JSON（绑定层）。

## 功能特性

| 功能 | 说明 | 依赖 |
|---|---|---|
| 混合选择 | Windows 原生文件 / 文件夹选择器；文件对话框按扩展名过滤 | Windows App SDK |
| 多线程扫描 | 同时扫描的文件夹数可配置（1–32，默认 2）；删除 / 重扫时立即停止对应线程 | Rust 内核 |
| 状态可视化 | 已添加（绿）、正在扫描（黄）、等待中（灰）、不支持 / 排除项（红）；扫描中显示不确定进度条 | WinUI 3 |
| 排序 | 点击表头在名称 / 文件类型 / 状态间切换，正序 / 倒序；数字按自然数顺序 | Rust 内核 |
| 展开预览 | 文件夹行可展开查看将被传递的文件 | WinUI 3 |
| 勾选与批量操作 | 全选三态复选框、文件夹复选框随子项联动；右键删除 / 重新扫描（带图标，删除为红字） | WinUI 3 |
| 排除项 | 从文件夹中删除子项 → 标记为「排除项」置底显示，不传递给应用；重新扫描后恢复 | Rust 内核 |
| 安全删除确认 | 多选删除前弹出全屏对话框确认 | WinUI 3 |
| 去重与规范化 | 路径规范化后去重；不跟随符号链接 / Junction，避免目录环 | Rust 内核 |

## 目录结构

```
Z-File-Selector/
├── Core/
│   └── file-selector-core/          Rust 选择内核（唯一事实源）
│       ├── src/                     engine / scanner / protocol / ffi / natural / filetypes / paths / model
│       ├── include/file_selector_core.h   C ABI 头文件（契约文档）
│       ├── tests/                   集成测试
│       ├── Cargo.toml  Cargo.lock
├── Windows/
│   ├── FileSelector.sln
│   ├── Directory.Build.props        共享属性（目标框架、原生内核目录）
│   ├── build-core.ps1               编译内核并产出 file_selector_core.dll
│   ├── FileSelector.Core/           .NET 绑定层（P/Invoke + 后台事件线程，无 UI 依赖）
│   ├── FileSelector.WinUI/          可复用组件 FileSelectorControl
│   └── FileSelector.Demo/           演示应用
├── README.md  LICENSE  .gitignore
```

| 目录 / 文件 | 职责 |
|---|---|
| `Core/file-selector-core` | 输入源管理、多线程扫描、排序、排除、结果清单；导出 C ABI（UTF-8 JSON） |
| `Windows/FileSelector.Core` | 把 C ABI 包装成 .NET 类型：`CoreSession`、命令、事件 |
| `Windows/FileSelector.WinUI` | `FileSelectorControl`：表头 / 列宽 / 排序 / 行模板 / 状态胶囊 / 勾选 / 右键菜单 / 确认对话框 |
| `Windows/FileSelector.Demo` | 仅包含两种模式的选择器 + 扩展名输入框 + 线程数控件，用于演示与验收 |

### 在自己的项目中使用

1. 引用 `Windows/FileSelector.Core` 与 `Windows/FileSelector.WinUI` 两个项目。
2. 把编译好的 `file_selector_core.dll` 放在应用输出目录（运行 `build-core.ps1` 生成）。
3. 在页面中放置组件并读取结果：

```csharp
// XAML：<fs:FileSelectorControl x:Name="Selector"/>
// 代码：
Selector.Initialize(new FileSelectorOptions
{
    Mode = FileSelectorMode.Files,          // 或 Folders
    Extensions = new[] { ".jpg", ".png", ".pdf" },  // 留空 = 不限
    MaxScanThreads = 2                       // 1–32
});

// 需要清单时：
FileSelectorResult result = Selector.GetResult();
// result.Mode：Files / Folders；result.Paths：将传递给应用的绝对路径列表
```

### 从源码恢复开发环境

**前提**：Rust（stable）、.NET SDK 10、PowerShell 7。仅开发 Windows 组件时需要 Windows App SDK 1.7 运行时（框架依赖方式运行时）。

```powershell
# 1. 克隆
git clone https://github.com/zsz-of/Z-File-Selector.git
cd Z-File-Selector

# 2. 编译内核并产出原生库（输出到 Application/Core）
cd Windows
./build-core.ps1

# 3. 还原依赖（国内可加镜像源：dotnet restore -s https://mirrors.cloud.tencent.com/nuget/）
dotnet restore FileSelector.sln

# 4. 构建并运行 Demo
dotnet build FileSelector.sln -c Release
dotnet run --project FileSelector.Demo
```

开发模式热更新：XAML 使用 `x:Bind` 编译期绑定，修改界面后重新 `dotnet build` 即可；内核修改后重新执行 `build-core.ps1`。

## 运行方式

```powershell
cd Windows
./build-core.ps1
dotnet run --project FileSelector.Demo
```

首次运行：在顶部输入框填写支持的扩展名（用「，」或「,」分隔，留空表示不限），点击「选择文件夹」或「选择文件」添加内容，展开文件夹查看将被传递的文件，点击「获取清单」查看结果。

## 配置位置

本程序不读写任何配置文件，也不在系统其他位置创建目录。

## 开源引用

| 项目 | 用途 | 仓库 |
|---|---|---|
| serde / serde_json | 内核 JSON 序列化 | <https://github.com/serde-rs/serde> |
| Windows App SDK / WinUI 3 | Windows 原生界面 | <https://github.com/microsoft/WindowsAppSDK> |
| .NET | 绑定层运行时 | <https://github.com/dotnet/runtime> |
