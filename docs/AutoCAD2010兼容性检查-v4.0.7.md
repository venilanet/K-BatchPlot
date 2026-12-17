# MPlot 兼容 AutoCAD 2010 可行性与改动评估（只查未改）

- 日期：2026-12-16
- 检查对象：`MPlot/src` v4.0.7（52 个 .cs，目标 AutoCAD 2014 R19.1 / .NET 4.0 / C# 5）
- 目标：判断能否支持 AutoCAD 2010（R18.0），若要改要动哪些、风险在哪
- 状态：**只检查，未改任何代码**，等待确认

---

## 1. 结论

**可以兼容，但不是改个版本号。**
四类硬改（机械替换为主）+ 一类部署机制重做；最大不确定性是「2010 的 API 差异只能用 2010 的程序集编译才能确认」。
而且本机目前**既没有 .NET 3.5 运行时，也没有 2010 的 acdbmgd/acmgd**，所以现在编不了也验不了。

| 维度 | 2010 (R18.0) | 2014 (R19.1，当前) | 影响 |
|---|---|---|---|
| .NET | **3.5 SP1 (CLR 2.0)** | 4.0 (CLR 4) | 必须降目标框架，.NET 4.0 专属 API 全得换 |
| 托管程序集 | 只有 `acmgd` + `acdbmgd` | 多了 `accoremgd`（2013 起拆分） | `ApplicationServices.Core` 不存在 |
| 自动加载 | **不支持 `.bundle`（2013 起才支持）** | `.bundle` | 部署/安装器要另做一套 |
| 天正 | 64 位 T20 V3.0 官方支持 2010-2016 | 2013-2016 | 本机天正只有 `sys19x64`，**没有 `sys18x64`**，2010 平台没装 |
| 程序集版本 | 18.0 | 19.1 | — |

---

## 2. 本机现状（实测）

- 只装了 AutoCAD 2014：`D:\Program Files\Autodesk\AutoCAD 2014`；注册表仅 R19.1（R18.0 无）
- `C:\Windows\Microsoft.NET\Framework64\v3.5\mscorlib.dll` → **不存在**（.NET 3.5 功能未启用）
- `C:\Program Files (x86)\Reference Assemblies\Microsoft\Framework\.NETFramework` → **不存在**（无 3.5 参考程序集）
- 天正 `D:\软件\TElecT20V3` 只有 `sys19x64`，没有 `sys18x64`
- `D:\软件` 下只有 `autocad2014chinese64bit` 安装包，无 2010 安装包

**要动代码前必须补齐：** ① 开启 Windows 功能「.NET Framework 3.5(含 2.0/3.0)」；② 装 AutoCAD 2010 或至少拿到 2010 的 `acdbmgd.dll`/`acmgd.dll`。

---

## 3. 代码改造清单（量化）

| # | 项 | 数量 | 原因 | 改法 | 判定 |
|---|---|---|---|---|---|
| 1 | 工程目标框架 | csproj 1 处 | 3.5 → v4.0 组件无法加载进 CLR 2.0 | `TargetFrameworkVersion` 改 v3.5，去掉 `accoremgd`、`Microsoft.CSharp` 引用 | 必改 |
| 2 | `AcCore` 别名 | **20 处 / 20 文件** | `Autodesk.AutoCAD.ApplicationServices.Core` 2013 才存在 | 统一改回 `Autodesk.AutoCAD.ApplicationServices.Application`（acmgd）。已反射确认 2014 的 acmgd.Application 仍有 DocumentManager / SetSystemVariable / GetSystemVariable / UpdateScreen / Idle → **一封改法双向兼容** | 必改 |
| 3 | `string.IsNullOrWhiteSpace` | **74 处 / 15 文件** | .NET 4.0 才有 | 统一封一个 helper 替换 | 必改（机械） |
| 4 | `Tuple<,>` | **44 处 / 3 文件**（AttrReader / FrameScanner / FrameLibraryForm） | .NET 4.0 才引入 System.Tuple | 换自定义轻量 class（或 struct） | 必改（机械） |
| 5 | `dynamic` | **23 处 / 1 文件**（MenuBuilder 的 COM 菜单） | C# 4 特性，依赖 .NET 4.0 RuntimeBinder，3.5 不可用 | 改反射调用（InvokeMember）重写菜单构建 | 必改（工作量集中点） |
| 6 | `Path.Combine` 3 参 | 1 处（PdfMerger.cs） | 3 参重载 .NET 4.0 才有 | 嵌套两层 2 参 | 必改 |
| 7 | 可选参数默认值 | 14 处 / 6 文件 | C# 4 语法 | 用 C# 5 编译器对 3.5 目标编译可行（不依赖 4.0 运行时）；若用 v3.5 自带 C# 3 编译器则不行 | 需选编译方案 |
| 8 | 部署机制 | 安装器 + PackageContents | `.bundle` 2013 起支持 | 2010 改走 R18.0 注册表 demand-load 或 acad.lsp/acaddoc.lsp NETLOAD；安装器版本识别要认 18 | 必改（另一套） |
| 9 | 天正 2010 平台 | 本机缺 `sys18x64` | T20V3 安装时只装了 2013/2014 平台 | 重装/补装天正并勾 2010 支持 | 环境动作 |

补充：`Func<>` / `Action<>` 元数、`Enum.TryParse`、`File.ReadLines`、`Lazy`、`Task`、`ZipArchive`、`ConcurrentDictionary`、`IReadOnly*` 均已扫过 —— **0 处**，不用动。

---

## 4. 待 2010 程序集编译确认的 API（现在无法实证）

以下用法 2014 编译通过，2010 是否同签名需用 2010 的 `acdbmgd/acmgd` 编译一遍确认（判断为大概率有，但不能空口担保）：

- `Database.Insert(string, Database, bool)`（FrameBlockInserter）
- `Document.Database` 属性（84 处 `.Database` 引用里的大部分）
- `DocumentCollection.DocumentActivated` 事件
- `Editor.UpdateScreen()` / `Application.UpdateScreen()`
- `PlotSettingsValidator` / `PlotEngine` / `PlotInfo`
- `Document.LockDocument()`、`SendStringToExecute`、`Editor.Command`

---

## 5. 方案选择与风险

### 方案 A（推荐，若必须支持 2010）：双轨
- 保留现 2013-2024 的 .NET 4.0 + `.bundle` 通道不动
- 新增一个 2010 用的 net35 目标（条件编译 `#if CAD2010` 或独立工程），只改上表 1-8
- 风险：以后每次改动要顾两份；需回归 2014 全量 static_check + selftest(134 组)

### 方案 B（不推荐）：整个工程降到 .NET 3.5 / 单轨
- 一次改完，但丢掉 `.bundle` 与 2013+ 的现代 API，2014 用户部署也要改回旧加载方式

### 方案 C（不建议）：给 2010 强塞 .NET 4.0
- 改 acad.exe.config supportedRuntime 属非官方，2010 磁盘/许可也可能不支持，出了事没处说理

### 明确不在本次范围
- 不承诺 2010 真机验证结果（需 2010 环境；本机缺）
- 不碰 2013-2024 现有通道的既有逻辑（除非走方案 B）

---

## 6. 若要开工，需要的环境前提（你确认后我再动）

1. 开启 .NET Framework 3.5 功能（或允许我用 csc 4.0 对 3.5 程序集 + `/nostdlib` 编）
2. 装 AutoCAD 2010 或提供 2010 安装目录（至少 `acdbmgd.dll`、`acmgd.dll`）
3. 结论：先补 1+2 → 我改 → 静态检查 + selftest → 2010 真机验证（同样需要你点几下或开桌面控制）
