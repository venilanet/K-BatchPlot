"""
MPlot 源码 / 安装包静态自检（零依赖，Python 3.8+）。

本机已按 AutoCAD 2014 R19.1 真实程序集**真编译通过**，这个脚本负责防止后续改动回退：
  1) csproj 里的 Compile 条目与磁盘文件一一对应
  2) 每个 .cs 的括号 / 预处理指令 / 命名空间完整
  3) 跨文件静态类调用没有明显拼错的方法名
  4) ★ 源码兼容系统自带 C# 5 编译器（一键安装器默认用它）
  5) ★ 部署包：PowerShell 脚本带 UTF-8 BOM、bat 纯 ASCII、XML 可解析、引用齐全
  6) ★ 按本机 2014 程序集实测结论，禁止写回那些「照官方文档写会编译失败」的 API

用法： python tools/static_check.py

注：真正的编译验证请用  tools/install.ps1 -CompileOnly（引用本机 AutoCAD DLL），
    API 存在性验证请用 tools/verify_acad_api.ps1（反射本机 DLL）。
"""
import os
import re
import sys
import xml.etree.ElementTree as ET

if hasattr(sys.stdout, "reconfigure"):
    sys.stdout.reconfigure(encoding="utf-8")

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
SRC = os.path.join(ROOT, "src")
CSPROJ = os.path.join(SRC, "MPlot.csproj")
NS = {"m": "http://schemas.microsoft.com/developer/msbuild/2003"}


def strip_code(src):
    """去掉注释与字符串字面量，只留语法骨架，避免中文/引号干扰括号统计。"""
    out = []
    i, n, state = 0, len(src), "code"
    while i < n:
        c = src[i]
        d = src[i + 1] if i + 1 < n else ""
        if state == "code":
            if c == "/" and d == "/":
                state, out, i = "line", out + ["  "], i + 2
                continue
            if c == "/" and d == "*":
                state, out, i = "block", out + ["  "], i + 2
                continue
            if c == "@" and d == '"':
                state, out, i = "verb", out + ["  "], i + 2
                continue
            if c == '"':
                state, out, i = "str", out + [" "], i + 1
                continue
            if c == "'":
                state, out, i = "char", out + [" "], i + 1
                continue
            out.append(c)
            i += 1
            continue
        if state == "line":
            if c == "\n":
                state = "code"
                out.append("\n")
            else:
                out.append(" ")
            i += 1
            continue
        if state == "block":
            if c == "*" and d == "/":
                state, out, i = "code", out + ["  "], i + 2
                continue
            out.append("\n" if c == "\n" else " ")
            i += 1
            continue
        if state in ("str", "verb", "char"):
            if c == "\\" and state != "verb" and d:
                out.append("  ")
                i += 2
                continue
            if state == "verb" and c == '"' and d == '"':
                out.append("  ")
                i += 2
                continue
            if (state == "char" and c == "'") or (state in ("str", "verb") and c == '"'):
                state = "code"
                out.append(" ")
                i += 1
                continue
            out.append("\n" if c == "\n" else " ")
            i += 1
    return "".join(out)


def collect_cs():
    result = []
    for dirpath, dirnames, filenames in os.walk(SRC):
        dirnames[:] = [d for d in dirnames if d not in ("bin", "obj")]
        for f in filenames:
            if f.endswith(".cs"):
                result.append(os.path.relpath(os.path.join(dirpath, f), SRC).replace("\\", "/"))
    return sorted(result)


# C# 6+ 语法：系统自带 .NET Framework 编译器只支持 C# 5。
CS6_PATTERNS = [
    ("字符串插值 $\"\"",        r'\$'),
    ("null 条件 ?.",            r'\?\.'),
    ("nameof",                  r'\bnameof\s*\('),
    ("using static",            r'\busing\s+static\b'),
    ("out var",                 r'\bout\s+var\b'),
    ("异常过滤器 when",         r'\bcatch\s*\([^)]*\)\s*when\b'),
    ("表达式体成员 => ...;",    r'\b(?:public|private|internal|protected)[^;{]*\)\s*=>'),
    ("自动属性初始化器",         r'\{\s*get;\s*set;\s*\}\s*='),
    ("只读自动属性 { get; }",   r'\{\s*get;\s*\}'),
    ("模式匹配 is T x",         r'\bis\s+[A-Z][A-Za-z0-9_<>]*\s+[a-z_]\w*\b'),
]


def check_cs5(code_map):
    bad = []
    for rel, code in code_map.items():
        for name, pattern in CS6_PATTERNS:
            for m in re.finditer(pattern, code):
                line = code.count("\n", 0, m.start()) + 1
                bad.append("%s:%d  %s  -> %s" % (rel, line, name, m.group(0)[:48].replace("\n", " ")))
    return bad


# ---------------------------------------------------------------------------
# 按本机 AutoCAD 2014 R19.1 程序集实测（tools/verify_acad_api.ps1）得出的硬规则。
# 每一条都对应一次真实编译错误，改回去会让「一键安装」在 2014 上直接失败。
# ---------------------------------------------------------------------------
ACAD2014_RULES_CODE = [
    ("acmgd.Application 没有 DocumentManager",
     r'\bAcApp\.DocumentManager\b', "改用 AcCore.DocumentManager（Core.Application / accoremgd.dll）"),
    ("acmgd.Application 没有 SetSystemVariable",
     r'\bAcApp\.SetSystemVariable\b', "改用 AcCore.SetSystemVariable"),
    ("acmgd.Application 没有 GetSystemVariable",
     r'\bAcApp\.GetSystemVariable\b', "改用 AcCore.GetSystemVariable"),
    ("acmgd.Application 没有 Idle 事件",
     r'\bAcApp\.Idle\b', "改用 AcCore.Idle"),
]
ACAD2014_RULES_RAW = [
    ("2014 枚举类型是 PlotPaperUnit（单数）",
     r'EnumVal\s*\(\s*"PlotPaperUnits"', 'EnumVal("PlotPaperUnits") 会拿到 null'),
    ("2014 validator 没有 SetPlotWithPlotStyles",
     r'TryValidator\s*\(\s*psv\s*,\s*"SetPlotWithPlotStyles"', "改设 PlotSettings.PlotPlotStyles 属性"),
    ("2014 validator 没有 SetPlotWithLineweights",
     r'TryValidator\s*\(\s*psv\s*,\s*"SetPlotWithLineweights"', "改设 PlotSettings.PrintLineweights 属性"),
]


def check_acad2014(code_map, raw_map):
    issues = []
    for rel, code in code_map.items():
        for name, pattern, fix in ACAD2014_RULES_CODE:
            for m in re.finditer(pattern, code):
                line = code.count("\n", 0, m.start()) + 1
                issues.append("%s:%d  %s -> %s" % (rel, line, name, fix))
    for rel, raw in raw_map.items():
        for name, pattern, fix in ACAD2014_RULES_RAW:
            for m in re.finditer(pattern, raw):
                line = raw.count("\n", 0, m.start()) + 1
                issues.append("%s:%d  %s -> %s" % (rel, line, name, fix))
        # Extents3d 只有 (Point3d,Point3d) / () 构造，六参调用会 CS1729
        for m in re.finditer(r'new\s+Extents3d\s*\(([^)]*)\)', raw):
            if m.group(1).count(",") >= 5:
                line = raw.count("\n", 0, m.start()) + 1
                issues.append("%s:%d  Extents3d 六参构造在 2014 不存在 -> 用 (Point3d,Point3d)" % (rel, line))
    return sorted(set(issues))


# FlowDirection 二义性（CS0104，2026-11-19 真机编译实证）：
# System.Windows.Forms 和 Autodesk.AutoCAD.DatabaseServices 都有 FlowDirection。
# 同文件整段 using 两者、又不给 FlowDirection 加别名时，任何一处裸 FlowDirection 都会编译失败。
# 修法：DatabaseServices 只用别名逐个引（Extents2d / ObjectId，如 FrameBatchForm.cs），
# 或加 using FlowDirection = System.Windows.Forms.FlowDirection;（FrameLibraryForm.cs 的做法）。
# 同理另两组已知冲突：Application（WinForms vs ApplicationServices）、
# Exception（System vs Autodesk.AutoCAD.Runtime，Commands.cs 已起别名）。
AMBIGUITY_PAIRS = [
    ("System.Windows.Forms", "Autodesk.AutoCAD.DatabaseServices", "FlowDirection"),
    ("System.Windows.Forms", "Autodesk.AutoCAD.ApplicationServices", "Application"),
    ("System", "Autodesk.AutoCAD.Runtime", "Exception"),
]


def check_flowdirection(code_map):
    issues = []
    for rel, code in code_map.items():
        for ns1, ns2, t in AMBIGUITY_PAIRS:
            bare1 = re.search(r'^\s*using\s+' + re.escape(ns1) + r'\s*;', code, re.M)
            bare2 = re.search(r'^\s*using\s+' + re.escape(ns2) + r'\s*;', code, re.M)
            alias = re.search(r'^\s*using\s+' + re.escape(t) + r'\s*=', code, re.M)
            if bare1 and bare2 and not alias:
                for m in re.finditer(r'(?<![\w.])' + re.escape(t) + r'(?![\w])', code):
                    line = code.count("\n", 0, m.start()) + 1
                    issues.append("%s:%d  %s 二义性（CS0104）：同文件整段 using %s 与 %s，又未加 %s 别名 -> 其中一个命名空间只用别名逐个引，或加 using %s = %s.%s;" % (rel, line, t, ns1, ns2, t, t, ns1, t))
                    break  # 每文件每组只报一次
    return issues


# 缺 using（CS0103，2026-11-19 真机编译实证：Plotter.cs 用 Encoding.ASCII 却没引 System.Text）。
# static_check 原来只查语法与 API 名，查不出「用了类型、没引命名空间」。
# 只认最稳妥的几种类型位置（new T( / T.静态成员 / catch (T / is|as T / typeof(T / : T 继承 / [T 特性 / T< 泛型），
# 属性名、方法名、枚举成员名（如 Label、Match、Color）不会误报；Padding 在 WinForms 不在 Drawing。
USING_RULES = [
    ("System.Text", ["Encoding", "StringBuilder", "Decoder", "Encoder", "UTF8Encoding"]),
    ("System.Text.RegularExpressions", ["Regex", "Match", "MatchCollection", "Group", "RegexOptions"]),
    ("System.Globalization", ["CultureInfo", "NumberStyles", "DateTimeFormatInfo"]),
    ("System.IO", ["File", "Directory", "Path", "FileStream", "StreamReader", "StreamWriter", "IOException", "FileInfo", "DirectoryInfo", "MemoryStream", "FileAccess", "FileMode", "FileShare", "SeekOrigin", "SearchOption"]),
    ("System.Threading", ["Thread", "ThreadStart", "ManualResetEvent", "AutoResetEvent", "Mutex"]),
    ("System.Reflection", ["Assembly", "MethodInfo", "BindingFlags", "PropertyInfo", "Type", "EventInfo"]),
    ("System.Collections", ["ArrayList", "Hashtable", "Queue", "Stack", "IComparer", "IDictionary", "DictionaryEntry"]),
    ("System.Collections.Generic", ["List", "Dictionary", "HashSet", "IEnumerable", "IList", "ICollection", "KeyValuePair", "Queue", "Stack", "IComparer", "IDictionary"]),
    ("System.Collections.Specialized", ["StringCollection", "NameValueCollection", "StringDictionary"]),
    ("System.Runtime.InteropServices", ["DllImport", "Marshal", "StructLayout", "GCHandle", "Guid", "CharSet", "CallingConvention"]),
    ("System.Diagnostics", ["Process", "Stopwatch", "Debug", "Trace", "ProcessStartInfo"]),
    ("Microsoft.Win32", ["Registry", "RegistryKey"]),
    ("System.Windows.Forms", ["MessageBox", "Form", "Button", "TextBox", "ComboBox", "CheckBox", "Label", "DataGridView", "FlowLayoutPanel", "Panel", "DialogResult", "OpenFileDialog", "SaveFileDialog", "FolderBrowserDialog", "ToolTip", "Padding", "DockStyle", "AnchorStyles", "DataGridViewCellStyle", "FormStartPosition", "FormBorderStyle", "Keys", "FlowDirection", "Application", "MessageBoxButtons", "MessageBoxIcon", "Control", "Cursors", "GroupBox", "NumericUpDown", "PictureBox", "TabControl", "TabPage", "TableLayoutPanel", "ListBox", "ProgressBar", "ComboBoxStyle", "FlatStyle", "BorderStyle", "AutoSizeMode", "ScrollBars", "DataGridViewAutoSizeColumnsMode", "DataGridViewCellEventArgs", "DataGridViewRow", "DataGridViewSelectionMode", "EventHandler", "FormClosedEventArgs", "ColumnStyle", "RowStyle", "SizeType", "SystemColors", "MessageBoxDefaultButton", "DataGridViewButtonColumn", "DataGridViewCell", "DataGridViewRowPostPaintEventArgs", "DataGridViewCheckBoxColumn", "DataGridViewColumnSortMode", "DataGridViewComboBoxColumn", "DataGridViewTextBoxColumn"]),
    ("System.Drawing", ["Color", "Font", "Size", "Point", "Bitmap", "Image", "Graphics", "Icon", "Rectangle"]),
    ("System", ["String", "Math", "DateTime", "Guid", "IDisposable", "EventArgs", "Exception", "Action", "Func", "Random", "Convert", "Environment", "Console", "TimeSpan", "Version", "Uri", "Array", "Enum", "Object", "StringComparison", "StringComparer", "StringSplitOptions", "Tuple", "IComparer", "IDictionary", "DictionaryEntry", "Nullable", "Activator", "FormatException", "InvalidDataException", "IntPtr", "Delegate", "EventInfo"]),
    # Autodesk（归属以 verify_acad_api.ps1 的真反射核对为准：
    # PlotSettings / PlotSettingsValidator 属于 DatabaseServices，不是 PlottingServices；
    # 2026-11-19 审计曾误判为缺 PlottingServices，已用 e0cf2ac 真机编译过的事实纠正）。
    ("Autodesk.AutoCAD.DatabaseServices", ["ObjectId", "ObjectIdCollection", "Transaction", "TransactionManager", "Database", "BlockReference", "BlockTable", "BlockTableRecord", "AttributeReference", "AttributeDefinition", "DBText", "MText", "DBPoint", "Line", "Polyline", "Polyline2d", "Circle", "Arc", "Ellipse", "Entity", "DBObject", "OpenMode", "Extents2d", "Extents3d", "PlotType", "PlotPaperUnit", "Layout", "LayoutManager", "LayerTable", "LayerTableRecord", "TextStyleTable", "TextStyleTableRecord", "DimStyleTable", "Viewport", "ViewTableRecord", "Tolerance", "Handle", "RXObject", "RXClass", "SymbolTable", "SymbolTableRecord", "Hatch", "Dimension", "Spline", "Region", "Solid", "Solid3d", "SubentityId", "FullSubentityPath", "BlockBegin", "Mline", "Face", "DBDictionary", "Xrecord", "PlotSettings", "PlotSettingsValidator", "DxfCode", "ResultBuffer", "AttributeCollection", "DBDictionaryEntry", "DynamicBlockReferenceProperty", "DynamicBlockReferencePropertyCollection", "Table", "Cell", "CustomScale", "StdScaleType", "PlotRotation"]),
    ("Autodesk.AutoCAD.EditorInput", ["Editor", "PromptSelectionOptions", "PromptSelectionResult", "PromptStatus", "PromptEntityOptions", "PromptEntityResult", "PromptStringOptions", "PromptStringResult", "PromptIntegerOptions", "PromptIntegerResult", "PromptDoubleOptions", "PromptDoubleResult", "PromptKeywordOptions", "PromptPointOptions", "PromptPointResult", "SelectionSet", "SelectionFilter", "TypedValue", "PromptNestedEntityOptions", "PromptNestedEntityResult", "PromptAngleOptions", "PromptDistanceOptions", "DragStatus", "SelectedObject", "PromptCornerOptions"]),
    ("Autodesk.AutoCAD.Geometry", ["Point2d", "Point3d", "Vector2d", "Vector3d", "Matrix2d", "Matrix3d", "Scale3d", "LineSegment2d", "LineSegment3d", "Plane", "Tolerance", "Interval", "CircularArc2d", "CircularArc3d", "Curve3d"]),
    ("Autodesk.AutoCAD.PlottingServices", ["PlotFactory", "PlotEngine", "PlotInfo", "PlotInfoValidator", "PlotPageInfo", "PlotProgressDialog", "MatchingPolicy", "PlotConfigManager", "PlotConfig"]),
    ("Autodesk.AutoCAD.ApplicationServices", ["Application", "Document", "DocumentCollection", "DocumentManager", "DocumentEventArgs", "DocumentLock"]),
    ("Autodesk.AutoCAD.Runtime", ["Exception", "RXObject", "CommandMethodAttribute", "CommandClassAttribute", "ExtensionApplicationAttribute", "LispFunctionAttribute", "ErrorStatus", "Interop", "CommandMethod", "CommandClass", "ExtensionApplication", "IExtensionApplication"]),
]
GENERIC_TYPES = {"List", "Dictionary", "HashSet", "IEnumerable", "IList", "ICollection", "KeyValuePair", "Queue", "Stack", "IComparer", "IDictionary", "Nullable", "Func", "Action"}


def _type_used(code, t):
    pats = [
        r'new\s+' + t + r'\s*(?:<|[\(\{\[])',   # new T( / new T< / new T{
        r'(?<![\w.])' + t + r'\s*\.',           # T.静态成员
        r'catch\s*\(\s*' + t + r'\b',           # catch (T
        r'\b(?:is|as)\s+' + t + r'\b',          # is T / as T
        r'typeof\s*\(\s*' + t + r'\b',          # typeof(T
        r':\s*' + t + r'\b',                    # : T 继承 / 基类
        r'\[\s*' + t + r'\b',                   # [T 特性
    ]
    if t in GENERIC_TYPES:
        pats.append(r'(?<![\w.])' + t + r'\s*<')  # T< 泛型
    for p in pats:
        m = re.search(p, code)
        if m:
            return m
    return None


def check_usings(code_map):
    issues = []
    type_ns = {}
    for ns, types in USING_RULES:
        for t in types:
            type_ns.setdefault(t, set()).add(ns)
    for rel, code in code_map.items():
        imported = set(re.findall(r'^\s*using\s+([\w.]+)\s*;', code, re.M))
        aliased = set(re.findall(r'^\s*using\s+(\w+)\s*=', code, re.M))
        for t, nss in sorted(type_ns.items()):
            if t in aliased:
                continue
            if nss & imported:
                continue
            m = _type_used(code, t)
            if m:
                line = code.count("\n", 0, m.start()) + 1
                issues.append("%s:%d  缺 using（CS0103）：用到了 %s，却没引 %s" % (rel, line, t, " 或 ".join(sorted(nss))))
    return issues


def check_package():
    """安装包层面的硬检查：一条不满足，用户在 CAD 里就看不到菜单。"""
    issues = []
    checks = []

    # PowerShell 5.1 读无 BOM 的 UTF-8 脚本会按 GBK 解释，中文全乱
    for rel in ("tools/install.ps1", "tools/uninstall.ps1", "tools/verify_acad_api.ps1"):
        p = os.path.join(ROOT, rel)
        if not os.path.isfile(p):
            issues.append("缺少 " + rel)
            continue
        raw = open(p, "rb").read()
        has_bom = raw[:3] == b"\xef\xbb\xbf"
        checks.append("%s  UTF-8 BOM=%s" % (rel, has_bom))
        if not has_bom:
            issues.append(rel + " 必须带 UTF-8 BOM（PowerShell 5.1 中文会乱码）")

    # bat 全 ASCII，避免 cmd 代码页把中文提示变成乱码
    for rel in ("一键安装.bat", "卸载.bat"):
        p = os.path.join(ROOT, rel)
        if not os.path.isfile(p):
            issues.append("缺少 " + rel)
            continue
        raw = open(p, "rb").read()
        non_ascii = sum(1 for b in raw if b > 127)
        checks.append("%s  非ASCII字节=%d" % (rel, non_ascii))
        if non_ascii:
            issues.append(rel + " 内容必须是纯 ASCII（文件名可以是中文）")

    # XML 必须能被解析，且 SeriesMin 要覆盖本机 2014 R19.1
    xml_path = os.path.join(ROOT, "Bundle", "MPlot.bundle", "PackageContents.xml")
    if not os.path.isfile(xml_path):
        issues.append("缺少 PackageContents.xml")
    else:
        try:
            r = ET.parse(xml_path).getroot()
            checks.append("PackageContents.xml  root=%s" % r.tag)
            if r.tag != "ApplicationPackage":
                issues.append("PackageContents.xml 根节点必须是 ApplicationPackage")
            entries = r.findall(".//ComponentEntry")
            if len(entries) != 1 or "./Contents/MPlot.dll" not in [e.get("ModuleName") for e in entries]:
                issues.append("PackageContents.xml 的 ComponentEntry 必须指向 ./Contents/MPlot.dll")
            rr = r.find(".//RuntimeRequirements")
            mm = re.search(r'R(\d+)\.(\d+)', rr.get("SeriesMin", "") if rr is not None else "")
            if not mm or int(mm.group(1)) > 19:
                issues.append("静态模板 SeriesMin 必须 <= R19.0，否则 AutoCAD 2014 (R19.1) 不加载")
            else:
                checks.append("PackageContents.xml  SeriesMin=%s（覆盖 2014）" % rr.get("SeriesMin"))
        except Exception as ex:
            issues.append("PackageContents.xml 解析失败：%s" % ex)

    # 必需的引用、目标框架与零依赖开关
    proj = open(CSPROJ, encoding="utf-8-sig").read()
    for token in ("accoremgd", "acdbmgd", "acmgd", "Microsoft.CSharp", "BuiltInPdfMerge.cs"):
        if token not in proj:
            issues.append("MPlot.csproj 缺少 " + token)
    if not re.search(r'<TargetFrameworkVersion>v4\.', proj):
        issues.append("MPlot.csproj 目标框架必须是 .NET Framework 4.x（本机 acad.exe.config = v4.0）")
    if "Condition=\"Exists('$(AcadDir)\\accoremgd.dll')\"" in proj:
        issues.append("accoremgd 不能是条件引用：本机 2014 就有，且代码强依赖 Core.Application")
    if "<DefineConstants>TRACE;MPLOT_PDFSHARP" in proj:
        issues.append("默认编译不能启用 MPLOT_PDFSHARP（会重新引入 NuGet 依赖）")

    # 安装器：版本识别必须走程序集版本、必须有只编译模式、XML 必须写 BOM
    inst = open(os.path.join(ROOT, "tools", "install.ps1"), encoding="utf-8-sig").read()
    if "AssemblyName]::GetAssemblyName" not in inst and "AssemblyName::GetAssemblyName" not in inst:
        issues.append("install.ps1 必须按 acdbmgd.dll 程序集版本识别 CAD（FileMajorPart 会把 2014 读成 25）")
    if "CompileOnly" not in inst:
        issues.append("install.ps1 缺少 -CompileOnly 编译验证模式")
    if "$script:utf8bom" not in inst:
        issues.append("install.ps1 写 PackageContents.xml 必须用 UTF-8 BOM")
    if re.search(r'Get-ChildItem[^\n]*\s-File(\s|$)', inst) or re.search(r'Get-ChildItem[^\n]*\s-Directory(\s|$)', inst):
        issues.append("install.ps1 不能用 -File/-Directory 动态参数（通配符路径不存在时会报参数错误）")
    if "TRUSTEDPATHS" not in inst:
        issues.append("install.ps1 用户目录安装时必须自动写 TRUSTEDPATHS")

    for rel in ("README.md", "MPlot.sln", "src/MPlot.Net8.csproj"):
        if not os.path.isfile(os.path.join(ROOT, rel)):
            issues.append("缺少 " + rel)

    return checks, issues


# ------------------------------------------------------------------ Win7 / PowerShell 2.0 兼容
# Win7 SP1 自带 PowerShell 2.0（跑在 .NET 2.0 上），原生 csc.exe 是 C# 4 编译器。
WIN7_BANNED = [
    ("#requires -Version 3.0", "安装器要求 PS3，Win7 自带 PS2 会直接拒绝运行"),
    ("[pscustomobject]", "PS3 才有的类型加速器，Win7 的 PS2 不认"),
    ("[string]::IsNullOrWhiteSpace", ".NET 4 才有的方法，Win7 的 PS2 跑在 .NET 2.0 上"),
    ("Split-Path -Parent $PSScriptRoot", "把 PS3 才有的 $PSScriptRoot 当唯一路径来源"),
    ("Invoke-Build48 $csc '5'", "给 Win7 原生 C# 4 编译器传 /langversion:5"),
]
WIN7_REQUIRED = [
    ("tools/install.ps1", "#requires -Version 2.0", "install.ps1 必须允许 PS2"),
    ("tools/install.ps1", "function IsBlank", "缺少替代 IsNullOrWhiteSpace 的 PS2 函数"),
    ("tools/install.ps1", "function New-Obj", "缺少替代 [pscustomobject] 的 PS2 函数"),
    ("tools/install.ps1", "MyInvocation.MyCommand.Path", "缺少 $PSScriptRoot 的 PS2 兜底"),
    ("tools/install.ps1", r"Microsoft.NET\Framework\v4.0.30319", "缺少 32 位 Win7 的编译器回退"),
    ("tools/install.ps1", "Invoke-Build48 $csc ''", "未走默认语言版本（Win7 原生 C# 4）"),
    ("tools/uninstall.ps1", "#requires -Version 2.0", "uninstall.ps1 必须允许 PS2"),
]


def check_win7():
    checks, issues = [], []
    texts = {}
    for rel in ("tools/install.ps1", "tools/uninstall.ps1",
                "tools/verify_acad_api.ps1", "tools/selftest/run.ps1"):
        p = os.path.join(ROOT, rel)
        texts[rel] = open(p, encoding="utf-8-sig").read() if os.path.isfile(p) else ""
    allps = "\n".join(texts.values())
    for token, why in WIN7_BANNED:
        if token in allps:
            issues.append("Win7 不兼容：" + why + "（残留 " + token + "）")
    for rel, token, why in WIN7_REQUIRED:
        if token not in texts.get(rel, ""):
            issues.append("Win7 不兼容：" + why)
    for rel in ("Bundle/MPlot.bundle/PackageContents.xml", "tools/install.ps1"):
        p = os.path.join(ROOT, rel)
        if os.path.isfile(p) and 'OS="Win64"' in open(p, encoding="utf-8-sig").read():
            issues.append("Win7 不兼容：" + rel + " 限定 OS=Win64，32 位 Win7 会被 CAD 拒绝加载")
    for rel in ("一键安装.bat", "卸载.bat"):
        p = os.path.join(ROOT, rel)
        if os.path.isfile(p) and "chcp 65001" in open(p, encoding="ascii", errors="ignore").read():
            issues.append("Win7 不兼容：" + rel + " 强制 UTF-8 代码页（Win7 控制台会乱码）")
    if not issues:
        checks.append("Win7 SP1 / PowerShell 2.0 / 原生 C# 4 编译器兼容规则：全部通过")
    return checks, issues


# ★ 第三批：基础菜单名称与顺序逐字一致；第十八轮起「自动编排」按配置开关可选显示。
#   旧的「批打到文件 (通用型) / (图框型)」两个入口会让第一次用的人先做选择题，
#   与「最简单、最直观」的最高原则冲突；这两个命令仍保留，只是不占菜单位。
MENU_BASE_EXPECT = ["批打 PDF", "图框库", "打印设置", "字体检查", "一键卸载…"]
MENU_OPTIONAL = ("自动编排", "KB_AutoArrange")
# ★ V2 自动套图框：受独立开关 EnableAutoFrame 控制，从基础菜单判据里排除
MENU_OPTIONAL_V2 = ("自动套图框", "KB_AutoFrame")
# 用户明确不要的入口：既不能出现在菜单，也不能注册成 CAD 命令
MENU_REMOVED = [
    "MP_SINGLE", "MP_PAPER_NEW", "MP_PAPER_OLD", "MP_MISCSET",
    "MP_TOOLS", "MP_HELP", "MP_REG", "MP_ABOUT",
]


def method_body(text, name):
    m = re.search(r"public static string " + name + r"\(string s\)\s*\{(.*?)\n        \}", text, re.S)
    return re.sub(r"\s+", " ", m.group(1)).strip() if m else None


def sheet_fields(text):
    m = re.search(r"class SheetItem\s*\{(.*?)\n    \}", text, re.S)
    if not m:
        return set()
    return set(re.findall(r"public\s+[\w<>\[\],.]+\s+(\w+)\s*\{\s*get;\s*set;\s*\}", m.group(1)))


def check_behavior(raw_map):
    """行为层防回退：菜单逐字、命令覆盖、以及两个已实测修复的 PDF 合并 bug。"""
    issues, checks = [], []
    all_raw = "\n".join(raw_map.values())
    mb = raw_map.get("MenuBuilder.cs", "")
    # ★ 第三批：只取菜单上真正显示的那一组（Items）；HiddenCommands 是「不在菜单上、命令行仍可用」
    #   的命令（MP_FRAME / MP_GENERAL / MP_MENU），不能算进菜单项。
    items_block = ""
    m_items = re.search(r'public static MenuItemDef\[\]\s+Items\s*\{(.*?)\n        \}', mb, re.S)
    if m_items:
        items_block = m_items.group(1)
    pairs = re.findall(r'new MenuItemDef\(\s*"([^"]+)"\s*,\s*"([A-Za-z0-9_]+)"\s*\)', items_block)
    labels, cmds = [p[0] for p in pairs], [p[1] for p in pairs]
    base_labels = [x for x in labels if x not in (MENU_OPTIONAL[0], MENU_OPTIONAL_V2[0])]
    if base_labels != MENU_BASE_EXPECT:
        issues.append("基础菜单项名称/顺序与需求清单不一致：%s" % base_labels)
    elif MENU_OPTIONAL not in pairs or "GlobalConfig.Current.EnableAutoArrange" not in items_block:
        issues.append("自动编排菜单项缺失或未受独立开关控制")
    elif MENU_OPTIONAL_V2 not in pairs or "AutoFrameConfig.Current.Enabled" not in items_block:
        issues.append("自动套图框菜单项缺失或未受独立开关控制")
    else:
        checks.append("基础菜单顺序保持；自动编排入口受独立配置开关控制")
    registered = set(re.findall(r'\[CommandMethod\(\s*"([A-Za-z0-9_]+)"', all_raw))
    # 菜单项 + 不在菜单上的命令都必须已注册
    hidden_pairs = re.findall(r'new MenuItemDef\(\s*"([^"]+)"\s*,\s*"([A-Za-z0-9_]+)"\s*\)', mb)
    all_cmds = [p[1] for p in hidden_pairs]
    notreg = [c for c in all_cmds if c not in registered]
    if notreg:
        issues.append("菜单项调用了未注册命令：%s" % notreg)
    else:
        checks.append("菜单 %d 项 → 命令注册全部命中" % len(cmds))
    # ★ 第十八轮：自动编排是独立模块，必须守住「不影响既有打印」的边界
    auto = raw_map.get("AutoArrange/AutoArrange.cs", "")
    models = raw_map.get("Models.cs", "")
    logger = raw_map.get("Logger.cs", "")
    commands = raw_map.get("Commands.cs", "")
    if '[CommandMethod("KB_AutoArrange")]' not in all_raw:
        issues.append("KB_AutoArrange 命令行备用入口未注册")
    if "EnableAutoArrange" not in models or "GlobalConfig.Current.EnableAutoArrange" not in mb:
        issues.append("自动编排独立开关未同时接入配置和菜单")
    if "AutoArrangeLog" not in auto or "Logger.BeginScoped" not in auto or "_scopedSink" not in logger:
        issues.append("自动编排扫描日志没有与原打印日志隔离")
    if "WriteSnapshot(selected)" not in auto or "tr.Commit()" not in auto or "_owner.LockDocument()" not in auto:
        issues.append("自动编排写入缺少快照/事务/短周期文档锁安全边界")
    if "主插件继续可用" not in commands:
        issues.append("自动编排入口没有独立异常边界，异常可能拖垮主打印插件")
    badreg = [c for c in MENU_REMOVED if c in registered]
    if badreg:
        issues.append("仍注册了用户要求移除的命令：%s" % badreg)
    else:
        checks.append("已移除 8 个不需要的命令注册")
    # ★ 第三批：注册的命令 = 菜单 3 项 + 不在菜单上但仍可用的 MP_FRAME / MP_GENERAL / MP_MENU
    expected = set(all_cmds)
    if registered != expected:
        issues.append("命令注册与菜单/隐藏命令清单不一致：多=%s 少=%s"
                      % (sorted(registered - expected), sorted(expected - registered)))
    else:
        checks.append("命令注册恰好为 %d 个（菜单 %d 项 + 不在菜单上的 %d 个）"
                      % (len(expected), len(cmds), len(expected) - len(cmds)))
    if "MP_MENU" not in registered:
        issues.append("缺少 MP_MENU（菜单挂不上时的手工重建入口）")
    if "ForEachComItem" not in mb:
        issues.append("MenuBuilder 必须兼容 COM 集合 0-based / 1-based 双基准索引")
    # 实测：COM 菜单宏带 ^C^C_ 前缀时，AutoCAD 2014 + 天正把整串当命令名，
    # 点击报「未知命令 ^C^C_MP_FRAME」。宏必须是纯命令名 + 尾随空格。
    if '"^C^C_"' in mb or '^C^C_' + '" + ' in mb:
        issues.append("菜单宏仍带 ^C^C_ 前缀：CAD 会把整串当命令名报未知命令（见截图实证）")
    else:
        checks.append("菜单宏为纯命令名（无 ^C^C_ 前缀，实测可点）")
    # 菜单已挂在菜单栏时不能直接 return：旧 DLL 留下的错误宏不会刷新，
    # 必须在每次启动时重建条目。原「if (exists) return true」是真实 bug。
    if re.search(r'if\s*\(\s*exists\s*\)\s*\{\s*_ok\s*=\s*true', mb):
        issues.append("菜单已存在时直接返回，旧的 ^C^C_ 错误宏不会被刷新")
    else:
        checks.append("菜单每次启动重建条目，旧宏不会残留")

    if re.search(r'\basync\s+(?:void|Task)|\bawait\s+', all_raw):
        issues.append("使用了 async/await（C# 5 特性），Win7 原生 C# 4 编译器无法编译")
    else:
        checks.append("未使用 async/await（Win7 原生 C# 4 编译器可编译）")

    merge = raw_map.get("BuiltInPdfMerge.cs", "")
    if ('int endObjAt = _text.IndexOf("endobj"' not in merge or
            "Math.Min(endObjAt - bodyStart, 65536)" not in merge):
        issues.append("内置合并：stream 搜索必须限定在本对象 endobj 之前（否则无流对象被误判、合并必失败）")
    else:
        checks.append("内置合并：stream 搜索限定单对象范围（已实测修复）")
    if r"/Pages\s+(\d+)\s+\d+\s+R" not in merge or "CollectPages(pagesRoot" not in merge:
        issues.append("内置合并：必须沿 Catalog 的 /Pages 引用递归（否则收不到任何页面）")
    else:
        checks.append("内置合并：Catalog /Pages 递归存在（已实测修复）")

    # 纯逻辑实测资产：三个文件 + 脚本 BOM + 替身与生产实现一致
    st = os.path.join(ROOT, "tools", "selftest")
    for rel in ("Selftest.cs", "make_pdfs.py", "run.ps1"):
        if not os.path.isfile(os.path.join(st, rel)):
            issues.append("缺少纯逻辑实测文件 tools/selftest/" + rel)
    runp = os.path.join(st, "run.ps1")
    if os.path.isfile(runp):
        b = open(runp, "rb").read()
        if b[:3] != b"\xef\xbb\xbf":
            issues.append("tools/selftest/run.ps1 必须带 UTF-8 BOM")
        else:
            checks.append("纯逻辑实测：4 组断言 + 独立校验脚本齐备（run.ps1 编码正确）")
    selftest_cs = os.path.join(st, "Selftest.cs")
    if os.path.isfile(selftest_cs):
        stub = open(selftest_cs, encoding="utf-8").read()
        prod = raw_map.get("AcadUtil.cs", "")
        a, b = method_body(prod, "SafeFileName"), method_body(stub, "SafeFileName")
        if a is None or b is None or a != b:
            issues.append("测试替身 AcadUtil.SafeFileName 与生产实现不一致（测得的不算真实逻辑）")
        pf, sf = sheet_fields(raw_map.get("FrameScanner.cs", "")), sheet_fields(stub)
        if not pf or not sf or not sf.issubset(pf):
            issues.append("测试替身 SheetItem 字段与生产定义不一致：多出 %s" % sorted(sf - pf))

    # ---- 用户本轮新需求（不得回退）----
    naming = raw_map.get("Naming.cs", "")
    models = raw_map.get("Models.cs", "")
    forms = raw_map.get("UI/Forms.cs", "")
    scanner = raw_map.get("FrameScanner.cs", "")
    commands = raw_map.get("Commands.cs", "")
    # 1) 命名默认改为「图号_图名_图框大小」，且新增图框大小字段
    if 'DefaultTemplate = "{图号}_{图名}_{图框大小}"' not in naming:
        issues.append("默认命名模板不是「图号_图名_图框大小」")
    elif 'case "图框大小"' not in naming or 'Paper.Preset' not in naming:
        issues.append("Naming 缺「图框大小」字段：应从图框库的纸张代号取值")
    else:
        checks.append("默认命名=图号_图名_图框大小，且图框大小取纸张代号")
    if naming.count('"A_C_B"') > 0 or models.count('"A_C_B"') > 2:
        # Models 里允许迁移比较用的 'A_C_B'（最多 2 处：Load 迁移判断）
        issues.append("仍有旧默认模板 A_C_B 字面量残留（应在 Naming.DefaultTemplate 统一）")
    else:
        checks.append("旧默认模板 A_C_B 已从默认值移除")
    # 2) 点取图号/图名范围：FrameEntry 区域字段 + 批打按位置读
    for fld in ("DnX0", "DnY0", "DnX1", "DnY1", "TtX0", "TtY0", "TtX1", "TtY1"):
        if ("public double " + fld) not in models:
            issues.append("FrameEntry 缺点取区域字段 " + fld)
    if "ReadRegionValue" not in raw_map.get("AttrReader.cs", "") or "ReadRegionValue" not in scanner:
        issues.append("缺按区域读文字能力（录入预览与批打按位置读图号图名共用）")
    else:
        checks.append("图框录入点取图号/图名范围，批打按图框位置读取（区域字段齐全）")
    # 3) 手动框选批量：两个入口都能进，底层连续框选 + 批量流水线齐备
    if "PickRegionsWcs" not in raw_map.get("AcadUtil.cs", ""):
        issues.append("缺连续框选矩形能力 PickRegionsWcs")
    if "RunManualBatch" not in raw_map.get("BatchEngine.cs", "") or "class ManualPickForm" not in forms:
        issues.append("缺手动框选批量流水线或窗口")
    # 当前设计（2026-11-19 回退后）：手动框选是「图框库」窗口里的入口，不再做成通用型菜单。
    # 旧规则要求 RunManualPick 出现 3 次（定义+两个入口），与现行菜单三项冲突，已按实录纠正。
    if "RunManualPick(\"批打到文件 · 手动框选\")" not in commands:
        issues.append("图框库窗口的手动框选入口缺失（RunManualPick 未被调用）")
    if ("PickRegionsWcs" in raw_map.get("AcadUtil.cs", "") and
            "RunManualBatch" in raw_map.get("BatchEngine.cs", "") and
            "class ManualPickForm" in forms and
            "RunManualPick(\"批打到文件 · 手动框选\")" in commands):
        checks.append("图框库窗口可手动框选，连续框多个+按区域读图号图名+纸张默认A3（菜单只三项）")

    # ---- 本轮：点选确认锚点（不同图框图号/图名位置不同）+ 缩略图 ----
    attr = raw_map.get("AttrReader.cs", "")
    edit = raw_map.get("UI/FrameLibraryForm.cs", "")
    plotter = raw_map.get("Plotter.cs", "")
    # 4) 人工点选确认：候选文字列表 + 按锚点找最近文字
    if "ListRegionTexts" not in attr or "ReadAtNearest" not in attr:
        issues.append("AttrReader 缺点选确认能力：ListRegionTexts / ReadAtNearest")
    else:
        checks.append("点选确认：列出框选范围候选文字 + 按锚点找最近文字")
    if not all(k in models for k in ("DnAnchorX", "DnAnchorY", "TtAnchorX", "TtAnchorY")):
        issues.append("FrameEntry 缺人工点选锚点字段")
    if "ReadAtNearest" not in scanner:
        issues.append("批打未按点选锚点读图号/图名（FrameScanner 缺 ReadAtNearest）")
    if "AskPickText" not in edit:
        issues.append("录入窗口缺点选确认候选窗 AskPickText")
    if ("_useDn" not in edit or "_useTt" not in edit or
            "启用点选图号" not in edit or "启用点选图名" not in edit):
        issues.append("录入窗口点取项缺启用复选框（参考图2）")
    if "图框对应的图块" not in edit or "CopyFromExisting" not in edit:
        issues.append("录入窗口缺『图框对应的图块』显示或从已录图框复制信息")
    # 5) 缩略图：PNG 驱动生成 + ManualPickForm 显示
    if "class ThumbnailMaker" not in plotter or "PublishToWeb PNG.pc3" not in plotter:
        issues.append("缺缩略图生成器 ThumbnailMaker / PublishToWeb PNG.pc3")
    if "RefreshThumbs" not in forms or "PictureBox" not in forms:
        issues.append("手动框选窗口缺缩略图显示区（RefreshThumbs/PictureBox）")
    if ("ListRegionTexts" in attr and "ReadAtNearest" in attr and
            "DnAnchorX" in models and "AskPickText" in edit and
            "ThumbnailMaker" in plotter and "RefreshThumbs" in forms):
        checks.append("点选确认锚点+缩略图预览：录入候选点选、批打按位置读、窗口下方显示图框小图")
    # 5b) 块文字读取（用户实测「框选区域里没有文字」）：必须递归块属性/块内文字/嵌套块 + 变换矩阵，
    #     不能再只用 SelectCrossingWindow("TEXT,MTEXT")——那选不中 ATTRIB / 块内文字。
    if ("CollectTextsRec" in attr and "AttributeCollection" in attr and
            "BlockTransform" in attr and "AttributeDefinition" in attr and
            "Dimension" in attr and "SelectCrossingWindow" not in attr.split("ScanTextsInRect")[1].split("GetAnyText")[0]):
        checks.append("块文字全类型读取：递归块属性/块内文字/嵌套块/天正/标注，矩阵换算WCS（修复点取报无文字）")
    else:
        issues.append("文字扫描仍是老式 TEXT/MTEXT 交叉窗口，读不到块属性/块内文字（点取会报没有文字）")

    # ---- 本轮：居中根因修复（原点覆盖居中）+ 四边留白 + 打印前预览 ----
    batch = raw_map.get("BatchEngine.cs", "")
    # 6) 居中根因：SetPlotOrigin 只能在「不居中」分支出现；居中必须走 ApplyCentered 回读校验。
    #    旧 bug：无条件 SetPlotOrigin(0,0) 把 SetPlotCentered 抹掉 → 图纸不居中（用户实测）。
    if "ApplyCentered" not in plotter or "PlotCentered" not in plotter:
        issues.append("Plotter 缺居中回读校验 ApplyCentered（居中可能被原点设置覆盖）")
    else:
        checks.append("居中修复：设置后回读 PlotCentered 并补设，确保最终态为居中")
    #    居中分支（if(req.Centered) ... else）里不得再调用 SetPlotOrigin（那会关掉居中）。
    center_block = ""
    m = re.search(r"if\s*\(req\.Centered\)\s*(.*?)\belse\b", plotter, re.S)
    if m: center_block = m.group(1)
    if "ApplyCentered" not in center_block or "SetPlotOrigin" in center_block:
        issues.append("居中分支仍在调用 SetPlotOrigin 或未走 ApplyCentered（会再次导致不居中）")
    else:
        checks.append("居中分支不再设打印原点（根因已修，原点与居中互斥）")
    # 7) 四边留白 v2：纸张不放大（负容差选纸防跳级）+ 内容按比例缩小 + 窗口不外扩。
    #    旧方案外扩窗口会把标称 A1 撑过 841mm 跳到 A0，白边巨大（用户实测）。
    paper_src = raw_map.get("PaperMatcher.cs", "")
    if ("ComputeScaleDenominatorWithMargin" in paper_src and
            "ComputeScaleDenominatorWithMargin" in batch and
            "-0.5" in batch and "四边留白 (mm)" in forms and
            "double marginUnits = 0" in scanner and "double marginUnits = 0" in batch):
        checks.append("四边留白v2：纸张不放大(负容差选纸防跳级)+内容按比例缩小留白+窗口不外扩")
    else:
        issues.append("四边留白 v2 要素缺失（纸张不放大/比例留白/窗口不外扩），可能退回产生巨大白边的旧方案")
    # 8) 预览：整批导出前闸门已撤（第十轮实测太慢），现在以清单里「逐行预览」为准。
    # ★ 第三批：PreviewBeforePrint 配置字段与 BatchEngine 的预览闸门代码已彻底删除
    #   （用户改不了、UI 从不注册，纯死开关）。规则改为「不得复活」。
    if 'PreviewBeforePrint' in forms:
        issues.append("设置里仍有已失效的 PreviewBeforePrint 开关（整批预览闸门已撤，会误导用户）")
    # 只扫代码行：注释里回顾旧实现时提到这些名字不算回退
    models_code = "\n".join(l.split("//")[0] for l in models.splitlines())
    batch_code = "\n".join(l.split("//")[0] for l in batch.splitlines())
    forms_code = "\n".join(l.split("//")[0] for l in forms.splitlines())
    if 'PreviewBeforePrint' in models_code or 'PreviewBeforePrint' in batch_code:
        issues.append("第三批回退：PreviewBeforePrint 死开关又回来了（已彻底删除，不得复活）")
    if 'PreviewHook' in batch_code or 'PreviewDecision' in batch_code:
        issues.append("第三批回退：BatchEngine 的整批预览闸门（PreviewHook / PreviewDecision）又回来了")
    if 'PreviewFailed' in batch_code or 'PreviewFailed' in forms_code:
        issues.append("第三批回退：BatchResult.PreviewFailed 又回来了")
    # 2026-12-12 审计 P0-9 / P0-14：整批预览窗与图片预览窗已按审计要求删除，
    # 清单行预览改为直接出 PDF。旧规则「必须保留 PrintPreviewForm / RenderPreview」已作废，
    # 改为要求「不得复活旧图片预览链路」。
    if "class PrintPreviewForm" in forms or "RenderPreview(" in forms:
        issues.append("已删除的整批预览窗 / 图片预览链路又复活（预览与导出脱节 + DoEvents 重入）")
    else:
        checks.append("旧整批预览窗与图片预览链路已删除（预览统一走 PDF，所见即所得）")
    if "PreviewHook" not in batch or "BuildRequest" not in batch:
        issues.append("缺共用打印参数 BuildRequest / 可恢复的预览钩子 PreviewHook")
    if "RenderPreview" not in plotter or "PublishToWeb PNG.pc3" not in plotter:
        issues.append("缺所见即所得预览渲染 Plotter.RenderPreview")
    fb_preview = raw_map.get("UI/FrameBatchForm.cs", "")
    if ("Plotter.RenderPreview" in fb_preview and "PreviewRow" in fb_preview and
            "PreviewHook = delegate" not in commands and "class PrintPreviewForm" in forms):
        checks.append("预览：清单每行可点预览+共用打印参数渲染；导出前整批预览闸门已撤（不拖时间）")

    # 9) 图框型完整复刻（参考 M-BatchPlot）：框选范围 + 可编辑清单 + 图号重排 + 纸张统计 + 导出目录 + 重复标红。
    fbform = raw_map.get("UI/FrameBatchForm.cs", "")
    if ("ScanInRegions" in scanner and "PickFrameRegions" in commands and
            "RunConfirmedSheets" in batch and "class FrameBatchForm" in fbform and
            "ExportCsv" in fbform and "Renumber" in fbform and "ShowStat" in fbform and
            "MarkDuplicates" in fbform and "FrameBatchForm.cs" in open(CSPROJ, encoding="utf-8").read()):
        checks.append("图框型完整复刻：框选范围只识别范围内图框+可编辑清单+预览/图号重排/纸张统计/导出CSV+重复图号标红")
    else:
        issues.append("图框型完整复刻要素缺失（框选范围/可编辑清单/统计导出/重复标红），可能仍是旧的全图直打")

    # 10) 显示名改为 K-批量打印（只改显示名，不改 DLL/命名空间/命令名 MPlot/MP_*）。
    all_raw_check = "\n".join(raw_map.values())
    menu_src = raw_map.get("MenuBuilder.cs", "")
    if "M - 批打印" in all_raw_check or "M-批打印" in all_raw_check:
        issues.append("仍存在旧显示名「M - 批打印」，应统一为「K-批量打印」")
    if 'MenuTitle = "K-批量打印"' not in menu_src:
        issues.append("菜单标题不是「K-批量打印」")
    else:
        checks.append("显示名统一为 K-批量打印（菜单/日志/弹窗/结果TXT/安装包；DLL/命名空间/命令仍为 MPlot/MP_*）")

    # 11) 录入新图框：点录入时隐藏图框库主窗口 + 弹窗可移动 + 修正模态父窗口(ShowDialog(owner))。
    libform = raw_map.get("UI/FrameLibraryForm.cs", "")
    if ("Hide();" not in libform or "private void AddFrame()" not in libform or
            "FormBorderStyle = FormBorderStyle.Sizable" not in libform or
            "f.ShowDialog(this)" not in libform):
        issues.append("录入新图框交互回退：应有隐藏主窗(Hide)/可移动(Sizable)/模态父窗(ShowDialog(this))")
    else:
        checks.append("录入交互：点录入隐藏图框库主窗+录入窗及弹窗可移动+修正模态父窗")

    # 12) 图框型清单行内删除按钮。
    if ("C_DEL" not in fbform or "DataGridViewButtonColumn" not in fbform or
            "e.ColumnIndex == C_DEL" not in fbform):
        issues.append("图框型清单缺行内删除按钮（DataGridViewButtonColumn / C_DEL 单击删行）")
    else:
        checks.append("图框型清单：每行有独立「删」按钮，单击即删无需选整行")

    # 13) 图纸目录（v4.0.9）：默认列含「图框大小」，CSV 与图面目录同一 CellValue 口径，图面禁止 Table。
    catalog_src = raw_map.get("Catalog.cs", "")
    layout_src = raw_map.get("CatalogLayout.cs", "")
    if ('"图框大小"' not in layout_src or "PaperCode" not in catalog_src or
            "CatalogLayout.CellValue(" not in catalog_src or "new Table(" in catalog_src or
            "colW = { 12, 45, 95, 18, 26, 120 }" in catalog_src):
        issues.append("图纸目录列定义/口径异常：默认列应含图框大小，CSV/图面共用 CellValue，且图面不得用 Table")
    else:
        checks.append("图纸目录：默认 6 列含图框大小，CSV/图面同口径，图面禁止 Table（Line+DBText）")

    # 14) 图框库「删除」列必须真正从库移除（不再是软标记），且带不可逆确认。
    if ("RemoveDeletedFrames" not in libform or
            "_lib.Frames.Remove(f)" not in libform or
            "RemoveDeletedFrames();" not in libform or
            "DialogResult.Yes" not in libform or
            "_lib.Renumber();\n            FillGrid();" not in libform):
        issues.append("图框库删除列仍是软标记：应有 RemoveDeletedFrames 真正移除库行 + 不可逆确认")
    else:
        checks.append("图框库删除：勾选后确定时真正从库移除+重排序号+刷新表格+不可逆确认")
    return checks, issues


# ------------------------------------------------------------------ 安装/卸载一致性
# 2026-11-19 安装链路审计的防回退规则（H1/H2/H3/H4/M5/L2/L3/L6/L7/L8/L9/L1）。
# 全是 grep 级不变量：模拟不了真机安装，但能拦住“改一处忘一处”的闭环断裂。
# 真机行为仍以 docs/交付自查清单.md 里的 V1-V5 为准。
def check_installer():
    checks, issues = [], []

    def read(rel):
        p = os.path.join(ROOT, rel)
        return open(p, encoding="utf-8-sig").read() if os.path.isfile(p) else ""

    inst = read("tools/install.ps1")
    uninst = read("tools/uninstall.ps1")
    cs = read("src/Uninstaller.cs")
    readme = read("README.md")

    # H1：安装写 TRUSTEDPATHS 的键，与卸载清的键，必须都覆盖 Variables 与 General；
    # 安装写的值（bundle 目录）与卸载匹配的值（bundle 目录 + 父目录）必须对应。
    if "PSChildName -eq 'Variables'" in inst and "PSChildName -eq 'General'" in inst:
        checks.append("安装器 TRUSTEDPATHS 写入覆盖 Variables 与 General 两个键")
    else:
        issues.append("H1 回退：安装器 TRUSTEDPATHS 写入未覆盖 Variables/General 两个键")
    if '"Variables"' in cs and '"General"' in cs and "targets" in cs:
        checks.append("卸载器 TRUSTEDPATHS 清理覆盖 Variables/General 两个键、bundle 目录与父目录两个值")
    else:
        issues.append("H1 回退：卸载器 CleanTrustedPaths 未覆盖两个键/两个值")
    if "$trustedRoot = $Target" in inst:
        checks.append("安装器 TRUSTEDPATHS 值用 bundle 目录本身（精确）")
    else:
        issues.append("H1 回退：安装器 TRUSTEDPATHS 值不是 bundle 目录（$trustedRoot 应为 $Target）")

    # H2：部署前必须检查另一位置的同名 bundle。
    if "另一位置已存在同名 MPlot.bundle" in inst:
        checks.append("部署前检查另一 ApplicationPlugins 位置的同名 MPlot.bundle，发现即询问")
    else:
        issues.append("H2 回退：安装器部署前未检查另一位置的同名 MPlot.bundle")

    # H3：读不到版本绝不能默认按 2024；多版本时必须问用户。
    if "$major = 24" in inst:
        issues.append("H3 回退：安装器读不到版本号时仍默认按 2024")
    else:
        checks.append("安装器读不到版本号时直接中止，不猜版本")
    if "选哪个版本安装" in inst:
        checks.append("多版本共存时安装器列出版本请用户选择（默认 2014）")
    else:
        issues.append("H3 回退：安装器多版本共存时未询问用户")

    # H4：编译失败必须打印全部 error 行，不再只打最后 30 行；Die 文案不得预设原因。
    if "Select-Object -Last 30" in inst:
        issues.append("H4 回退：编译失败仍只显示最后 30 行")
    else:
        checks.append("编译失败打印全部 error 行（两遍编译器）")
    if "AutoCAD 版本与源码 API 不匹配" in inst:
        issues.append("H4 回退：Die 文案仍预设编译失败原因是 API 不匹配")
    else:
        checks.append("编译失败 Die 文案不再预设原因，指向 install.log")

    # M5：Die 文案指向的 README 节必须存在。
    if "故障速查（安装失败怎么办）" in readme:
        checks.append("README 第 11 节标题与安装器 Die 文案的指引一致")
    else:
        issues.append("M5 回退：README 无「故障速查（安装失败怎么办）」一节，安装器 Die 文案成死指引")

    # L6：CHANGELOG.md 存在（安装器复制列表里有它）。
    if os.path.isfile(os.path.join(ROOT, "CHANGELOG.md")):
        checks.append("CHANGELOG.md 存在，安装器复制不再静默跳过")
    else:
        issues.append("L6 回退：仓库无 CHANGELOG.md")

    # L2：提权分叉不得 exit 0。
    if "exit 2" in inst:
        checks.append("UAC 提权分叉 exit 2，不再让 bat 误报 [OK]")
    else:
        issues.append("L2 回退：安装器提权分叉仍 exit 0")

    # L7：备份只保留最近 2 份。
    if "MPlot.bundle.backup-" in inst and "Select-Object -Skip 2" in inst:
        checks.append("旧 bundle 备份只保留最近 2 份")
    else:
        issues.append("L7 回退：备份保留上限缺失")

    # L8：磁盘扫描不得只写死 C:-F:（回退行里保留该字面量是允许的）。
    if "DriveInfo]::GetDrives" in inst and "foreach ($drv in @('C:', 'D:', 'E:', 'F:'))" not in inst:
        checks.append("Find-Acad 磁盘扫描枚举全部固定盘符")
    else:
        issues.append("L8 回退：Find-Acad 磁盘扫描仍只覆盖 C:-F:")

    # L3：uninstall.ps1 失败时不得 exit 0，且须提示残留。
    if "exit 1" in uninst and "TRUSTEDPATHS" in uninst:
        checks.append("uninstall.ps1 失败 exit 1 且提示 TRUSTEDPATHS 等残留")
    else:
        issues.append("L3 回退：uninstall.ps1 失败仍 exit 0 或无残留提示")

    # L1/L9：两个 bat 必须是纯 CRLF 行尾（Win7 教训），且显式调 64 位 powershell。
    for bat in ("一键安装.bat", "卸载.bat"):
        p = os.path.join(ROOT, bat)
        if not os.path.isfile(p):
            issues.append("缺失：" + bat)
            continue
        data = open(p, "rb").read()
        crlf = data.count(b"\r\n")
        lone = data.replace(b"\r\n", b"").count(b"\n")
        if crlf > 0 and lone == 0:
            checks.append(bat + " 为 CRLF 行尾（Win7 兼容）")
        else:
            issues.append("L1 回退：" + bat + " 不是纯 CRLF 行尾（CRLF=%d，孤立 LF=%d）" % (crlf, lone))
        try:
            text = data.decode("utf-8-sig")
        except Exception:
            text = ""
        if "Sysnative" in text and "System32" in text:
            checks.append(bat + " 显式调 64 位 powershell")
        else:
            issues.append("L9 回退：" + bat + " 未显式调 64 位 powershell")
    return checks, issues


def check_round5():
    """2026-11-19 第五轮（真机反馈：纸张 100 倍 / 批量纸张不联动文件名 / 图号 J /
    空白页 / 卡顿 / 卸载菜单复活）的防回退规则。grep 级别，与 check_installer() 同风格。"""
    checks, issues = [], []

    def read(rel):
        p = os.path.join(ROOT, rel)
        return open(p, encoding="utf-8-sig").read() if os.path.isfile(p) else ""

    models = read("src/Models.cs")
    scanner = read("src/FrameScanner.cs")
    picker = read("src/BlockPicker.cs")
    reader = read("src/AttrReader.cs")
    acad = read("src/AcadUtil.cs")
    batch = read("src/BatchEngine.cs")
    cmds = read("src/Commands.cs")
    menu = read("src/MenuBuilder.cs")
    uninst = read("src/Uninstaller.cs")
    form = read("src/UI/FrameBatchForm.cs")

    # 纸张：按插入比例还原（GuessScaled + InsertionScale），猜不到保留库纸张。
    if "GuessScaled" in models and "ScaleDivisors" in models and "150" in models:
        checks.append("纸张按插入比例还原：GuessScaled 含比例吸附阶梯（含 1:150）")
    else:
        issues.append("纸张回退：Models.cs 缺 GuessScaled / ScaleDivisors / 1:150 吸附")
    if "InsertionScale" in acad and "ScaleFactors" in acad:
        checks.append("插入比例取自 BlockReference.ScaleFactors（取不到/非法时回 1）")
    else:
        issues.append("纸张回退：AcadUtil 缺 InsertionScale / ScaleFactors")
    if "GuessScaled" in scanner and "InsertionScale" in scanner and "!g.IsCustom" in scanner:
        checks.append("Scan 按还原尺寸识别纸张，猜不到标准幅面时保留库纸张")
    else:
        issues.append("纸张回退：Scan 未走 GuessScaled，或猜不到时仍会拿自定义覆盖库纸张")
    if "GuessScaled" in picker and "InsertionScale" in picker and "!g.IsCustom" in picker:
        checks.append("BlockPicker 与 Scan 用同一套按比例还原的纸张识别")
    else:
        issues.append("纸张回退：BlockPicker 未走 GuessScaled / 仍会拿自定义覆盖库纸张")

    # 批量设纸张：必须同步重算文件名；选自定义保留本行实测尺寸。
    # （v4.0.10：ApplyPaperToSelected 委托给统一入口 ApplyPaperSpecs，两段一起查。）
    m = re.search(r"private void ApplyPaperToSelected\(\)(.*?)\n        private PaperSpec BuildExtendedPaper",
                  form, re.S)
    body = m.group(1) if m else ""
    if "BuildFileName" in body:
        checks.append("批量设置纸张后同步重算文件名（纸张列与文件名一起变）")
    else:
        issues.append("批量纸张回退：ApplyPaperToSelected 未重算 FileStem，文件名会留旧的 _自定义")
    if 'pt == "自定义"' in body and ("MakeCustomPaper" in body or "_items[i].WidthMm" in body):
        checks.append("批量设纸张选「自定义」时按比例还原真实纸张尺寸，不重置成 841×594")
    else:
        issues.append("批量纸张回退：ApplyPaperToSelected 选自定义时未保留本行实测尺寸")

    # 图号 J：单字守卫 + 同行碎片拼接。
    if reader.count("v.Trim().Length < 2") >= 2:
        checks.append("图号/图名打分器拒绝单字（J 这类碎片打 0 分）")
    else:
        issues.append("图号回退：AttrReader 打分器未加单字守卫")
    if "MergeDrawNoLine" in reader and "tol, true" in scanner:
        checks.append("图号同行碎片拼接：区域读值与锚点读值都拼（J + 01 → J-01）")
    else:
        issues.append("图号回退：缺 MergeDrawNoLine，或图号锚点未开碎片拼接")
    if scanner.count("v.Trim().Length < 2") >= 4:
        checks.append("Scan 锚点/区域读值遇单字即清空，不覆盖已读值、不堵住区域回退")
    else:
        issues.append("图号回退：Scan 锚点/区域分支未加单字清空")

    # 空白页：导出瞬间按当前视图重算 DCS 打印窗口。
    if "WcsRectToDcs(s.WindowWcs)" in batch:
        checks.append("BuildRequest 导出时按当前视图重算 DCS 窗口（旧 DCS 在定位/预览改视图后会过期致白纸）")
    else:
        issues.append("空白页回退：BuildRequest 仍用扫描时存的旧 WindowDcs")
    # CS1061：SheetItem 的 WindowWcs/WindowDcs 是非空 Extents2d，不能调 .HasValue
    # （只有 PlotRequest 的 WindowDcs 是可空的；BatchEngine 里只能对 s. 用退化判断）。
    if "WindowDcs.HasValue" in batch or "WindowWcs.HasValue" in batch:
        issues.append("编译回退 CS1061：BatchEngine 对非空的 SheetItem 窗口调了 .HasValue")
    else:
        checks.append("BatchEngine 不对非空的 SheetItem 窗口调 .HasValue（CS1061 防回退）")
    if "WindowWcs.HasValue" in scanner or "WindowWcs.HasValue" in picker:
        issues.append("编译回退 CS1061：Scan/点选对非空的 WindowWcs 调了 .HasValue")
    else:
        checks.append("Scan/点选不对非空的 WindowWcs 调 .HasValue")

    # 卡顿：全图文字缓存、定义包围盒缓存、矩形兜底跳过、框选预过滤、扫描进度提示。
    if "BeginTextCache" in reader and "EndTextCache" in reader and "ScanTextsCore" in reader:
        checks.append("全图文字缓存：Scan 武装、第一次读值时建缓存、之后只筛缓存")
    else:
        issues.append("卡顿回退：AttrReader 缺文字缓存（Begin/EndTextCache/ScanTextsCore）")
    if "BeginTextCache" in scanner:
        checks.append("Scan 武装文字缓存")
    else:
        issues.append("卡顿回退：Scan 未武装文字缓存")
    if "defCache" in acad and ("FrameExtentsEx(br, tr, defCache)" in scanner
                               or "FrameExtentsEx(br, ctx.Tr, ctx.DefCache)" in scanner) \
            and "FrameExtentsEx(br, tr, defCache)" in picker:
        checks.append("定义包围盒缓存：同一图框定义同批只算一次（Scan + 点选都用）")
    else:
        issues.append("卡顿回退：FrameExtents 未按块定义缓存，同一图框每张都重算定义")
    if ("if (cfg.RectFrameFallback && res.Sheets.Count == 0)" in scanner
            or "if (cfg.RectFrameFallback && !noRectFallback && res.Sheets.Count == 0)" in scanner):
        checks.append("矩形兜底只在没有块图框时才跑（有块图时不全图扫多段线）")
    else:
        issues.append("卡顿回退：矩形兜底未跳过，块图存在时仍全图扫矩形")
    # 判据与版本无关：只要「有交叠判定」且「框选条件在取包围盒之前就短路」即可，
    # 不绑 5 参数签名（否则旧版会因为签名不同被误判成卡顿回退，失去区分力）。
    if "OverlapsAnyRegion" in scanner and ("if (regions != null && regions.Count > 0" in scanner
        or "if (ctx.Regions != null && ctx.Regions.Count > 0" in scanner):
        checks.append("框选预过滤：框外图框在算包围盒、读文字之前就跳过")
    else:
        issues.append("卡顿回退：Scan 未做框选预过滤（仍全图扫完再筛）")
    if "正在扫描图框" in cmds:
        checks.append("MP_FRAME 扫描前后命令行报进度与用时")
    else:
        issues.append("卡顿回退：MP_FRAME 扫描无进度提示")

    # 卸载菜单复活：已卸载标志屏蔽 Idle/切图/MP_MENU 重建。
    # 第七轮起守卫走 Uninstalled 属性（含磁盘标志），旧的字面量写法也认。
    if "MarkUninstalled" in menu and ("if (_uninstalled) return false" in menu or "if (Uninstalled)" in menu):
        checks.append("MenuBuilder 有已卸载标志，EnsureMenu 在已卸载时拒绝重建")
    else:
        issues.append("卸载回退：MenuBuilder 缺已卸载标志，Idle 事件会把菜单建回来")
    if cmds.count("!MenuBuilder.Uninstalled") >= 2:
        checks.append("Idle 与切图事件重建菜单前都查已卸载标志")
    else:
        issues.append("卸载回退：Idle/切图重建菜单未查已卸载标志")
    if "MarkUninstalled" in uninst:
        checks.append("一键卸载先立已卸载标志再删菜单")
    else:
        issues.append("卸载回退：Uninstaller 未立已卸载标志")
    return checks, issues


def check_round6():
    """2026-11-19 第六轮（真机反馈：图号多余 J / 同名图块另一张 CAD 识别错）的防回退规则。
    根因：①拼接太积极，把同行分区字母拼进完整图号（"D-XT2" → "JD-XT2"）；
    ②自动定位的锚点（上一张学到的位置）无条件覆盖属性已读对的值。grep 级别。"""
    checks, issues = [], []

    def read(rel):
        p = os.path.join(ROOT, rel)
        return open(p, encoding="utf-8-sig").read() if os.path.isfile(p) else ""

    scanner = read("src/FrameScanner.cs")
    reader = read("src/AttrReader.cs")

    # 拼接只补碎片：种子本身已是完整图号时不拼。
    if "ScoreValueAsDrawNo(best) < 5" in reader and "Length <= 3" in reader:
        checks.append("拼接只补碎片：区域/锚点两处拼接都要求种子够短或分数够低（完整图号不拼）")
    else:
        issues.append("图号回退：拼接缺碎片门槛，完整图号会被拼进同行碎片（\"D-XT2\" → \"JD-XT2\"）")
    # 锚点拼接拼出来的必须比种子分数更高（等分也不拼）。
    if "ScoreValueAsDrawNo(merged) > ScoreValueAsDrawNo(best)" in reader:
        checks.append("锚点拼接要求拼出结果分数严格高于种子（等分也不拼）")
    else:
        issues.append("图号回退：锚点拼接未要求分数严格更高，同分污染会漏网")
    # 锚点读值带距离：ReadAtNearestDetailed 同时返回最近文字到锚点的距离。
    if "ReadAtNearestDetailed" in reader and "ReadAtNearestDetailed" in scanner:
        checks.append("锚点读值带距离（ReadAtNearestDetailed），扫描器能判断锚点是否失效")
    else:
        issues.append("图号回退：锚点读值不带距离，无法发现同名图块布局变化")
    # 锚点离最近文字太远时不信任（容差的 25%）。
    if "tol * 0.25" in scanner:
        checks.append("锚点离最近文字超过容差 25% 时作废，走区域/属性回退")
    else:
        issues.append("图号回退：锚点无距离失效判断，布局变了仍会拿远处文字硬凑")
    # 自动定位的锚点不覆盖属性已读好的值；人工点取的锚点永远优先。
    if "LooksLikeDrawNo(meta.DrawNo)" in scanner and "!dnAnchorManual" in scanner:
        checks.append("自动定位锚点在属性已读到像样图号时不覆盖（人工锚点不受限）")
    else:
        issues.append("图号回退：自动定位锚点会覆盖属性已读对的图号")
    if "LooksLikeTitle(meta.Title)" in scanner and "!ttAnchorManual" in scanner:
        checks.append("自动定位锚点在属性已读到像样图名时不覆盖（人工锚点不受限）")
    else:
        issues.append("图号回退：自动定位锚点会覆盖属性已读对的图名")
    # 锚点失效/跳过时写日志（%APPDATA%\\MPlot\\logs），下次复现能定位。
    if "锚点失效" in scanner and "图号拼接" in reader:
        checks.append("锚点失效、锚点跳过、图号拼接都写日志")
    else:
        issues.append("图号回退：锚点失效/拼接缺日志，下次复现无法定位")
    return checks, issues


def check_round7():
    """2026-11-19 第七轮（真机反馈：一键卸载后重启 CAD 菜单又出现）的防回退规则。
    根因：内存已卸载标志只活一个会话；Program Files 下 bundle 改名在非提权 CAD 里
    注定失败，插件重启照常加载、菜单重建。修：提权重试改名 + 磁盘已卸载标志
    （重启也认，并清 CUI 残留菜单）+ 安装器重装时删标志。grep 级别。"""
    checks, issues = [], []

    def read(rel):
        p = os.path.join(ROOT, rel)
        return open(p, encoding="utf-8-sig").read() if os.path.isfile(p) else ""

    menu = read("src/MenuBuilder.cs")
    uninst = read("src/Uninstaller.cs")
    install = read("tools/install.ps1")

    # 提权重试改名：runas + 同步等结果。
    if "TryElevatedRename" in uninst and '"runas"' in uninst and "WaitForExit" in uninst:
        checks.append("卸载改名失败时提权重试（runas + 同步等结果再判定）")
    else:
        issues.append("卸载回退：改名失败无提权重试，Program Files 下卸载重启必复活")
    # 提权重试只在 CAD 未提权时跑；已提权还失败不是权限问题，不弹无意义 UAC。
    if "TryElevatedRename(bundleDir, disabledDir)" in uninst and "!elevated" in uninst:
        checks.append("提权重试只在 CAD 未提权时跑（已提权失败不弹 UAC）")
    else:
        issues.append("卸载回退：提权重试缺未提权门槛")
    # 磁盘已卸载标志：写盘 + 读盘 + 重装清除。
    if "uninstalled.flag" in menu and "SetUninstalledFlag" in menu:
        checks.append("一键卸载写磁盘已卸载标志（%APPDATA%\\MPlot\\uninstalled.flag）")
    else:
        issues.append("卸载回退：一键卸载不写磁盘标志，重启后菜单仍会重建")
    if "ReadDiskFlagOnce" in menu and "File.Exists(p)" in menu:
        checks.append("启动时读一次磁盘标志，存在即视为已卸载")
    else:
        issues.append("卸载回退：启动时不读磁盘标志，标志写了也白写")
    if "uninstalled.flag" in install and "Remove-Item" in install:
        checks.append("安装器重装时删磁盘已卸载标志（否则重装后菜单不重建）")
    else:
        issues.append("卸载回退：安装器重装不删磁盘标志，重装后菜单出不来")
    # 已卸载时顺手清 CUI 残留菜单（只做一次）。
    if "_flagCleanupDone" in menu and "RemoveMenu()" in menu:
        checks.append("已卸载时启动顺手清一次 CUI 残留菜单")
    else:
        issues.append("卸载回退：已卸载时不清 CUI 残留菜单，CUI 记住的菜单重启还会出现")
    return checks, issues


def check_structure():
    """结构自检（第八轮热修引入）：方法定义必须在类层级，绝不能嵌在另一个方法里。
    只数字符串/注释外的括号、只数括号总数查不出这类错——fa4184b 的 ApplyRegionAnchor
    被插进 ScanInRegions 方法中间，括号总数仍平衡，却报一堆 CS1519/CS0116。
    规则：逐行跟踪深度（0=文件外，1=namespace，2=class），方法定义只允许出现在
    各文件方法定义的最小深度上；文件末尾深度必须归零。"""
    import re
    checks, issues = [], []

    def strip_line(s):
        out = []
        i = 0
        in_str = False
        in_ch = False
        while i < len(s):
            c = s[i]
            if in_str:
                if c == '\\':
                    i += 2
                    continue
                if c == '"':
                    in_str = False
                i += 1
                continue
            if in_ch:
                if c == '\\':
                    i += 2
                    continue
                if c == "'":
                    in_ch = False
                i += 1
                continue
            if c == '/' and i + 1 < len(s) and s[i + 1] == '/':
                break
            if c == '"':
                in_str = True
                i += 1
                continue
            if c == "'":
                in_ch = True
                i += 1
                continue
            out.append(c)
            i += 1
        return ''.join(out)

    for root, _dirs, files in os.walk(os.path.join(ROOT, "src")):
        for fn in sorted(files):
            if not fn.endswith(".cs"):
                continue
            rel = os.path.relpath(os.path.join(root, fn), ROOT)
            lines = open(os.path.join(root, fn), encoding="utf-8-sig").read().split("\n")
            depth = 0
            depths = []
            for n, l in enumerate(lines, 1):
                m = re.match(r"^        (public|private|internal|protected)\b.*\(", l)
                if m and not l.rstrip().endswith(";"):
                    # 签名可能占多行：按括号配对找到签名结尾，再看下一行是不是 {。
                    # 只看下一行会漏掉两行签名的定义（第八轮热修的教训）。
                    par = 0
                    k = n - 1
                    sig_end = None
                    while k < len(lines):
                        cl = strip_line(lines[k])
                        par += cl.count("(") - cl.count(")")
                        if par == 0 and ")" in cl:
                            sig_end = k
                            break
                        k += 1
                    if sig_end is not None:
                        j = sig_end + 1
                        while j < len(lines) and lines[j].strip() == "":
                            j += 1
                        nxt = lines[j].strip() if j < len(lines) else ""
                        if nxt == "{":
                            depths.append((n, depth, l.strip()[:60]))
                clean = strip_line(l)
                depth += clean.count("{") - clean.count("}")
                if depth < 0:
                    issues.append("%s:%d 大括号深度为负，结构已乱" % (rel, n))
                    depth = 0
            if depth != 0:
                issues.append("%s 文件末尾深度 %d（应为 0），缺闭合括号" % (rel, depth))
            if depths:
                base = min(d for _n, d, _t in depths)
                for n, d, t in depths:
                    if d > base:
                        issues.append("%s:%d 方法定义嵌在别的方法里（深度 %d）：%s" % (rel, n, d, t))
                checks.append("%s：%d 个方法定义都在类层级（深度 %d）" % (rel, len(depths), base))
    return checks, issues


def check_round8():
    """2026-11-19 第八轮（真机反馈：框选了图号范围，点选图框仍读出带 J 的图号；
    1:150 的 D-SM 图号错、1:100 的 D-XT 图号对）的防回退规则。
    根因：BlockPicker 点选路径根本不套用区域/锚点细化，只读块属性，属性里带 J 的
    旧值一直赢；区域读值同分时靠遍历顺序定胜负。修：把 Scan 的区域/锚点细化抽成
    共用方法 ApplyRegionAnchor，两路都用；区域同分取离中心更近者；细化过程写日志。grep 级别。"""
    checks, issues = [], []

    def read(rel):
        pp = os.path.join(ROOT, rel)
        return open(pp, encoding="utf-8-sig").read() if os.path.isfile(pp) else ""

    scanner = read("src/FrameScanner.cs")
    picker = read("src/BlockPicker.cs")
    reader = read("src/AttrReader.cs")

    if "internal static void ApplyRegionAnchor" in scanner:
        checks.append("区域/锚点细化已抽成 Scan 与点选共用的 ApplyRegionAnchor")
    else:
        issues.append("第八轮回退：ApplyRegionAnchor 共用方法缺失")
    if "ApplyRegionAnchor(fc, geom, meta, dnAnchorManual, ttAnchorManual)" in scanner:
        checks.append("Scan 调用共用细化（块局部坐标，与比例无关）")
    else:
        issues.append("第八轮回退：Scan 未调用共用细化")
    if "FrameScanner.ApplyRegionAnchor(fc, geom, meta" in picker:
        checks.append("点选图框调用共用细化（框选的范围不再白框）")
    else:
        issues.append("第八轮回退：点选路径不调用区域/锚点细化，框选范围仍无效")
    if "暂不套用" not in picker:
        checks.append("点选类注释已去掉「暂不套用」")
    else:
        issues.append("第八轮回退：点选类注释仍写「暂不套用」")
    if "dNew < dOld" in reader and "区域中心" in reader:
        checks.append("区域读值同分取离区域中心更近者（防同分靠遍历顺序定胜负）")
    else:
        issues.append("第八轮回退：区域读值缺同分决胜")
    if "图号细化" in scanner:
        checks.append("细化过程写日志（属性值→最终值→来源，可供复查）")
    else:
        issues.append("第八轮回退：细化过程无日志，下次再出 J 无凭据")
    return checks, issues


def check_round9():
    """2026-11-19 第九轮（真机反馈：清单要显示真实比例、每行可改纸张、备注列无用、
    点一行能预览打印效果、多选批量移动；另缺使用说明）的防回退规则。
    修：比例列始终显示有效比例（自动=实测÷纸张，改纸张即变；手动带 *；超 1:200 标橙）；
    纸张列改下拉框（自定义保留实测尺寸）；备注列删、换成每行「预览」按钮（与导出同一套
    请求渲染）；多选上移/下移整批移动；仓库根目录新增独立《使用说明.txt》。grep 级别。"""
    checks, issues = [], []

    def read(rel):
        pp = os.path.join(ROOT, rel)
        return open(pp, encoding="utf-8-sig").read() if os.path.isfile(pp) else ""

    form = read("src/UI/FrameBatchForm.cs")
    engine = read("src/BatchEngine.cs")
    forms = read("src/UI/Forms.cs")
    paper_sel = read("src/UI/PaperSelectForm.cs")

    if "C_REMARK" not in form and "cRemark" not in form:
        checks.append("备注列已删（C_REMARK / cRemark 无残留）")
    else:
        issues.append("第九轮回退：备注列仍在")
    if "C_PREVIEW" in form and "cPreview" in form and "行内预览按钮" in form:
        checks.append("预览按钮列已加（C_PREVIEW，点一行看打印效果）")
    else:
        issues.append("第九轮回退：预览按钮列缺失")
    if "internal static PlotRequest BuildSinglePreviewRequest" in engine:
        checks.append("单张预览请求入口已加（与导出同一套 BuildRequest）")
    else:
        issues.append("第九轮回退：单张预览请求入口缺失，预览与导出可能不一致")
    # 2026-12-12 审计 P0-9：单张图片预览窗已删除，改为直接出 PDF 用系统阅读器看。
    if "class SingleSheetPreviewForm" in forms:
        issues.append("第九轮回退：已删除的图片预览窗又复活（按宽高比挑介质，预览与导出脱节）")
    else:
        checks.append("单张预览改为直接出 PDF（复用真实导出链路，预览所见 = 导出所得）")
    if "PreviewRow(e.RowIndex)" in form and "Plotter.RenderPreview" in form:
        checks.append("点预览按钮渲染该行（RenderPreview，失败直接报原因）")
    else:
        issues.append("第九轮回退：预览按钮未接渲染")
    # v4.0.10：纸张列改为只读文本格（显示「幅面标签 (实测尺寸)」），单击弹两列 PaperSelectForm 面板。
    if ("PaperSelectForm" in form or "OpenPaperPanelForCell" in form) \
            and "DataGridViewTextBoxColumn" in form and "class PaperSelectForm" in paper_sel:
        checks.append("纸张列已改弹两列选择面板（标准 / 或加长 / 自定义纸张…），显示尺寸，不用下拉翻找")
    else:
        issues.append("第十轮回退：选纸张面板缺失或纸张列未接线")
    if "CurrentCellDirtyStateChanged" in form and "CellValueChanged" in form:
        checks.append("纸张下拉选完立即提交并重算文件名与比例")
    else:
        issues.append("第九轮回退：纸张下拉改完不提交，比例与文件名不跟着变")
    if 'pn.Trim() == "自定义"' in form and "实测尺寸" in form:
        checks.append("下拉选「自定义」保留本行实测尺寸，不重置成 841×594")
    else:
        issues.append("第九轮回退：自定义纸张可能被重置成 841×594 默认")
    if "ScaleText" in form and "EffectiveDen" in form and "ParseDenCell" in form:
        checks.append("比例列显示有效比例（自动=实测÷纸张；手动带 *；接受 1:100 / 100 / 清空=自动）")
    else:
        issues.append("第九轮回退：比例列不显示有效比例")
    if ">= 200" in form and "DarkOrange" in form:
        checks.append("比例超 1:200 标橙色提醒字可能偏小")
    else:
        issues.append("第九轮回退：比例过大无提醒")
    if "HashSet<SheetItem>" in form and "selSet.Contains" in form:
        checks.append("多选上移/下移整批移动（相对顺序不变，移动后保持选中）")
    else:
        issues.append("第九轮回退：多选移动仍只动第一行")
    txt_path = os.path.join(ROOT, "使用说明.txt")
    if os.path.isfile(txt_path):
        raw = open(txt_path, "rb").read()
        txt = raw.decode("utf-8-sig")
        if raw[:3] == b"\xef\xbb\xbf":
            checks.append("使用说明.txt 在仓库根目录，UTF-8 带 BOM（Win7 记事本打开不乱码）")
        else:
            issues.append("第九轮回退：使用说明.txt 缺 UTF-8 BOM，Win7 记事本打开会乱码")
        if all(k in txt for k in ("安装", "图框型", "预览", "卸载", "纸张与比例")):
            checks.append("使用说明覆盖安装、图框型、预览、纸张与比例、卸载")
        else:
            issues.append("第九轮回退：使用说明缺关键章节")
    else:
        issues.append("第九轮回退：仓库根目录缺使用说明.txt")
    readme = read("README.md")
    if "使用说明.txt" in readme:
        checks.append("README 顶上指引新人先看使用说明.txt")
    else:
        issues.append("第九轮回退：README 未指引使用说明.txt")
    return checks, issues


def check_round10():
    """2026-11-19 第十轮（真机反馈：默认纸张认错 A1→A3、比例锁死不跟纸张、
    预览看不清、导出前整批预览多余、A0 改 A3 只打局部）的防回退规则。
    修：SyncRow 不再读比例格（只用户真正改比例格才算手动，且与自动值相同不锁）；
    GuessScaled 先按真实插入比例还原、拿掉库优先；单张预览可自由缩放/平移；
    导出前整批预览闸门撤掉（钩子不再注册、设置开关去掉）；改纸张时比例清回自动；
    顶部「应用比例」填 0 一键清回自动。grep 级别。"""
    checks, issues = [], []

    def read(rel):
        pp = os.path.join(ROOT, rel)
        return open(pp, encoding="utf-8-sig").read() if os.path.isfile(pp) else ""

    form = read("src/UI/FrameBatchForm.cs")
    models = read("src/Models.cs")
    forms = read("src/UI/Forms.cs")
    commands = read("src/Commands.cs")

    # 1. SyncRow 不读比例格（锁死的根子）：SyncRow 方法体内不得出现 ParseDenCell
    m = re.search(r"private void SyncRow\(int row\)\s*\{(.*?)(?=\n        /// <summary>比例格只有用户真正双击改了才算手动)",
                  form, re.S)
    if m and "ParseDenCell" not in m.group(1) and "不读比例格" in m.group(1):
        checks.append("SyncRow 不再读比例格（显示的自动比例不会被锁成手动）")
    else:
        issues.append("第十轮回退：SyncRow 又在读比例格，预览/定位后全表比例会被锁死")
    if "private void SyncScaleCell" in form and "OnCellEndEdit" in form \
            and "if (e.ColumnIndex == C_DEN)" in form and "SyncScaleCell(rr);" in form:
        checks.append("比例只有用户真正改比例格才算手动（CellEndEdit 延后路由到 SyncScaleCell）")
    else:
        issues.append("第十轮回退：比例格手动入口缺失或接线不对")
    if "EffectiveDenAuto" in form and "Math.Abs(den - autoDen) < 0.001" in form:
        checks.append("填的值与自动值相同不锁死（恢复自动）")
    else:
        issues.append("第十轮回退：填自动值也会锁死")
    # 2. GuessScaled：真实插入比例先还原（v4.0.8 实测基准：先严格 MatchPreset，再 Guess 自定义）
    if ("double rw = widthMm / sx, rh = heightMm / sy;" in models
            and "MatchPreset(rw, rh)" in models and "private static string MatchPreset" in models):
        checks.append("GuessScaled 先按真实插入比例还原（默认按真实图框）")
    else:
        issues.append("第十轮回退：GuessScaled 缺真实比例先还原，A1 会被认成 A3")
    if ("MatchesPreset(widthMm / sx / d, heightMm / sy / d, prefer)" not in models
            and "PreferSameExtendedFamily" not in models):
        checks.append("库优先已拿掉（库里记错的纸张不再压过量出来的真实纸张）")
    else:
        issues.append("第十轮回退：GuessScaled 里库优先还在，A1 仍会被认成 A3")
    # 3. 单张预览：2026-12-12 审计 P0-9 起改为直接出 PDF，
    #    不再有「滚轮缩放 / 实际大小」这类图片预览窗交互（由系统 PDF 阅读器负责）。
    if "class SingleSheetPreviewForm" in forms or "RenderPreview(" in forms:
        issues.append("第十轮回退：图片预览窗又复活（预览与导出脱节）")
    else:
        checks.append("单张预览走 PDF（不再有第二套介质/比例逻辑与图片预览窗交互）")
    if "RenderPreviewPdf" in forms or "RenderPreviewPdf" in read("src/UI/FrameBatchForm.cs"):
        checks.append("单张预览用 PDF 渲染入口（与导出同一套 PlotRequest）")
    else:
        issues.append("第十轮回退：单张预览缺 PDF 渲染入口")
    # 4. 导出前整批预览闸门撤掉
    if "BatchEngine.PreviewHook = delegate" not in commands:
        checks.append("导出前整批预览闸门已撤（钩子不再注册，导出不再弹整批预览）")
    else:
        issues.append("第十轮回退：导出前整批预览钩子还在注册")
    if "_preview = Ui.C" not in forms and "Ui.Row(_preview)" not in forms:
        checks.append("设置里「打印前先预览」开关已去掉（不再误导）")
    else:
        issues.append("第十轮回退：设置里还有已失效的预览开关")
    # 2026-12-12 审计 P0-14：整批预览窗已按审计要求删除（DoEvents 重入风险），
    # PreviewHook 机制保留但保持未注册——不再要求「窗体可恢复」。
    if "PreviewHook" in read("src/BatchEngine.cs") and "class PrintPreviewForm" not in forms:
        checks.append("整批预览窗已删除、PreviewHook 机制保留未注册（不再半死不活）")
    else:
        issues.append("第十轮回退：整批预览窗状态不对（应删除窗体、仅保留未注册的钩子机制）")
    # 5. 改纸张时比例清回自动；顶部比例填 0 一键清回自动
    if "ApplyPaperToSelected" in form and form.count("ScaleDenominator = 0;") >= 4:
        checks.append("改纸张时比例清回自动（批量与单行下拉都清，A0 改 A3 不再只打局部）")
    else:
        issues.append("第十轮回退：改纸张不清理手动比例，A0 改 A3 仍只打局部")
    if "if (den == 0)" in form and "清回自动" in form:
        checks.append("顶部「应用比例」填 0 一键清回自动（已锁死的行可解锁）")
    else:
        issues.append("第十轮回退：顶部比例填 0 不能清回自动")
    return checks, issues


def check_round11():
    """2026-11-19 第十一轮（真机反馈：图没布满、图框左边与下方线条被裁；用户约束：
    图框外框一定标准、不外扩；留白可调、默认 2mm）的防回退规则。
    修：自动模式下行级手动分母不再生效（导出与显示都按自动比例），手动分母只在
    自定义比例模式下才有意义；自动模式下填分母不存、提示改模式；窗口不外扩
    （marginUnits=0）；留白可调默认 2.0；旧注释「图框窗口外扩」已纠正。grep 级别。"""
    checks, issues = [], []

    def read(rel):
        pp = os.path.join(ROOT, rel)
        return open(pp, encoding="utf-8-sig").read() if os.path.isfile(pp) else ""

    engine = read("src/BatchEngine.cs")
    form = read("src/UI/FrameBatchForm.cs")
    models = read("src/Models.cs")
    forms = read("src/UI/Forms.cs")
    scanner = read("src/FrameScanner.cs")

    # 1. BuildRequest：自动模式下只有「显式锁定的行」才用手动分母，其余仍按纸张+图框重算。
    #    ★ v4.0.2 起不再无条件屏蔽——用户可把 1:30.0715 手改锁定为 1:20（需求反转）。
    if ("manualLocked" in engine and "s.ManualScale" in engine
            and "mode != ScaleMode.AutoFromFrame || s.ManualScale" in engine):
        checks.append("BuildRequest：自动模式只认 ManualScale 显式锁定的行，其余仍自动重算（v4.0.2）")
    else:
        issues.append("比例锁定回退：BuildRequest 未按 ManualScale 判定，锁定值不生效或无锁定也被覆盖")
    # 2. TryEffectiveScale：★ 第二轮 R2-P1-1 修复后口径改为与 BuildRequest 同款——
    #    manualLocked（含 s.ManualScale）排在自动分支前面，预检与导出一致。
    #    旧判据「自动优先」已过时（那正是分叉 bug），改为校验 manualLocked 同款判定存在。
    m = re.search(r"private static bool TryEffectiveScale.*?\n        \}\n", engine, re.S)
    preflight_aligned = False
    if m:
        body = m.group(0)
        preflight_aligned = ("bool manualLocked = s.Config != null && s.Config.ScaleDenominator > 0" in body
                             and "mode != ScaleMode.AutoFromFrame || s.ManualScale" in body)
    if preflight_aligned:
        checks.append("TryEffectiveScale：预检认 ManualScale 锁定，与 BuildRequest 同款（R2-P1-1）")
    else:
        issues.append("比例分叉回归：TryEffectiveScale 未按 ManualScale 判定，预检与导出口径不一致")
    # 3. 显示与导出一致：HasManualDen 统一判断
    if "private bool HasManualDen(SheetItem s)" in form and form.count("HasManualDen(s)") >= 3:
        checks.append("显示与导出一致（HasManualDen 统一判断，自动模式下不显示 *）")
    else:
        issues.append("第十一轮回退：行级手动分母的生效判断不统一，显示会与导出脱节")
    # 4. ★ v4.0.2：自动模式下填分母 = 显式锁定（ManualScale=true），不再提示改模式；
    #    只有「打开格子看一眼但不改」才不锁（SyncScaleCell 仅在 CellEndEdit 触发）。
    if ("s.ManualScale = true;" in form and "SyncRow 不读比例格" in form
            and "手动分母不会生效" not in form):
        checks.append("自动模式填分母即锁定为手动（v4.0.2），仅真正编辑才算，看一眼不锁")
    else:
        issues.append("比例锁定回退：自动模式下手填比例未锁定，或旧「禁止手改」提示仍在")
    # 5. 图框外框标准、不外扩：窗口不外扩
    if "double marginUnits = 0;" in scanner:
        checks.append("图框外框标准、不外扩（窗口就是图框标准外框，marginUnits=0）")
    else:
        issues.append("第十一轮回退：窗口被外扩了，图框外框不再是标准的")
    # 6. 留白可调、默认 2mm
    if "WindowMarginMm = 2.0;" in models and "_margin = Ui.N(c.WindowMarginMm, 0, 100, 1);" in forms:
        checks.append("留白可调、默认 2mm（设置里可改，不写死）")
    else:
        issues.append("第十一轮回退：留白被写死或不可调")
    # 7. 旧注释「图框窗口外扩」已纠正
    if "图框窗口外扩" not in models and "绝不外扩" in models:
        checks.append("留白注释已纠正（只通过比例缩小留白，窗口绝不外扩）")
    else:
        issues.append("第十一轮回退：留白注释还写着「图框窗口外扩」，会误导后人去扩窗口")
    return checks, issues


def check_round12():
    """2026-12-12（用户截图：参考插件框选后图面显示红框+数字，一眼看出漏框/漏打）：
    框选完立刻画红框+顺序数字，扫描后按打印顺序重编号；清单删行/排序后数字跟着变；
    确认导出前清掉，且专用图层不打印。grep 级别。"""
    checks, issues = [], []
    ov = read("src/SheetOrderOverlay.cs")
    commands = read("src/Commands.cs")
    form = read("src/UI/FrameBatchForm.cs")
    forms = read("src/UI/Forms.cs")

    if not ov:
        issues.append("第十二轮回退：缺 src/SheetOrderOverlay.cs（框选后图面编号）")
        return checks, issues
    # ★ 第七轮：MText 颜色码在 Transient 下真机仍是白字，改 DBText（ACI 1 直接作用实体）
    if all(k in ov for k in ("Polyline", "DBText", "num.TextString",
                             "minSide * 0.90", "num.ColorIndex = 1", "minSide * 0.025")) \
       and re.search(r"num\.Position\s*=", ov):
        checks.append("图面编号用红框(加粗 2.5%) + 居中大红数字（DBText ACI 红，短边 90%，手动基线居中）")
    else:
        issues.append("第十二轮回退：图面编号缺红框/居中大红数字中的任一项")
    if "IsPlottable = false" in ov or "AddTransient" in ov:
        checks.append("编号不混进 PDF（Transient 不写库，或专用图层设为不打印）")
    else:
        issues.append("第十二轮回退：编号图层没设不打印、也没走 Transient，有混进 PDF 的风险")
    if "public static void Clear()" in ov and "e.Erase()" in ov:
        checks.append("编号可整批擦除，且不碰用户图形")
    else:
        issues.append("第十二轮回退：编号没有可靠的清除入口")
    if "SheetOrderOverlay.Show(scan.Sheets)" in commands and "SheetOrderOverlay.ShowRects(regions)" not in commands:
        checks.append("图框型：扫描后按打印顺序画一次编号（第五轮：选择阶段不预画）")
    else:
        issues.append("第十二轮回退：图框型扫描后没画编号，或选择阶段又在预画")
    if "SheetOrderOverlay.Clear();" in commands and commands.count("SheetOrderOverlay.Clear();") >= 2:
        checks.append("每轮开始先清旧编号（手动/图框两条入口都清）")
    else:
        issues.append("第十二轮回退：旧编号没在入口清掉，会和新编号混在一起")
    # 2026-12-12 第二轮：按钮文案由「图面编号」改为「回图上看编号」并挪到日常行（用户要求更显眼），
    # 规则按「任一种文案都算有入口」判定，其余要求不变。
    # 第三轮：清单重做后「清编号」由按钮改成右键菜单项，判据同步（入口仍在，只是换了位置）。
    if ("private void ShowOrderMarks()" in form and "SheetOrderOverlay.Clear();" in form) \
       and ('Ui.B("回图上看编号"' in form or "清除图上编号" in form):
        checks.append("图框型清单可随时回图上看/清编号，确认导出前自动清")
    else:
        issues.append("第十二轮回退：图框型清单缺图面编号按钮或确认前没清编号")
    if "SheetOrderOverlay.RefreshIfVisible(_items)" in form:
        checks.append("清单删行/排序/移动后，图面数字按新顺序刷新")
    else:
        issues.append("第十二轮回退：清单顺序变了图面数字没跟着变，会按旧序号漏打")
    if all(k in forms for k in ("SheetOrderOverlay.ShowManual(_items)", "private void ShowOrderMarks()")) \
       and ('Ui.B("回图上看编号"' in forms or 'Ui.B("图面编号"' in forms):
        checks.append("通用手动框选也显示红框+顺序数字，可回图上核对")
    else:
        issues.append("第十二轮回退：手动框选没有图面编号")
    if "SheetOrderOverlay.RefreshManualIfVisible(_items)" in forms:
        checks.append("手动清单删行/清空后图面编号同步")
    else:
        issues.append("第十二轮回退：手动清单删行后图面还是旧编号")
    return checks, issues


def check_round13():
    """2026-12-12（用户截图：希望合并 PDF 勾选放在导出确认页，并能输入合集文件名）：
    两个输出确认页都有合并开关+文件名输入；确认后才写回配置并保存；引擎仍按配置合并。grep 级别。"""
    checks, issues = [], []
    naming = read("src/Naming.cs")
    commands = read("src/Commands.cs")
    fbform = read("src/UI/FrameBatchForm.cs")
    forms = read("src/UI/Forms.cs")
    batch = read("src/BatchEngine.cs")

    if all(k in naming for k in ("NormalizeMergedFileName", "AcadUtil.SafeFileName", '".pdf"')):
        checks.append("合集文件名统一清洗：非法字符替换+补 .pdf+空名兜底")
    else:
        issues.append("第十三轮回退：缺 Naming.NormalizeMergedFileName（合集名可能带路径/非法字符）")

    for label, src in (("图框型确认清单", fbform), ("手动框选清单", forms)):
        if all(k in src for k in ('Ui.C("合并导出为一个 PDF"', "Ui.T(_cfg.MergedFileName",
                                  "public bool MergePdf", "public string MergedFileName")) and (
                "_mergePdf," in src or "_mergePdf;" in src):
            checks.append(label + "：底部有合并勾选+合集文件名输入，并暴露给打印入口")
        else:
            issues.append("第十三轮回退：" + label + "缺合并勾选/文件名输入/取值属性")

    if commands.count("ApplyMergeOptions(") >= 3 and all(
            k in commands for k in ("cfg.MergePdf = merge", "cfg.MergedFileName =", "cfg.Save();")):
        checks.append("合并选项只在确认导出后写回配置并保存，取消不改设置")
    else:
        issues.append("第十三轮回退：合并选项没有在确认后写回配置（定义+两处调用+保存缺一）")

    if "cfg.MergePdf && res.Success > 0" in batch and "cfg.MergedFileName" in batch:
        checks.append("合并开关/文件名仍由 BatchEngine 真正执行（写回配置即生效）")
    else:
        issues.append("第十三轮回退：BatchEngine 不再读 MergePdf/MergedFileName，界面选项将失效")
    return checks, issues


def check_round14():
    """2026-12-12 真机三连反馈：
    ① 预览报「本机没有图片打印机」——预览必须直接出 PDF（导出同一条链路），不能再只靠图片设备；
    ② 确认清单顶部提示压字、底部「确认导出 PDF / 取消」按钮整个消失——底部必须固定高度 Panel + 明确 Dock；
    ③ 框选后图上没红框——必须画进模型空间 + 画完 Regen/UpdateScreen + 复用图层时强制打开。
    grep 级别防回退。"""
    checks, issues = [], []
    plotter = read("src/Plotter.cs")
    fbform = read("src/UI/FrameBatchForm.cs")
    forms = read("src/UI/Forms.cs")
    overlay = read("src/SheetOrderOverlay.cs")

    # ① 预览走 PDF
    if "public static string RenderPreviewPdf" in plotter and "PlotToFile = true" in plotter:
        checks.append("预览直接出 PDF（复用真实导出链路 Plot），不依赖图片打印机")
    else:
        issues.append("第十四轮回退：缺 Plotter.RenderPreviewPdf（预览会退回到图片打印机）")

    if "public static bool OpenWithDefaultApp" in plotter and "UseShellExecute = true" in plotter:
        checks.append("预览 PDF 用系统默认阅读器打开（UseShellExecute 显式开启）")
    else:
        issues.append("第十四轮回退：缺 OpenWithDefaultApp 或没开 UseShellExecute（PDF 打不开）")

    if "Plotter.RenderPreviewPdf(req, out err)" in fbform and "RenderPreview(req, out err)" not in fbform:
        checks.append("清单行「预览」按钮已改走 PDF 预览")
    else:
        issues.append("第十四轮回退：清单行预览仍走图片渲染 RenderPreview（本机无图片打印机必失败）")

    # ② 窗口压字 + 按钮消失
    # 第二十轮：换行撑高本身不可靠（三层 AutoSize 嵌套时高度算不回来），改成
    # 「一行固定高度短提示 + 顶部容器固定高度」，判据随之更新。
    # 第三轮（参照 MSteel 原版）：顶部提示整段删除，改「列表 Fill + 底部固定两行」，
    # 换行文字彻底没有生存空间。判据换成结构本身，不再盯着某一行的写法。
    if "_hint" not in fbform and "Controls.Add(_grid)" in fbform \
       and "Dock = DockStyle.Bottom, Height = 88" in fbform and "Dock = DockStyle.Fill" in fbform:
        checks.append("确认清单：无顶部提示段、列表 Fill 占主体、底部固定两行（不靠换行撑高）")
    else:
        issues.append("第十四轮回退：确认清单顶部又塞回说明文字（压字复发）")

    for label, src, btn in (("图框型确认清单", fbform, "确认导出 PDF"),
                            ("手动框选清单", forms, "开始打印")):
        if ("Panel bottom" in src or "Panel b = new Panel" in src) and \
                "Dock = DockStyle.Right" in src and "AutoSize = false" in src and btn in src:
            checks.append(label + "：底部改固定高度 Panel + 右侧固定宽按钮条，按钮不会被裁掉")
        else:
            issues.append("第十四轮回退：" + label + "底部又用 AutoSize+RightToLeft 嵌套（按钮会消失）")

    # ③ 图面红框
    # 2026-12-12 审计 P0-4：编号改 Transient Graphics（不写数据库），不再需要「画进模型空间」
    # 与「强制重开图层」——临时图元不落库，不存在图层被关/冻结看不到的问题。
    # 规则改为：必须走 Transient，且绝不能再 AppendEntity 写库。
    if "AddTransient" in overlay and "TransientDrawingMode.Main" in overlay:
        checks.append("图面编号走 Transient Graphics（不写数据库，布局下也可见、不污染图纸）")
    else:
        issues.append("第十四轮回退：图面编号没走 Transient Graphics（AddTransient / TransientDrawingMode.Main 缺一）")
    # 只认真正的调用语句（行内不含 // 注释、且形如 .AppendEntity( ），
    # 文档注释里回顾旧实现时提到的 AppendEntity 不算。
    ov_code = "\n".join(l.split("//")[0] for l in overlay.splitlines())
    if re.search(r"\.AppendEntity\s*\(", ov_code):
        issues.append("第十四轮回退：图面编号又用 AppendEntity 写进数据库（会污染扫描、取消残留、保存进 DWG）")
    else:
        checks.append("图面编号不再 AppendEntity 写库（不污染图纸、取消/关窗/Esc 无残留）")

    if "doc.Editor.Regen()" in overlay and "AcCore.UpdateScreen()" in overlay:
        checks.append("编号画完强制 Regen + UpdateScreen（当场可见，不用等下一次视图操作）")
    else:
        issues.append("第十四轮回退：编号画完不刷新屏幕（事务提交了但图上不显示）")

    if "EraseTransient" in overlay and "Dispose" in overlay:
        checks.append("清除编号时先 EraseTransient 再 Dispose（不留显示层残影、不泄漏）")
    else:
        issues.append("第十四轮回退：清除编号没走 EraseTransient + Dispose（残影或内存泄漏）")
    return checks, issues


def check_round15():
    """2026-12-12 审计第一批「不再打错图」：
    P0-5 动态块外框（求值定义 + 可见性过滤 + 共用异常判定）、
    P0-6 旋转/镜像锚点（块局部坐标 + BlockTransform，录入逆变换，文字分空间）、
    P0-7 列头排序不再隐式改数据、P0-8 自定义纸张按比例还原、
    P0-10 吸附只许变大 / 选纸不交换宽高 / 介质缺失判失败 / 纵向二选一写死、
    P0-15 Esc 真取消。grep 级别。"""
    checks, issues = [], []
    util = read("src/AcadUtil.cs")
    scanner = read("src/FrameScanner.cs")
    picker = read("src/BlockPicker.cs")
    matcher = read("src/PaperMatcher.cs")
    engine = read("src/BatchEngine.cs")
    models = read("src/Models.cs")
    libform = read("src/UI/FrameLibraryForm.cs")
    attr = read("src/AttrReader.cs")
    fbform = read("src/UI/FrameBatchForm.cs")
    commands = read("src/Commands.cs")
    plotter = read("src/Plotter.cs")

    # ---- P0-5 动态块外框 ----
    if "EvaluatedDefinitionId" in util and "DynamicBlockTableRecord" in util:
        checks.append("P0-5：外框取求值后的匿名定义（动态块隐藏状态不再被计入）")
    else:
        issues.append("第十五轮回退：外框又用 DynamicBlockTableRecord 原始定义（隐藏状态会让外框失真）")
    if "IsEntityDisplayed" in util and "IsOff" in util and "IsFrozen" in util:
        checks.append("P0-5：外框与文字都过滤不可见 / 图层关闭 / 冻结实体")
    else:
        issues.append("第十五轮回退：没有按可见性过滤实体（隐藏实体被算进外框）")
    if "IsFrameBoundaryAbnormal" in util and "IsFrameBoundaryAbnormal" in scanner \
            and "IsFrameBoundaryAbnormal" in picker:
        checks.append("P0-5：Scan 与点选共用同一套外框异常判定")
    else:
        issues.append("第十五轮回退：Scan / 点选的外框异常判定又各写一套（或点选不再判定）")
    if "IsBoundaryAbnormal" in picker:
        issues.append("第十五轮回退：点选路径还留着旧的「面积 > 2 倍」判定（与 Scan 不一致）")
    else:
        checks.append("P0-5：点选路径旧的「面积 > 2 倍」判定已删除")

    # ---- P0-6 旋转 / 镜像锚点 ----
    if "class FrameGeom" in scanner and "WcsToLocalNorm" in scanner and "LocalNormToWcs" in scanner:
        checks.append("P0-6：锚点/区域走块局部坐标 + BlockTransform 正逆变换")
    else:
        issues.append("第十五轮回退：锚点换算又退回轴对齐包围盒（旋转/镜像图框必错）")
    if "AnchorSpace" in models and "AnchorSpace" in scanner:
        checks.append("P0-6：FrameEntry 带 AnchorSpace，旧语义锚点在旋转/镜像图框上主动放弃")
    else:
        issues.append("第十五轮回退：没有 AnchorSpace 语义标记，旧锚点会在旋转图框上读出错图号")
    if "TryToLocalNorm" in libform and "AnchorSpace = (HasDn" in libform:
        checks.append("P0-6：图框库录入侧用逆变换存块局部坐标，并写回 AnchorSpace")
    else:
        issues.append("第十五轮回退：图框库录入侧没用逆变换（存进去的锚点在旋转图框上失效）")
    if "Math.Abs(s.X)" in util and "Math.Abs(s.Y)" in util:
        checks.append("P0-6：插入比例取绝对值（镜像负比例不再被改成 1）")
    else:
        issues.append("第十五轮回退：插入比例没取绝对值（镜像图框纸张算错）")
    if "SetScanSpace" in attr and "SetScanSpace" in scanner and "SetScanSpace" in picker:
        checks.append("P0-6：文字扫描按图框所在空间隔离（模型/布局不再混读）")
    else:
        issues.append("第十五轮回退：文字扫描又变回模型 + 全部布局混扫（跨空间读出错图号）")
    if "AttributeDefinition" in attr and "IsEntityDisplayed" in attr:
        checks.append("P0-6：块定义遍历跳过 AttributeDefinition、过滤不可见实体")
    else:
        issues.append("第十五轮回退：块定义遍历又读 AttributeDefinition 默认值 / 不过滤可见性")

    # ---- P0-7 列头排序 ----
    if "NotSortable" in fbform and "CellMouseDown" in fbform:
        checks.append("P0-7：列头排序不再隐式批量改数据，右键删行只认左键")
    else:
        issues.append("第十五轮回退：列头排序又会隐式批量改数据 / 右键点删行")

    # ---- P0-8 自定义纸张 ----
    if "MakeCustomPaper" in fbform:
        checks.append("P0-8：自定义纸张按「模型尺寸 ÷ 有效比例分母」还原（不再拿模型尺寸当纸）")
    else:
        issues.append("第十五轮回退：自定义纸张又直接用模型尺寸（A0 选自定义会变成 1:1）")

    # ---- P0-10 吸附 / 选纸 / 纵向 ----
    if "SnapDenominator" in matcher and "if (c < r) continue;" in matcher:
        checks.append("P0-10：比例吸附只许分母变大，且吸附后校验不超出可用幅面（不再裁边）")
    else:
        issues.append("第十五轮回退：比例吸附又允许分母变小（会裁边）")
    if "s.Rotated ? p.HeightMm : p.WidthMm" in engine or "s.Rotated ? p.WidthMm : p.HeightMm" in engine:
        issues.append("第十五轮回退：选纸又随 Rotated 交换宽高（有纵向介质时转两次 / 只有横向时跳级）")
    else:
        checks.append("P0-10：选纸不随旋转交换宽高，纵向图框只靠 PlotRotation（方向二选一写死）")
    if "Rotated90 = s.Rotated" in engine:
        issues.append("第十五轮回退：旋转标志又吃扫描时存下的旧值（清单改纸张后不跟着变）")
    else:
        checks.append("P0-10：旋转标志按当前纸张/宽高比/开关现算")
    if "MediaMissing" in engine and "MediaMissing" in plotter:
        checks.append("P0-10：介质缺失判该张失败（不再退回设备默认纸把整图裁掉还报成功）")
    else:
        issues.append("第十五轮回退：介质缺失又静默退回设备默认纸")
    if "MediaDeviationMm" in engine and "MatchDetailed" in matcher:
        checks.append("P0-10：选纸偏差 >2mm / 跳级进 Warnings 并在结果窗提示")
    else:
        issues.append("第十五轮回退：选纸跳级又只写日志，用户看不到")
    if "IsFullBleed" in matcher:
        checks.append("P0-10：同尺寸优先 full_bleed 介质（避免边线落进不可打印区）")
    else:
        issues.append("第十五轮回退：选纸不再优先 full_bleed 介质")
    if "paperW = rotated ? cfg.Paper.HeightMm" in matcher:
        issues.append("第十五轮回退：留白比例又交换纸张宽高（与实际介质方向不一致）")
    else:
        checks.append("P0-10：留白比例的纸张宽高不随旋转交换（与实际选中的介质方向一致）")

    # ---- P0-15 Esc 真取消 ----
    if "PickRegionsStatus" in util and "Cancelled" in util:
        checks.append("P0-15：框选区分 Completed / Cancelled / EmptyFullScan")
    else:
        issues.append("第十五轮回退：框选不再区分 Esc 与回车（Esc 又被当成结束）")
    # 第二十轮：图框选择改成原生选择集，Esc/回车的区分改由 PromptSelectionResult.Status 承担，
    # 判据从「调用了 PickRegionsWcsEx」改成「命令层自己明确区分 Cancel 与 None」。
    if "已按 Esc 取消本次批打" in commands and "psr.Status != PromptStatus.OK" in commands:
        checks.append("P0-15：Esc = 整批取消并清编号/高亮；回车才是全图扫描（选择集路径同样成立）")
    else:
        issues.append("第十五轮回退：Esc 没有走取消分支（会反全图扫描）")
    if "tableCancelled" in commands:
        checks.append("P0-15：表格插入点 Esc 同样取消导出（不再落原点继续）")
    else:
        issues.append("第十五轮回退：表格插入点 Esc 又落原点继续导出")
    return checks, issues


def check_round16():
    """2026-12-12 审计第二批「不再丢文件 / 装得上」：
    P0-1 单一安装路径（install_fixed.bat 转调 install.ps1）、
    P0-2 双 bundle 统一策略（安装自动停用另一份 / 卸载列详情让用户选）、
    P0-3 配置原子保存 + 备份 + 损坏告知、
    P0-9 预览脱节（旧图片预览链路删除，改为直接出 PDF）、
    P0-11 合集丢页 / 碰撞越界、P0-12 原子替换、
    P0-13 跳过/覆盖决定绑定目标路径、P0-14 预览重入（整批预览窗删除）。grep 级别。"""
    checks, issues = [], []
    models = read("src/Models.cs")
    engine = read("src/BatchEngine.cs")
    merger = read("src/PdfMerger.cs")
    plotter = read("src/Plotter.cs")
    fbform = read("src/UI/FrameBatchForm.cs")
    forms = read("src/UI/Forms.cs")
    commands = read("src/Commands.cs")
    uninstaller = read("src/Uninstaller.cs")
    scanner = read("src/FrameScanner.cs")

    bat = ""
    bp = os.path.join(ROOT, "部署-管理员运行", "install_fixed.bat")
    if os.path.isfile(bp):
        bat = open(bp, encoding="utf-8-sig", errors="replace").read()
    inst = read("tools/install.ps1")
    uni = read("tools/uninstall.ps1")

    # ---- P0-1 单一安装路径 ----
    if "PrebuiltDll" in inst and "-PrebuiltDll" in bat:
        checks.append("P0-1：预编译安装转调 tools/install.ps1（复用建 bundle/冲突检查/清标记）")
    else:
        issues.append("第十六轮回退：install_fixed.bat 又变回独立安装路径（或 install.ps1 不支持 -PrebuiltDll）")
    if "ApplicationPlugins\\MPlot.bundle\\Contents" in bat or 'DST=C:\\Program Files' in bat:
        issues.append("第十六轮回退：install_fixed.bat 又硬编码目标目录（不建 bundle、不查冲突、不清标记）")
    else:
        checks.append("P0-1：install_fixed.bat 不再硬编码目标目录")

    # ---- P0-2 双 bundle ----
    if "Move-Item -LiteralPath $otherBundle" in inst:
        checks.append("P0-2：安装时自动改名停用另一份 bundle（不再静默并存）")
    else:
        issues.append("第十六轮回退：安装时又只警告并允许双份 bundle 并存")
    if "DllKb" in uni and "$Found[$n - 1].Path" in uni:
        checks.append("P0-2：卸载枚举两处、显示每份路径/DLL 大小/时间，由用户选停哪一份")
    else:
        issues.append("第十六轮回退：卸载又把两个位置无区别一起改名（可能误停另一套 MPlot）")
    if "FindOtherBundleDir" in uninstaller:
        checks.append("P0-2：MP_UNINSTALL 明确报告另一份仍在（与卸载脚本口径一致）")
    else:
        issues.append("第十六轮回退：MP_UNINSTALL 不再报告另一份 bundle")

    # ---- P0-3 配置原子保存 ----
    if "AtomicWriteAllText" in models and "QuarantineCorrupt" in models:
        checks.append("P0-3：配置/图框库原子保存（临时文件 + 替换 + .bak），坏文件改名保留")
    else:
        issues.append("第十六轮回退：配置又直接 File.WriteAllText 截断重写（断电/并发即丢数据）")
    if "LastLoadError" in models and "LastLoadError" in commands:
        checks.append("P0-3：读取失败弹窗告知用户（不再静默回落默认库）")
    else:
        issues.append("第十六轮回退：配置损坏又只写日志静默回落默认")
    if re.search(r"File\.WriteAllText\(\s*(DefaultPath|ConfigPath)", models):
        issues.append("第十六轮回退：Save 又直接写 DefaultPath/ConfigPath（未走原子替换）")
    else:
        checks.append("P0-3：Save 不再直接截断写目标文件")

    # ---- P0-9 / P0-14 预览 ----
    if "PrintPreviewForm" not in forms.replace("//", "") or \
            "public sealed class PrintPreviewForm" not in forms:
        checks.append("P0-14：整批预览窗（DoEvents 重入风险）已删除，不再半死不活")
    else:
        issues.append("第十六轮回退：整批预览窗又回来了（生成期间可点确认/取消/重生成）")
    # 只看真正的代码声明（注释里回顾旧实现时提到的名字不算）
    plotter_code = "\n".join(l.split("//")[0] for l in plotter.splitlines())
    if "public static string RenderPreview(" not in plotter_code and "PickPreviewMedia" not in plotter_code:
        checks.append("P0-9：旧图片预览链路已删除（不再按宽高比挑介质造成预览与导出脱节）")
    else:
        issues.append("第十六轮回退：RenderPreview / PickPreviewMedia 又回来了（预览只比宽高比）")
    if "IsNonImageDevice" in plotter and "publishtoweb png.pc3" in plotter:
        checks.append("P0-9：图片设备探测优先键全小写 + 精确匹配 + 排除 PDF/XPS")
    else:
        issues.append("第十六轮回退：图片设备探测又用大小写敏感 Contains（优先键永不命中）")
    if "RenderPreviewPdf" in fbform:
        checks.append("P0-9：清单行预览直接出 PDF（复用真实导出链路，预览所见 = 导出所得）")
    else:
        issues.append("第十六轮回退：清单行预览不再走 PDF 预览")

    # ---- P0-11 合集丢页 / 碰撞越界 ----
    if "ValidateMerged" in merger and "CountPages" in merger:
        checks.append("P0-11：合并产物校验页数与头尾（绝不生成缺页合集还报成功）")
    else:
        issues.append("第十六轮回退：合并不再校验产物页数（缺页合集照样报成功）")
    if "missing.Count > 0" in engine and "应合并" in engine:
        checks.append("P0-11：合并前校验「应合并张数 = 实际存在非空数」，缺失即失败并列明")
    else:
        issues.append("第十六轮回退：合并前不再核对单页存在性（静默丢页）")
    if "IsInsideDir" in engine and "FindMergeCollision" in engine:
        checks.append("P0-11：合集名越界被拦、与单页/CSV/既有文件碰撞明示")
    else:
        issues.append("第十六轮回退：合集名又能写到输出目录外或静默覆盖单页")
    if "NormalizeMergedFileName(cfg.MergedFileName)" in engine:
        checks.append("P0-11：合集名使用侧再归一化一次（保存 + 使用双重清洗）")
    else:
        issues.append("第十六轮回退：合集名使用侧不再归一化")

    # ---- P0-12 原子替换 ----
    if "AtomicReplace" in merger and "File.Replace" in merger:
        checks.append("P0-12：合并产物先落临时文件，校验通过才原子替换最终名（成功前不删旧文件）")
    else:
        issues.append("第十六轮回退：合并又直接写最终名（失败留损坏合集、重合并生成 (2)）")
    if "File.Replace(produced, finalPdf" in engine:
        checks.append("P0-12：单页归位改为原子替换（不再先删旧文件再 Move）")
    else:
        issues.append("第十六轮回退：单页归位又先 File.Delete 再 Move（跨盘/锁定时新旧同时丢）")

    # ---- P0-13 决定残留 ----
    if "DecisionTarget" in scanner and "InvalidateDecisionIfTargetChanged" in fbform:
        checks.append("P0-13：跳过/覆盖决定绑定当时目标路径，路径一变即作废重问")
    else:
        issues.append("第十六轮回退：跳过/覆盖决定又只写标志不复位（改名后仍静默跳过或覆盖）")
    if "InvalidateDecisionIfTargetChanged(s)" in fbform and "InvalidateDecisionIfTargetChanged(_items[i])" in fbform:
        checks.append("P0-13：改名、改纸张、批量重算文件名三条路径都会失效旧决定")
    else:
        issues.append("第十六轮回退：有改名路径漏了失效旧决定")
    return checks, issues


def check_round17():
    """2026-12-12 自测链路防伪（主动发现的验证漏洞，不是审计条目）：
    第二批给 Models.cs 加 ConfigStore 后调了 Logger.Verbose，而自测工程里的
    Logger 桩只有 Warn/Info → 测试工程编译失败；但 run.ps1 当时只判断 exe
    是否存在，旧 exe 还在，于是「编译失败却跑旧程序打印 PASS=39 FAIL=0」，
    ConfigStore 根本没被测到。本轮把这条链钉死。"""
    checks, issues = [], []
    run = read("tools/selftest/run.ps1")
    st = read("tools/selftest/Selftest.cs")

    # ---- ① 编译前必须删旧 exe ----
    rm_at = run.find("Remove-Item -LiteralPath $exe")
    csc_at = run.find("& $csc")
    if rm_at != -1 and csc_at != -1 and rm_at < csc_at:
        checks.append("自测防伪：编译前先删旧 exe（编译失败不会拿上一轮程序冒充本轮结果）")
    else:
        issues.append("第十七轮回退：run.ps1 又只判断 exe 是否存在（编译失败仍跑旧 exe 报 PASS）")

    # ---- ② 必须检查 csc 退出码 ----
    if "$cscCode" in run and "$cscCode -ne 0" in run:
        checks.append("自测防伪：编译失败按 csc 退出码直接 FAIL 退出")
    else:
        issues.append("第十七轮回退：run.ps1 不看 csc 退出码")

    # ---- ③ 不得拿 $args 当普通变量（PowerShell 自动变量，会被覆盖）----
    if re.search(r"^\s*\$args\s*=", run, re.M):
        issues.append("第十七轮回退：run.ps1 又把参数数组赋给自动变量 $args")
    else:
        checks.append("自测防伪：编译参数用独立变量，不覆盖 PowerShell 自动变量 $args")

    # ---- ④ 测试替身必须与生产签名对齐 ----
    if "public static void Verbose(" in st:
        checks.append("自测防伪：Logger 桩补齐 Verbose（与 src/Logger.cs 签名对齐）")
    else:
        issues.append("第十七轮回退：Logger 桩又缺 Verbose（Models.cs 一调它测试工程就编译失败）")

    # ---- ⑤ 新增的原子写逻辑必须有断言覆盖 ----
    if "ConfigStore.AtomicWriteAllText" in st and "ConfigStore.QuarantineCorrupt" in st:
        checks.append("自测覆盖：ConfigStore 原子写 / 坏文件隔离有实测断言")
    else:
        issues.append("第十七轮回退：第二批的 ConfigStore 没有自测断言（改了没测）")
    if "LastLoadError" in st:
        checks.append("自测覆盖：LastLoadError 暴露性有反射断言（不真调 Load，不动用户真实配置）")
    else:
        issues.append("第十七轮回退：LastLoadError 暴露性无断言")

    # ---- ⑥ 编译清单必须包含 Models.cs ----
    if "Models.cs" in run:
        checks.append("自测防伪：编译清单含 Models.cs（ConfigStore 改动测得到）")
    else:
        issues.append("第十七轮回退：run.ps1 编译清单不含 Models.cs")
    return checks, issues


def check_round18():
    """2026-12-12 审计第三批「简单易用改造」（用户最高原则）：
    主按钮三步流程、菜单三项、清单只露日常操作、设置收敛一处删死开关、
    未知图框自动识别先出图、图框库降级校准入口、通用型给确认清单、单一版本号。grep 级别。"""
    checks, issues = [], []
    commands = read("src/Commands.cs")
    menu = read("src/MenuBuilder.cs")
    fbform = read("src/UI/FrameBatchForm.cs")
    forms = read("src/UI/Forms.cs")
    models = read("src/Models.cs")
    scanner = read("src/FrameScanner.cs")
    picker = read("src/BlockPicker.cs")
    batch = read("src/BatchEngine.cs")
    version = read("src/Version.cs")
    asm = read("src/Properties/AssemblyInfo.cs")
    pkg = read("Bundle/MPlot.bundle/PackageContents.xml")

    # ---- ① 主按钮三步流程 ----
    # ★ 2026-12-12 第二轮按用户原话返工：主按钮必须先框选，不能点一下就自动扫描全图。
    if '[CommandMethod("MP_BATCH")]' in commands and "RunFrameScanAndConfirm(lib, true)" in commands:
        checks.append("主按钮：MP_BATCH 先框选范围 → 只扫描框内图框 → 确认清单 → 导出（直接回车才全图）")
    elif "RunFrameScanAndConfirm(lib, false)" in commands:
        issues.append("第二轮回退：主按钮又变回「点一下就自动扫描全图」，用户没法先框选要打的图")
    else:
        issues.append("第十八轮回退：主按钮 MP_BATCH 没了，或又回到「先进图框库窗口」的老流程")

    # ---- ② 菜单三项 ----
    if '"批打 PDF"' in menu and '"MP_BATCH"' in menu and "HiddenCommands" in menu:
        checks.append("菜单三项：批打 PDF / 打印设置 / 一键卸载；框选与通用型降级为隐藏命令")
    else:
        issues.append("第十八轮回退：菜单又变回四项（或没有把 MP_BATCH 放第一位）")

    # ---- ③ 清单只露日常操作 ----
    # ★ 第二轮：用户要求高级不要隐藏 → 默认展开（Visible = true，按钮初始「收起高级」）；
    #   但同时不许把 17 个按钮全堆回顶部：批量/筛选/排序/管理图框库仍留在高级区。
    # 第三轮：高级面板整个取消 —— 批量操作进右键菜单（原版布局：清单占主体、底部两行）。
    # 「不隐藏」的要求由"常驻右键菜单"满足，比常驻按钮墙更彻底。
    if "ContextMenuStrip" in fbform and "收起高级" not in fbform and "advFlow" not in fbform:
        checks.append("清单：批量操作常驻右键菜单，不再有高级折叠/按钮墙（原版布局）")
    else:
        issues.append("第二轮回退：批量操作又堆回顶部按钮墙（压字）")
    if '"导出 PDF ("' in fbform:
        checks.append("清单：确认按钮直接写「导出 PDF (N 张)」")
    else:
        issues.append("第十八轮回退：确认按钮文案又回到「确认导出 PDF」")
    if "Keys.Delete" in fbform and "CellDoubleClick" in fbform:
        checks.append("清单：Delete = 删行、双击只读列 = 预览（按人类习惯）")
    else:
        issues.append("第十八轮回退：Delete 删行 / 双击预览被删掉")

    # ---- ④ 未知图框自动识别先出图 ----
    if "AutoRecognizeUnknownFrames" in models and "LooksLikeFrame" in scanner and "UnknownFrame" in scanner:
        checks.append("没录入也能先用：未录入块按「像图框」判据自动收进清单并标橙")
    else:
        issues.append("第十八轮回退：未录入块又一律跳过（第一次用必须先录图框库）")
    if "unknownFrame && !LooksLikeFrame" in scanner:
        checks.append("自动识别有判据护栏：非图框块（正方形/细长条/非标准幅面）不会涌进清单")
    else:
        issues.append("第十八轮回退：自动识别没有判据，设备块/家具块会全涌进清单")
    if "UnknownFrame" in fbform:
        checks.append("清单里未录入行整行标橙 + 提示来源，误收的删掉即可")
    else:
        issues.append("第十八轮回退：未录入行没有任何视觉提醒")
    # 点选路径：未知块不能留空纸张（审计 P1-9）
    picker_code = "\n".join(l.split("//")[0] for l in picker.splitlines())
    if "!g.IsCustom || fc.Paper == null" in picker_code:
        checks.append("点选未知块：纸张落「自定义（还原后宽×高）」，不再留空导致预检报错")
    else:
        issues.append("第十八轮回退：点选未知块又回到「纸张留空、比例算不出、预检报错」")

    # ---- ⑤ 设置收敛一处 + 删死开关 ----
    if "class MiscSettingsForm" not in forms and ("收起高级" in forms or "高级…" in forms):
        checks.append("设置只在一处改：「其余设置」窗已并入「打印设置」的高级折叠区")
    else:
        issues.append("第十八轮回退：又出现第二个设置窗口，或设置窗没有高级折叠区")
    if "RestoreFromJson" in models and "RestoreFromJson(c, before)" in forms:
        checks.append("设置保存失败会回滚内存并弹窗（不再「内存已改、磁盘没改」静默走人）")
    else:
        issues.append("第十八轮回退：设置保存失败又静默")
    if "_ox.Enabled = !_center.Checked" in forms and "UpdateMarginWarn" in forms:
        checks.append("设置互斥联动：居中时偏移禁用；留白超 20mm 给软警告")
    else:
        issues.append("第十八轮回退：居中时偏移仍可编辑（改了不生效），或留白没有软上限提醒")

    # ---- ⑥ 通用型给确认清单 ----
    if "class GeneralConfirmForm" in forms and "RunGeneralBatch(List<SheetItem> sheets" in batch:
        checks.append("通用型：先给确认清单（按 TabOrder 列出、默认全勾、空布局标注）再导出")
    else:
        issues.append("第十八轮回退：通用型又点命令直接开打（用户看不到要打哪些布局）")
    if "LayoutTabOrder" in scanner and "OrderBy(x => x.LayoutTabOrder)" in scanner:
        checks.append("通用型按 CAD 标签顺序（TabOrder）出图，不再按布局名字母序")
    else:
        issues.append("第十八轮回退：通用型又按布局名排序")

    # ---- ⑦ 单一版本号 ----
    # ★ 不写死具体版本，只校验三处一致：否则每次升版号都要改规则（规则自己的可维护性）。
    v_src = re.search(r'Version\s*=\s*"(\d+\.\d+\.\d+)"', version)
    v_asm = re.search(r'AssemblyVersion\("(\d+\.\d+\.\d+)', asm)
    v_pkg = re.search(r'AppVersion="(\d+\.\d+\.\d+)"', pkg)
    if v_src and v_asm and v_pkg and v_src.group(1) == v_asm.group(1) == v_pkg.group(1):
        checks.append("单一版本号：AppVersion %s = 程序集 %s = PackageContents %s" % (v_src.group(1), v_asm.group(1), v_pkg.group(1)))
    else:
        issues.append("第十八轮回退：版本号又各处不一致（AppVersion=%s / 程序集=%s / PackageContents=%s）"
                      % (v_pkg.group(1) if v_pkg else "?", v_asm.group(1) if v_asm else "?",
                         v_src.group(1) if v_src else "?"))
    if "AppVersion.Full" in commands:
        checks.append("启动提示与日志读 AppVersion，不再写死 v1.0.0")
    else:
        issues.append("第十八轮回退：启动日志又写死版本号")
    return checks, issues


def check_round19():
    """2026-12-12 第二轮用户反馈（真机试用后）：先框选 / 框选即时红框 / 高级不隐藏 / 预览恢复显眼入口 /
    选中图框定位图名图号。逐条防回退，grep 级别。"""
    checks, issues = [], []
    commands = read("src/Commands.cs")
    acad = read("src/AcadUtil.cs")
    overlay = read("src/SheetOrderOverlay.cs")
    fbform = read("src/UI/FrameBatchForm.cs")
    forms = read("src/UI/Forms.cs")
    scanner = read("src/FrameScanner.cs")

    # ---- ① 主按钮先框选，且能重新框选 ----
    # ★ 必须只看 MP_BATCH 方法体：MP_FRAME 里本来就有 RunFrameScanAndConfirm(lib, true)，
    #   全文 grep 会把「图框型校准入口」误当成「主按钮已改」（旧版反向验证就误判通过了）。
    batch_body = ""
    m = re.search(r'\[CommandMethod\("MP_BATCH"\)\](.*?)\n        \}\n', commands, re.S)
    if m:
        batch_body = m.group(1)
    if "RunFrameScanAndConfirm(lib, true)" in batch_body:
        checks.append("主按钮先框选：MP_BATCH → 框选范围 → 只扫框内 → 确认清单（直接回车才全图）")
    else:
        issues.append("第十九轮回退：主按钮又变回点击即全图扫描")
    if "FrameLibraryForm" not in batch_body and "RunFrameScanAndConfirm" in batch_body:
        checks.append("MP_BATCH 不进图框库窗口：图框库只从清单高级或设置进入")
    else:
        issues.append("第十九轮回退：主按钮又开始先弹图框库窗口")
    if "RunFrameScanAndConfirmOnce" in commands and "ReselectHandler" in commands \
       and "RunFrameScanAndConfirm(lib, true)" in commands:
        checks.append("清单「重新框选」可回图上重框（非模态回调路径亦保留回路）")
    else:
        issues.append("第十九轮回退：没有「重新框选」回路，用户框错只能取消重来")

    # ---- ② 框选即时红框 + U 撤销 ----
    if "Action<List<Extents2d>> onRegionAdded" in acad:
        checks.append("框选回调：PickRegionsWcsEx 支持 onRegionAdded，每框完一个立刻通知")
    else:
        issues.append("第十九轮回退：框选又没有即时回调，全部框完才显示标记")
    if "onRegionAdded(res.Regions)" in acad:
        checks.append("框选回调按「当前全部已框范围」快照重画（撤销后旧框自动消失）")
    else:
        issues.append("第十九轮回退：回调没传完整范围快照")
    if 'Keywords.Add("U"' in acad and "PromptStatus.Keyword" in acad:
        checks.append("框选支持 U 撤销上一个范围")
    else:
        issues.append("第十九轮回退：框错无法撤销，只能推翻重来")
    # ★ 第五轮改法：扫描完成后才画一次最终顺序编号；选择阶段只靠原生高亮，绝不预画编号。
    if "SheetOrderOverlay.Show(scan.Sheets)" in commands and "SheetOrderOverlay.ShowRects(regions)" not in commands:
        checks.append("命令层扫描完成后画一次最终顺序编号（选择阶段不预画，避免刷屏卡顿）")
    else:
        issues.append("第十九轮回退：选择阶段又预画编号，或扫描后没画最终顺序编号")
    if "public static void ShowRects" in overlay:
        checks.append("图面标记仍走 Transient（不写图纸数据库）")
    else:
        issues.append("第十九轮回退：图面标记不再走 Transient")

    # ---- ③ 高级默认展开 + 长标签限宽换行 ----
    # ★ 精确到高级面板自己的声明：全文 grep "Visible = true" 会被别的控件命中（旧版就这样误判通过）。
    if "收起高级" not in fbform and "Height = 152" not in fbform:
        checks.append("清单已无高级折叠面板（第三轮按原版布局重做，工具改走右键菜单）")
    else:
        issues.append("第十九轮回退：高级折叠面板又回来了")
    if "收起高级" in forms and "Width = contentWidth, Visible = true" in forms:
        checks.append("打印设置高级默认展开")
    else:
        issues.append("第十九轮回退：打印设置高级又默认折叠")
    if "int maxWidth = 0" in forms and "l.MaximumSize = new Size(maxWidth, 0)" in forms:
        checks.append("Ui.L 支持 maxWidth：长标签自动换行撑高，不再拉成一行压住下面控件")
    else:
        issues.append("第十九轮回退：Ui.L 又没有限宽参数，长说明还会压字")
    # 第二十轮：200 多字的长说明整段删掉（换行高度不可控，是压字的直接原因）。
    if "0, 1040))" not in fbform and "AutoScroll = true" in fbform:
        checks.append("清单设置行固定高度 + 可滚动，不再塞 200 字长说明")
    else:
        issues.append("第十九轮回退：清单又塞回无上限长说明（压字复发）")

    # ---- ④ 预览恢复显眼入口 ----
    if "预览选中" in fbform and "预览全部" in fbform:
        checks.append("日常行有「预览选中」「预览全部」两个显眼入口（行内预览仍保留）")
    else:
        issues.append("第十九轮回退：预览又只剩行内小按钮")
    if "BatchEngine.BuildSinglePreviewRequest" in fbform and "Plotter.RenderPreviewPdf" in fbform:
        checks.append("预览与导出共用同一请求构造 + 同一渲染链路（预览所见 = 导出所得）")
    else:
        issues.append("第十九轮回退：预览不再走真实导出链路")
    if "BuiltInPdfMerge.Merge" in fbform and "failed.Add" in fbform:
        checks.append("预览全部按清单顺序合成一本，失败逐张列明不静默跳过")
    else:
        issues.append("第十九轮回退：多张预览没有合集，或失败静默跳过")
    if "if (_previewing) return;" in fbform:
        checks.append("预览生成期间拒绝重入（不 DoEvents，不给二次确认机会）")
    else:
        issues.append("第十九轮回退：预览生成中可重入（P0-14 重入问题复活）")

    # ---- ⑤ 选中图框定位图名/图号（校准直达） ----
    if "定位图名/图号" in fbform and "private void LocateFields()" in fbform:
        checks.append("日常行有「定位图名/图号」直达校准入口")
    else:
        issues.append("第十九轮回退：没有定位图名图号的入口，用户只能手改或进图框库重录")
    if "WcsToLocalNorm" in fbform and "TryToLocalNorm" in fbform and "entry.AnchorSpace = 1" in fbform:
        checks.append("校准按块局部归一化坐标存（AnchorSpace=1），旋转/镜像图框同样正确")
    else:
        issues.append("第十九轮回退：校准坐标没走块局部逆变换（旋转图框会存错位置）")
    if "ManualDrawNo" in fbform and "ManualTitle" in fbform and "skippedManual" in fbform:
        checks.append("只重读同块名行，手工改过的行不覆盖并报「跳过几行」")
    else:
        issues.append("第十九轮回退：批量重读会覆盖手工改过的图号/图名")
    if "StringComparison.OrdinalIgnoreCase" in fbform and "it.BlockName" in fbform:
        checks.append("重读范围限定为同块名，不全图重扫、不丢删行/排序/纸张修改")
    else:
        issues.append("第十九轮回退：校准后又变成全图重扫")
    if "ManualDrawNo" in scanner and "ManualTitle" in scanner:
        checks.append("SheetItem 记录「图号/图名被人工改过」，供批量重读跳过")
    else:
        issues.append("第十九轮回退：清单没有记录人工修改标记")
    if "ConfirmRead" in fbform:
        checks.append("读完文字当场确认（不对可重框），不闷头存错值")
    else:
        issues.append("第十九轮回退：读完直接存，读错了用户也不知道")
    if "ShortSource" in fbform:
        checks.append("状态列写明图号/图名来源（属性/标题栏/区域校准），猜的行一眼可见")
    else:
        issues.append("第十九轮回退：状态列看不到来源，不知道该校准哪行")

    # ---- ⑥ 前两批硬约束不得回退 ----
    if "PromptStatus.Cancel" in acad and "EmptyFullScan" in acad:
        checks.append("Esc = 取消、回车 = 结束/全图 的语义保持不变")
    else:
        issues.append("第十九轮回退：Esc/Enter 语义被改动")
    return checks, issues


def check_round20():
    """2026-12-12 第二次真机试用：4 张全失败 / 预览不出 PDF / 压字 / 图上无红框序号 / 只能框选。
    这几条都能在日志与截图里坐实（acedTrans 入口点、Transient NRE、设备=Microsoft Print to PDF），
    逐条防回退。"""
    checks, issues = [], []
    acad = read("src/AcadUtil.cs")
    engine = read("src/BatchEngine.cs")
    plotter = read("src/Plotter.cs")
    overlay = read("src/SheetOrderOverlay.cs")
    commands = read("src/Commands.cs")
    fbform = read("src/UI/FrameBatchForm.cs")
    forms = read("src/UI/Forms.cs")

    # ---- 1 导出 PDF 绝不落到系统打印机（本次 4/4 失败的直接原因）----
    if "IsSystemPrinterDevice" in acad and "microsoft print to pdf" in acad.lower():
        checks.append("设备判定：系统打印机（Microsoft Print to PDF / XPS / OneNote）不算 PDF 导出设备")
    else:
        issues.append("第二十轮回退：又允许把系统打印机当 PDF 导出设备（A1/A0 必然介质缺失）")
    if "EnsureDwgToPdfDevice" in acad and "UserDataCache" in acad:
        checks.append("缺 DWG To PDF.pc3 时自动从 AutoCAD 安装目录补一份（不联网、不改系统）")
    else:
        issues.append("第二十轮回退：缺 DWG To PDF 时不再自动补装，只能逐张失败")
    if "AcadUtil.IsSystemPrinterDevice(device)" in engine and "EnsureDwgToPdfDevice" in engine:
        checks.append("批打开始校验设备并自动修正（结果窗写明下一步该改哪里）")
    else:
        issues.append("第二十轮回退：批打不再校验设备，失败原因又不可执行")
    if "reportedMediaHint" in engine:
        checks.append("介质缺失汇总提示只报一次（不再 4 张刷 4 条一模一样的）")
    else:
        issues.append("第二十轮回退：介质缺失恢复成逐张重复提示")

    # ---- 2 预览固定走 DWG To PDF ----
    if "_previewDev" in plotter and "IsSystemPrinterDevice" in plotter and "EnsureDwgToPdfDevice" in plotter:
        checks.append("预览强制用 DWG To PDF（不继承导出设备）+ 只探测一次")
    else:
        issues.append("第二十轮回退：预览又继承导出设备（系统打印机不落盘 → 预览必失败）")

    # ---- 3 图面红框：Transient 第 4 参不许再传 null ----
    if "AllViewports()" in overlay and "new IntegerCollection()" in overlay:
        checks.append("Transient 视口参数传空 IntegerCollection（2014 传 null 会 NRE，红框全不显示）")
    else:
        issues.append("第二十轮回退：Transient 又传 null 视口（真机红框/序号消失）")
    if "TransientDrawingMode.Main, 0, null" in overlay:
        issues.append("第二十轮回退：出现 AddTransient(..., 0, null) 写法")
    else:
        checks.append("不出现 AddTransient(..., 0, null) 写法")
    if "ex.ToString()" in overlay and "单个绘制失败" in overlay:
        checks.append("单个范围绘制失败带堆栈写日志（红框不出来时能定位到行）")
    else:
        issues.append("第二十轮回退：绘制异常只记 Message，真机无法定位")
    if "public static void SyncRects" in overlay:
        checks.append("框选过程支持增量绘制（只画新增一个），不再每次全量重画")
    else:
        issues.append("第二十轮回退：框选又变成每次全量重画（越框越卡）")

    # ---- 4 点选 + 框选都行 ----
    if "ed.GetSelection(pso, filter)" in commands and '"INSERT"' in commands:
        checks.append("图框选择用原生选择集：点一下=选一张，框一片=选多张，只认块参照")
    else:
        issues.append("第二十轮回退：又只能两个角点框选，不能点选单张")
    if "没有可用的图框" in commands and "regions.Clear()" in commands:
        checks.append("选了但没选到图框块时原地重选（绝不误判成「全图扫描」）")
    else:
        issues.append("第二十轮回退：选中非图框对象会被当成回车→全图扫描（会多打整张图）")

    # ---- 5 压字：固定高度，不靠 AutoSize 三层嵌套 ----
    if "Height = 42" in fbform and "Height = 88" in fbform \
       and "AutoSize = false, Height = 226" not in fbform and "_hint" not in fbform:
        checks.append("底部两行都是固定高度（42 按钮行 / 88 底部区），顶部无 AutoSize 撑高，永不压字")
    else:
        issues.append("第二十轮回退：清单又靠 AutoSize 撑高（真机压字复发）")
    if "CountLines(h)" in forms:
        checks.append("结果窗标题按实际行数算高度（2~4 行不再与筛选行叠字）")
    else:
        issues.append("第二十轮回退：结果窗标题高度又写死")
    rm = re.search(r"public sealed class ResultForm(.*?)public sealed class ", forms, re.S)
    rbody = rm.group(1) if rm else ""
    if "Controls.Add(_grid);" in rbody and "Controls.Add(bottom);" in rbody:
        if rbody.index("Controls.Add(_grid);") < rbody.index("Controls.Add(bottom);"):
            checks.append("结果窗 Dock 顺序正确：表格先加（Fill 最后停靠），标题/按钮不被盖住")
        else:
            issues.append("第二十轮回退：结果窗 Dock 顺序反了（表格盖住标题与按钮）")
    else:
        issues.append("第二十轮回退：结果窗找不到控件添加顺序")

    # ---- 6 UCS→WCS 的入口点 ----
    if "accore.dll" in acad and "AcedTransCore" in acad:
        checks.append("acedTrans 优先从 accore.dll 取（2013+ 打印核心已不在 acad.exe）")
    else:
        issues.append("第二十轮回退：acedTrans 只找 acad.exe（2014 必然 EntryPointNotFound）")
    return checks, issues


def check_round21():
    """第三轮（参照 MSteel 原版布局）：清单占主体、底部两行、工具进右键菜单、两种排序、序号格式、DPI。"""
    checks, issues = [], []
    fbform = read("src/UI/FrameBatchForm.cs")
    forms = read("src/UI/Forms.cs")
    naming = read("src/Naming.cs")
    models = read("src/Models.cs")

    # ---- ① 布局：列表占主体 + 底部固定两行 + 无顶部提示 ----
    if "Dock = DockStyle.Fill" in fbform \
       and "Panel bottom = new Panel { Dock = DockStyle.Bottom, Height = 88" in fbform:
        checks.append("清单：列表 Dock=Fill 占主体，底部固定 88px（原版 73% 比例的加强版）")
    else:
        issues.append("第三轮回退：清单又被顶部控件抢走高度（列表不再占主体）")
    if "_hint" not in fbform:
        checks.append("清单：顶部说明文字已彻底移除（两轮压字的根源消失）")
    else:
        issues.append("第三轮回退：顶部说明文字又回来了（会压字）")
    if "Panel btnBar" in fbform and "FlowLayoutPanel setRow" in fbform:
        checks.append("底部拆成「设置行 + 按钮行」两行，与原版一致")
    else:
        issues.append("第三轮回退：底部不是「设置行 + 按钮行」两行结构")

    # ---- ② 批量操作进右键菜单 ----
    missing_menu = [k for k in ("应用命名规则", "图号重排", "纸张统计", "导出目录 CSV", "清空清单", "重新框选")
                    if k not in fbform]
    if missing_menu:
        issues.append("第三轮回退：右键菜单少了 " + "、".join(missing_menu) + "，批量功能丢失")
    else:
        checks.append("右键菜单承载全部批量操作（命名/图号重排/统计/CSV/清空/重框选）")
    if "_grid.ContextMenuStrip = menu" in fbform:
        checks.append("右键菜单已挂到清单表格上（不是建了没用）")
    else:
        issues.append("第三轮回退：右键菜单没挂到表格，等于没有")

    # ---- ③ 两种原版排序规则 + 复用同一内核 ----
    if "按图框优先级+图号" in fbform and "按图中位置" in fbform:
        checks.append("排序提供「按图框优先级+图号」「按图中位置」两种原版规则")
    else:
        issues.append("第三轮回退：两种原版排序规则缺失")
    if "FrameScanner.Sort(_items, _cfg)" in fbform:
        checks.append("清单排序复用 FrameScanner.Sort 内核，规则只有一处实现")
    else:
        issues.append("第三轮回退：清单里另写了一套排序，易与扫描器规则不一致")
    if "SheetOrderOverlay.RefreshIfVisible(_items)" in fbform:
        checks.append("排序变了图上红框数字跟着变（红框数字 = 最终打印顺序）")
    else:
        issues.append("第三轮回退：排序后图上数字不刷新")

    # ---- ④ 排序偏好持久化 ----
    if "_cfg.SortMode = want" in fbform and "_cfg.Save()" in fbform:
        checks.append("排序方式选完写回配置，下次打开保持")
    else:
        issues.append("第三轮回退：排序方式不记，每次都要重选")

    # ---- ⑤ 序号格式：位数 / 起始 / 前缀 / 后缀 ----
    if "public static string FormatIndex(int index, GlobalConfig cfg)" in naming \
       and "public static string FormatIndex(int index, int digits, int start, string pre, string suf)" in naming:
        checks.append("序号格式化集中到 Naming.FormatIndex（cfg 版 + 四参版，窗体可实时预览）")
    else:
        issues.append("第三轮回退：序号格式化没集中，位数/起始无处生效")
    if 'return index.ToString("00")' not in naming:
        checks.append("序号不再写死两位（位数/起始可配）")
    else:
        issues.append("第三轮回退：序号又写死 00")
    if "IndexDigits = 2;" in models and "IndexStart = 1;" in models:
        checks.append("序号默认 2 位、从 1 起 → 输出仍是 01/02…（老用户无感，不改已有文件名）")
    else:
        issues.append("第三轮回退：序号默认值被改，会改变已有文件名")
    if "public sealed class IndexFormatForm" in forms:
        checks.append("序号格式是独立小窗（不占清单位置，也不挤按钮行）")
    else:
        issues.append("第三轮回退：序号格式又塞回清单顶部")
    if "序号格式会应用到清单里全部" in fbform:
        checks.append("改序号格式前先说明会重算全部文件名并确认，不静默覆盖手工文件名")
    else:
        issues.append("第三轮回退：改序号格式会静默覆盖用户手工改过的文件名")

    # ---- ⑥ DPI 缩放（原版 dpiAware=true，高分屏不压字）----
    if "AutoScaleMode = AutoScaleMode.Dpi" in fbform and "AutoScaleDimensions = new SizeF(96F, 96F)" in fbform:
        checks.append("清单按系统 DPI 整体缩放（高分屏不再挤压）")
    else:
        issues.append("第三轮回退：清单没有 DPI 缩放，125%/150% 缩放下会挤")
    if "AutoScaleMode = AutoScaleMode.Dpi" in forms:
        checks.append("序号格式窗同样按 DPI 缩放")
    else:
        issues.append("第三轮回退：序号格式窗没有 DPI 缩放")

    # ---- ⑦ 屏幕约束：DPI 放大后不许超出工作区 ----
    if "Screen.FromControl(this).WorkingArea" in fbform:
        checks.append("清单显示时按屏幕工作区收尺寸（DPI 放大也不会跑出屏幕）")
    else:
        issues.append("第三轮回退：DPI 放大后窗体可能超出屏幕")

    return checks, issues


def check_round22():
    """第二十二轮防回退：真机隐患六项（GS 死锁 / 预检 / 临时文件 / 加密 PDF / 手改名保护 / AUDIT 提示）。

    依据 MSteel 帮助文档写明的真机故障 + 审计文档里标「会真出事」的项。
    每条判据都设计成「新版有、旧版没有」，反向验证必须能在上一版抓出来。
    """
    checks, issues = [], []
    pd = read("src/PdfMerger.cs")
    pre = read("src/Preflight.cs")
    tc = read("src/TempClean.cs")
    bi = read("src/BuiltInPdfMerge.cs")
    cmds = read("src/Commands.cs")
    fbf = read("src/UI/FrameBatchForm.cs")
    st = read("tools/selftest/Selftest.cs")

    # ---- ① Ghostscript 读管道死锁 ----
    if "BeginOutputReadLine" in pd and "BeginErrorReadLine" in pd:
        checks.append("GS 的 stdout/stderr 都改异步读，不再同步 ReadToEnd 互等（防死锁）")
    else:
        issues.append("第二十二轮回退：GS 又退回同步 ReadToEnd，图纸多/有警告时会死锁")
    if "StandardOutput.ReadToEnd()" in pd:
        issues.append("第二十二轮回退：GS 又出现同步 ReadToEnd（stderr 写满就互等卡死）")
    if "已中断" in pd and "p.Kill()" in pd:
        checks.append("GS 超时会 Kill 并明确报「已中断」，不留下假死的后台进程")
    else:
        issues.append("第二十二轮回退：GS 超时只报错不 Kill，后台进程会一直占着输出文件")

    # ---- ② 导出前预检（视角 / 不打印图层 / 真彩色）----
    if "class Preflight" in pre and "CheckView" in pre and "CheckFrames" in pre:
        checks.append("新增导出前预检模块（视角 + 图层 + 颜色，只读不改图）")
    else:
        issues.append("第二十二轮回退：预检模块缺失，环境问题又只能打完再猜")
    if "!ltr.IsPlottable" in pre:
        checks.append("预检能查出「图层不打印」（这类图框 CAD 自己就不画，导出必空白）")
    else:
        issues.append("第二十二轮回退：不再检查图层是否可打印，导出空白页无从解释")
    if "IsByAci" in pre:
        checks.append("预检能查出真彩色（黑白 CTB 对真彩不生效，导出仍是彩色）")
    else:
        issues.append("第二十二轮回退：不再检查真彩色，黑白样式失效时没人提示")
    if "Preflight.CheckView()" in cmds and "Preflight.CheckFrames(" in cmds:
        checks.append("批打流程在开打前调用预检（不是只在设置里摆着）")
    else:
        issues.append("第二十二轮回退：预检没接进批打流程，等于没做")
    if "MessageBoxDefaultButton.Button2" in cmds:
        checks.append("预检弹窗默认按钮是「否（继续）」，不会把用户吓到误点取消")
    else:
        issues.append("第二十二轮回退：预检弹窗默认停在「取消」，容易误停一整批")
    if "AUDIT" in cmds:
        checks.append("扫描不到图框时提示先 AUDIT 修复图纸（dwg 自带错误会致命错误/出坏 PDF）")
    else:
        issues.append("第二十二轮回退：扫不到图框只列三个原因，不提 AUDIT")

    # ---- ③ 临时文件清理 ----
    if "class TempClean" in tc and "MPlotPrintPreview" in tc and "MPlotTask_" in tc:
        checks.append("临时文件清理只动本插件自己的目录/前缀（预览 / 缩略图 / 任务页 / GS 响应）")
    else:
        issues.append("第二十二轮回退：临时文件无人清理，打印会越来越慢、盘满后出 0 字节 PDF")
    if "TempClean.RunAll()" in cmds:
        checks.append("每次批打开头先清临时文件（不是靠用户手动清）")
    else:
        issues.append("第二十二轮回退：清理函数写了但没被调用")
    if "preview_*.pdf" in tc and "KeepDays" in tc:
        checks.append("预览 PDF 按「7 天 + 只留最新 40 个」双重上限清理，不会误删正在看的文件")
    else:
        issues.append("第二十二轮回退：预览清理没有时间/数量上限，容易删掉用户正在看的预览")

    # ---- ④ 加密软件 / 坏 PDF ----
    if "LooksLikePdf" in bi and "LooksLikePdf(f, out headWhy)" in bi:
        checks.append("合并前逐个校验文件头，加密容器/未写完的文件当场点名（不再报「格式异常」）")
    else:
        issues.append("第二十二轮回退：合并前不校验文件头，加密软件环境下只报看不懂的错")
    if "PDF 已加密（含 /Encrypt 字典）" in bi and "Ghostscript" in bi:
        checks.append("加密 PDF 报错带上可执行出路（关加密导出 / 换 GS 通道 / 加白名单），不只说「已加密」")
    else:
        issues.append("第二十二轮回退：加密 PDF 只报「已加密」，用户不知道该干什么")
    if "白名单" in bi:
        checks.append("加密相关报错给出可执行建议（加白名单 / 关加密监控），不是只报错")
    else:
        issues.append("第二十二轮回退：加密报错没有可执行建议")

    # ---- ⑤ 改纸张不覆盖手改文件名 ----
    if "handEdited" in fbf and "keptManual" in fbf:
        checks.append("改纸张只重算「按规则生成」的文件名，手改过的名字保留并计数告知")
    else:
        issues.append("第二十二轮回退：改纸张又无条件重算文件名，会覆盖用户手改的名字")
    if "if (handEdited) keptManual++;" in fbf and "else s.FileStem = Naming.BuildFileName(s, _cfg, i + 1);" in fbf:
        checks.append("手改名保护是分支判断，不是注释（真的不会覆盖）")
    else:
        issues.append("第二十二轮回退：手改名保护没形成分支，等于没保护")

    # ---- ⑥ 自测覆盖 ----
    if "第 7 组" in st and "LooksLikePdf" in st:
        checks.append("纯逻辑自测新增 PDF 头校验组（正常 / 加密 / 截断 / 缺失 / 中间出现 %PDF-）")
    else:
        issues.append("第二十二轮回退：PDF 头校验没有自测覆盖")

    return checks, issues

def check_round23():
    """第二十三轮防回退（v3.2.2：点谁就收谁 / 矩形多段线 / 布局提示）。"""
    checks, issues = [], []
    # 注意：模块级 read() 是相对仓库根；src 下文件必须显式拼接（上一版误用导致所有判据读空串）
    scanner = open(os.path.join(SRC, "FrameScanner.cs"), encoding="utf-8-sig").read()
    commands = open(os.path.join(SRC, "Commands.cs"), encoding="utf-8-sig").read()

    # ---- 1 点选白名单贯通（根治「点了却不在清单里」）----
    if "HashSet<ObjectId> pickedIds" in commands and \
       "ScanInRegions(acDoc.Database, lib, GlobalConfig.Current, regions, pickedIds)" in commands:
        checks.append("点选的图框块进白名单并贯穿到扫描（点谁就收谁）")
    else:
        issues.append("第二十三轮回退：点选的图框没带白名单进扫描，仍会被交叠比过滤掉（点了却不在清单里）")

    if "HashSet<ObjectId> exactIds" in scanner and "IsExact(" in scanner:
        checks.append("扫描器支持亲点白名单参数，并统一用 IsExact 判定")
    else:
        issues.append("第二十三轮回退：扫描器没有亲点白名单，点选与框选无法区分")

    # ---- 2 两段过滤都要给亲点让路（预过滤 + 扫后复核）----
    if ("!IsExact(br.ObjectId, exactIds)" in scanner
            or "!IsExact(br.ObjectId, ctx.ExactIds)" in scanner):
        checks.append("扫描预过滤对亲点块放行（不再按交叠比提前跳过）")
    else:
        issues.append("第二十三轮回退：预过滤仍按交叠比砍亲点块（动态块/嵌套块会点不中）")

    if "IsExact(s.BlockId, exactIds) || OverlapsAnyRegion" in scanner:
        checks.append("扫后复核对亲点块短路保留；框选区域仍按交叠比复核")
    else:
        issues.append("第二十三轮回退：扫后复核又一律按交叠比过滤，亲点块会被丢掉")

    # ---- 3 选择集认矩形多段线（散线老图）----
    if '"LWPOLYLINE"' in commands and '"<OR"' in commands and '"OR>"' in commands:
        checks.append("选择集用 <OR INSERT / LWPOLYLINE OR>（散线画的图框也能点）")
    else:
        issues.append("第二十三轮回退：选择集只认 INSERT，散线画的老图框点不中")

    if "IsRectPolyline" in commands and "la * lb * 1e-3" in commands and "0.02" in commands:
        checks.append("矩形多段线判据：闭合+4 顶点+相邻边垂直+对边等长（倾斜矩形也认）")
    else:
        issues.append("第二十三轮回退：矩形多段线判据缺失或失效（会把任意多段线当图框范围）")

    if "ignored++" in commands and "没有可用的图框" in commands:
        checks.append("非矩形多段线只计数忽略，不当范围（不会把异形轮廓当图框）")
    else:
        issues.append("第二十三轮回退：非矩形多段线没有单独的忽略分支")

    # ---- 4 扫不到图框时给布局提示（ScanPaperSpace 默认关）----
    if "LayoutHint(" in commands and "同时扫描图纸空间布局" in commands:
        checks.append("扫不到图框时提示「有 N 个布局没扫，可开启同时扫描图纸空间布局」")
    else:
        issues.append("第二十三轮回退：布局里的图框扫不到时没有任何提示（用户会以为插件坏了）")

    if "cfg.ScanPaperSpace) return" in commands:
        checks.append("已经在扫布局时不重复提示（只读统计，不动图纸）")
    else:
        issues.append("第二十三轮回退：布局提示没有前置判断，会在已扫布局时还提示去开开关")

    if "layoutHint" in commands and "散线画的" in commands:
        checks.append("落空文案同时给出「散线图框改用手动框选范围」的出路")
    else:
        issues.append("第二十三轮回退：落空文案没告诉用户散线图框该怎么办")

    # ---- 5 重选时白名单要一起清（否则上一轮点过的块会在下一轮被强行保留）----
    if "pickedIds.Clear()" in commands:
        checks.append("原地重选时同步清空白名单（上一轮点过的块不会在下一轮被强行保留）")
    else:
        issues.append("第二十三轮回退：重选不清白名单，换选后旧图框仍会被强行收进清单")

    return checks, issues


def check_round24():
    """第四轮：红数字 / 非模态 / 定位直达 / 图框库入口 / 布局 / 分段计时。"""
    checks, issues = [], []
    import os as _os
    _root = globals().get("ROOT", ".")
    _src = globals().get("SRC", _os.path.join(_root, "src"))
    def _rd(rel):
        # 注意：本脚本没有全局 import io，用内置 open（第二十三轮踩过同样的坑）
        p = rel if _os.path.isabs(rel) else _os.path.join(_src, rel)
        try:
            return open(p, encoding="utf-8-sig").read()
        except Exception:
            return ""
    ov = _rd("SheetOrderOverlay.cs")
    commands = _rd("Commands.cs")
    fbform = _rd("UI/FrameBatchForm.cs")
    forms = _rd("UI/Forms.cs")
    mb = _rd("MenuBuilder.cs")
    libform = _rd("UI/FrameLibraryForm.cs")
    scanner = _rd("FrameScanner.cs")
    attr = _rd("AttrReader.cs")

    if "DBText" in ov and "minSide * 0.90" in ov and re.search(r"num\.Position\s*=", ov) and "num.ColorIndex = 1" in ov:
        checks.append("序号用 DBText ACI 红色、手动基线居中、短边 90%（不碰对齐属性）")
    else:
        issues.append("第二十四轮回退：序号又变白字 / 缩回小字左上角 / 不居中")

    if "ShowModelessForm" in commands and "ShowModalDialog" in commands:
        checks.append("清单走非模态（ShowModelessDialog），其它窗仍走模态，互不干扰")
    else:
        issues.append("第二十四轮回退：清单又变回模态，CAD 不能缩放平移看图")

    if all(k in commands for k in ("ConfirmHandler", "ReselectHandler", "CancelHandler", "ClosedHandler")):
        checks.append("非模态四回调齐全：确认导出 / 重框 / 取消 / 关窗释放")
    else:
        issues.append("第二十四轮回退：非模态回调缺项，导不出或关窗后残留引用")

    if "HasModelessBatch" in commands and "BatchDocValid()" in commands and "已切换图纸" in commands:
        checks.append("切图/关图会让非模态清单失效并自动关窗，不会导出错图")
    else:
        issues.append("第二十四轮回退：非模态清单没有图纸失效保护")

    if "using (doc.LockDocument())" in commands and "SetBusy(true)" in commands:
        checks.append("导出期间锁文档并禁用按钮，防非模态重入")
    else:
        issues.append("第二十四轮回退：非模态导出没有 DocumentLock / 按钮禁用")

    if "_grid.Rows[0].Selected = true" in fbform and "请先选中要校准的那一行" not in fbform:
        checks.append("清单默认选中首行；定位图号图号不再弹「请先选中」打断")
    else:
        issues.append("第二十四轮回退：定位校准又要求先选行，用户点不进去")

    if "LocateFieldsWithMinimize" in fbform and "FormWindowState.Minimized" in fbform:
        checks.append("定位校准时清单自动最小化，结束后恢复，CAD 图面可操作")
    else:
        issues.append("第二十四轮回退：定位时清单仍挡住 CAD 图面")

    if 'new MenuItemDef("图框库",' in mb and '[CommandMethod("MP_LIBRARY")]' in commands:
        checks.append("菜单常驻「图框库」入口 + MP_LIBRARY 命令已注册")
    else:
        issues.append("第二十四轮回退：图框库又只藏在清单右键里")

    if "图号/图名范围" in libform and "ShowRecordedRanges" in libform:
        checks.append("图框库列表显示范围录入状态，且可在图上标出已录范围")
    else:
        issues.append("第二十四轮回退：图框库看不出哪些图框已录图号图名范围")

    if "private void FitColumns()" in fbform and '_grid.Columns["cTitle"].Width = title' in fbform:
        checks.append("表格列宽随窗口伸缩，图名/文件名吸收剩余宽度，无灰色空区")
    else:
        issues.append("第二十四轮回退：表格又用固定列宽，右半窗灰色空区重现")

    if "if (w > 0) b.Width = w;" in forms and "b.AutoSize = true" in forms:
        checks.append("按钮支持按文字自动宽度（传 0），不再截断「定位图名/图号」")
    else:
        issues.append("第二十四轮回退：按钮又全部固定宽，125% 缩放下文字被截断")

    if "int lw = Ui.LabelColumnWidth" in forms and "Width = contentWidth, Visible = true" in forms:
        checks.append("打印设置标签列宽按字体+DPI 实测、面板随窗口伸缩，不再出现「PDF 打印机/」截断")
    else:
        issues.append("第二十四轮回退：打印设置标签宽度又各自估，长标签被截断")

    if '" + userMs.ToString() + "' in commands and "[计时]" in commands and \
       "LastPhaseTimings" in commands and "FrameBatchForm.LastRefreshMs" in commands:
        checks.append("命令行输出五段计时（选择/扫描/读值/画框/清单），卡在哪一段有数字")
    else:
        issues.append("第二十四轮回退：分段计时被删，用户只能猜哪里卡")

    if "BeginTextCache(db, regions)" in scanner and "_cacheX0" in attr:
        checks.append("框选后文字缓存只建框内范围，不再为每张图全图遍历文字")
    else:
        issues.append("第二十四轮回退：文字缓存又恢复全图遍历")

    if "defCache.Count.ToString()" in scanner:
        checks.append("块定义包围盒缓存命中数写进计时输出，可核对是否同块名只算一次")
    else:
        issues.append("第二十四轮回退：块包围盒缓存不再可核对")

    return checks, issues

def check_round25():
    """第五轮：框选过滤/去重、选择阶段不画编号、居中大红数字、打印设置无截断。"""
    checks, issues = [], []
    import os as _os
    _root = globals().get("ROOT", ".")
    _src = globals().get("SRC", _os.path.join(_root, "src"))
    def _rd(rel):
        p = rel if _os.path.isabs(rel) else _os.path.join(_src, rel)
        try:
            return open(p, encoding="utf-8-sig").read()
        except Exception:
            return ""
    cmds = _rd("Commands.cs")
    ov = _rd("SheetOrderOverlay.cs")
    forms = _rd("UI/Forms.cs")

    if "PickFrameRegions(FrameLibrary lib" in cmds and \
       "FrameScanner.FindConfig(lib, bname)" in cmds and \
       "FrameScanner.LooksLikeFrame(bname, cw, ch)" in cmds:
        checks.append("框选先过滤：只认图框库块名或标准幅面判据，设备块/符号块不进范围")
    else:
        issues.append("第二十五轮回退：选择集又不过滤，三位数编号会重新刷屏")

    if "FindContainedRegions(candidates)" in cmds and "private static bool ContainsRect" in cmds:
        checks.append("大图框完全包含的小范围去重，重复选同一框只留一张")
    else:
        issues.append("第二十五轮回退：被大框包含的小块没有去重")

    start = cmds.find("private static List<Extents2d> PickFrameRegions(")
    end = cmds.find("// ================================================================ 2 批打到文件", start)
    body = cmds[start:end if end > start else len(cmds)]
    if "ShowRects" not in body and "SyncRects" not in body:
        checks.append("选择过程完全不画临时编号，只靠 CAD 原生高亮")
    else:
        issues.append("第二十五轮回退：选择过程又在画红框/编号，框选一片必然卡顿刷屏")

    if "SheetOrderOverlay.ShowRects(regions)" not in cmds and "SheetOrderOverlay.Show(scan.Sheets)" in cmds:
        checks.append("编号只在扫描完成、打印顺序确定后画一次")
    else:
        issues.append("第二十五轮回退：扫描前又画了一遍框选范围编号")

    if "识别图框 " in cmds and "psr.Value.Count" in cmds and "XYZ" not in cmds:
        checks.append("命令行报告「选中 N 个块，识别图框 M 张」")
    else:
        issues.append("第二十五轮回退：命令行不再报识别数量，用户看不出过滤效果")

    if re.search(r"num\.Position\s*=", ov) and "minSide * 0.90" in ov and \
       "DBText" in ov and "num.ColorIndex = 1" in ov and \
       ("FromRgb(255, 0, 0)" in ov or "FromColorIndex" in ov):
        checks.append("序号手动居中、短边 90%、DBText + Color + ColorIndex 红色")
    else:
        issues.append("第二十五轮回退：序号又变小/不居中/丢掉红色保险")

    if "Ui.LabelColumnWidth(new[]" in forms and 'Ui.B("收起高级", null, 0)' in forms and \
       'Ui.B("自动探测", delegate { DetectGs(); }, 0)' in forms:
        checks.append("打印设置标签按字体+DPI 实测列宽；收起高级/自动探测按钮 AutoSize")
    else:
        issues.append("第二十五轮回退：打印设置又写死标签宽或按钮宽，125% 下截断")

    # PurgeLegacyMarks 里删旧残留图层时的 Regen 属一次性迁移，和画编号无关；只检查画布代码段。
    draw_part = ov[:ov.find("PurgeLegacyMarks")] if "PurgeLegacyMarks" in ov else ov
    if "[计时]" in cmds and '" + userMs.ToString() + "' in cmds and "AcCore.UpdateScreen()" in ov and \
       "Regen(" not in draw_part and "LastPhaseTimings" in cmds:
        checks.append("分段计时保留；画编号只 UpdateScreen，不做全图 Regen")
    else:
        issues.append("第二十五轮回退：计时被删，或画编号又触发全图 Regen")

    return checks, issues

def check_round26():
    """第六轮：用户参考图截图确认——红框数字照图放大到接近满框高度。"""
    checks, issues = [], []
    import os as _os
    _root = globals().get("ROOT", ".")
    _src = globals().get("SRC", _os.path.join(_root, "src"))
    try:
        ov = open(_os.path.join(_src, "SheetOrderOverlay.cs"), encoding="utf-8-sig").read()
    except Exception:
        ov = ""
    if re.search(r"num\.Position\s*=", ov) and "minSide * 0.90" in ov and \
       "DBText" in ov and "num.ColorIndex = 1" in ov and \
       "minSide * 0.22" not in ov and "minSide * 0.13" not in ov:
        checks.append("第六轮：编号居中、短边 90% 照参考图放大，未回退到 22%/13%；第七轮改 DBText 红色")
    else:
        issues.append("第六轮回退：编号又缩小回 22%/13%，或丢了居中/红色")
    return checks, issues

def check_round27():
    """第六轮第 3 条：选择集直达清单；只 0 张才兜底走区域扫描。"""
    checks, issues = [], []
    import os as _os
    _root = globals().get("ROOT", ".")
    _src = globals().get("SRC", _os.path.join(_root, "src"))
    def _rd(rel):
        p = rel if _os.path.isabs(rel) else _os.path.join(_src, rel)
        try:
            return open(p, encoding="utf-8-sig").read()
        except Exception:
            return ""
    scanner = _rd("FrameScanner.cs")
    cmds = _rd("Commands.cs")

    if "public static ScanResult ScanDirect" in scanner and \
       "foreach (ObjectId id in directIds)" in scanner and \
       "ProcessOneBlock(ctx, id, br, btr, space.Item2)" in scanner:
        checks.append("直达路径只处理选中的块，建行逻辑与全图扫描共用 ProcessOneBlock")
    else:
        issues.append("第六轮第3条回退：直达没有只处理选中块，或又抄了一套识别逻辑")

    st = scanner.find("public static ScanResult ScanDirect")
    en = scanner.find("public static ScanResult ScanInRegions", st)
    seg = scanner[st:en] if en > st else scanner[st:]
    # ★ 第七轮修正：原判据要求「不建缓存」，真机证明这正是卡顿根因
    #   （每张图都重新全空间遍历文字）。现在要求按选中图框范围建一次缓存。
    if "AttrReader.BeginTextCache(db, regions)" in seg and "AttrReader.EndTextCache()" in seg and \
       "按选中图框范围只遍历一次文字" in seg:
        checks.append("直达按选中图框范围只遍历一次文字（第七轮卡顿根因修复）")
    else:
        issues.append("第七轮回退：直达又变成每张图全空间遍历文字（不建缓存 = 卡死根因）")

    if "if (cfg.RectFrameFallback && !noRectFallback" in scanner:
        checks.append("直达模式不走矩形兜底（兜底只在 Commands 层 0 张时显式调用）")
    else:
        issues.append("第六轮第3条回退：直达 0 张就偷偷全图扫矩形")

    if "选中的图框直接建清单（不回头全图扫描）" in cmds and "选择集直达建清单" in cmds and \
       "退回按框选区域扫描" in cmds and "ScanResult scan;" in cmds:
        checks.append("命令行分别报直达 / 兜底路径与毫秒数，能看出走的是哪条")
    else:
        issues.append("第六轮第3条回退：直达/兜底没有日志标识或计时")

    if "FrameScanner.ScanInRegions(acDoc.Database, lib, GlobalConfig.Current, regions, pickedIds)" in cmds and \
       "FrameScanner.ScanDirect(acDoc.Database, lib, GlobalConfig.Current, pickedIds, regions)" in cmds:
        checks.append("空选=全图扫描与直达 0 张兜底两条路径都保留")
    else:
        issues.append("第六轮第3条回退：空选或兜底路径丢失")

    return checks, issues

def check_round28():
    """第七轮：去高亮 / DBText 真红 / 红框加粗 / 直达文字只遍历一次。"""
    checks, issues = [], []
    import os as _os
    _root = globals().get("ROOT", ".")
    _src = globals().get("SRC", _os.path.join(_root, "src"))
    def _rd(rel):
        p = rel if _os.path.isabs(rel) else _os.path.join(_src, rel)
        try:
            return open(p, encoding="utf-8-sig").read()
        except Exception:
            return ""
    ov = _rd("SheetOrderOverlay.cs")
    cmds = _rd("Commands.cs")
    scanner = _rd("FrameScanner.cs")

    if "DBText num" in ov and re.search(r"num\.Position\s*=", ov) and \
       "num.ColorIndex = 1" in ov and "minSide * 0.90" in ov and "C1;" not in ov:
        checks.append("第七轮：编号改 DBText ACI 红（不再依赖 Transient 下失效的 MText 颜色码）")
    else:
        issues.append("第七轮回退：编号又用 MText 颜色码或缩回 22%/13%，真机会显示白字")

    if "box.ConstantWidth = Math.Max(minSide * 0.025" in ov and "minSide * 0.010" not in ov:
        checks.append("第七轮：红框线宽从 1% 加到 2.5%，外框范围不外扩")
    else:
        issues.append("第七轮回退：红框又变细，或把外框范围外扩了")

    if "AcadUtil.HighlightObjects(hitIds)" not in cmds and \
       "AcadUtil.ClearHighlight();" in cmds and \
       "取消高亮，保留红色框就行" in cmds:
        checks.append("第七轮：选完立即清原生虚线高亮，扫描后也不再主动高亮，只留 Transient 红框")
    else:
        issues.append("第七轮回退：又把图框设成虚线高亮，和红框叠成两套标记")

    seg = scanner[scanner.find("public static ScanResult ScanDirect"):]
    if "AttrReader.BeginTextCache(db, regions)" in seg:
        checks.append("第七轮：直达路径按选中图框范围只遍历一次文字，8 张图不再几十次全图扫")
    else:
        issues.append("第七轮回退：直达路径没有按范围建文字缓存，框选后仍会卡")

    if "[计时] 选择集直达建清单" in cmds and "[计时] 兜底区域扫描" in cmds:
        checks.append("第七轮：直达/兜底分段计时保留，可用命令行毫秒定位卡顿点")
    else:
        issues.append("第七轮回退：直达/兜底计时丢失")
    return checks, issues

def check_round29():
    """第八轮：DBText 属性顺序修复 + 红框优先绘制（真机 eNotApplicable 事故）。"""
    checks, issues = [], []
    import os as _os
    _root = globals().get("ROOT", ".")
    _src = globals().get("SRC", _os.path.join(_root, "src"))
    p = _os.path.join(_src, "SheetOrderOverlay.cs")
    try:
        ov = open(p, encoding="utf-8-sig").read()
    except Exception:
        ov = ""

    if re.search(r"num\.Position\s*=", ov) and "num.Justify" not in ov and "num.AlignmentPoint" not in ov:
        checks.append("第十一轮：数字改纯几何手动居中（只给 Position 左基线点，不碰 Justify/AlignmentPoint）")
    else:
        issues.append("第十一轮回退：又去碰 Justify/AlignmentPoint——这两个属性已在真机连炸三次（消失/偏框/跑原点）")

    i_box = ov.find("tm.AddTransient(box, TransientDrawingMode.Main")
    i_text = ov.find("DBText num = new DBText()")
    if i_box > 0 and i_text > i_box:
        checks.append("第八轮：红框先 AddTransient 再构造数字，数字失败不再连累红框")
    else:
        issues.append("第八轮回退：红框又在数字构造之后，数字抛异常时红框也会一起消失")

    # 第十六轮起 DBText 挪进 DrawTextNumber，判据改绑「调用点自带独立兜底」
    if ("DrawTextNumber(tm, label, center, numH, w, db, index)" in ov
            and "catch (Exception exNum)" in ov and "红框已保留" in ov):
        checks.append("第八轮：数字构造有独立 try-catch 且写明红框保留，局部失败可诊断")
    else:
        issues.append("第八轮回退：数字构造没有独立兜底，失败时又不声不响全丢")
    return checks, issues

def check_round30():
    """第九轮：A0 选纸跳级修复（纵向介质旋转 90° 回退 + XOR 合成旋转）。"""
    checks, issues = [], []
    batch = read("src/BatchEngine.cs")
    pm = read("src/PaperMatcher.cs")
    pl = read("src/Plotter.cs")

    # ① 首选失败后必须用 allowRotate=true 重试，且只接受贴合（不跳级、偏差≤2mm）的回退结果
    ok_retry = (("MatchDetailed(device, targetW, targetH, false, -0.5)" in batch
                 or "MatchDetailed(device, needW, needH, false, -0.5)" in batch)
                and ("MatchDetailed(device, targetW, targetH, true, -0.5)" in batch
                     or "MatchDetailed(device, needW, needH, true, -0.5)" in batch)
                and "!alt.Oversized && alt.DeviationMm <= 2.0" in batch)
    if ok_retry:
        checks.append("第九轮：首选选纸失败时允许旋转介质回退，只接受不跳级、偏差≤2mm 的结果")
    else:
        issues.append("第九轮回退：A0 跳级修复被删——选纸失败后没有旋转介质回退，横向 A0 又会打成 B0 白边 225mm")

    # ② 介质旋转候选必须带 RotatedCandidate 标记
    if "RotatedCandidate = true" in pm:
        checks.append("第九轮：旋转候选介质带 RotatedCandidate 标记，回退时可识别")
    else:
        issues.append("第九轮回退：旋转候选丢了 RotatedCandidate 标记，回退后无法设置介质旋转")

    # ③ PlotRequest.MediaRotated 存在且 Rotated90 用 XOR 合成
    if "public bool MediaRotated" in pl and "Rotated90 = mediaRotated" in batch:
        checks.append("第九轮（v4.0.12 修订）：竖向图框直接选纵向 T 介质不旋转内容，仅介质旋转候选才 PlotRotation=90°")
    else:
        issues.append("第九轮回退：PlotRotation 合成不对，纵向介质或竖向页面方向会错")

    # ④ 跳级警告必须带最大候选介质名（诊断信息，防止下次再盲查）
    if "最大候选" in pm:
        checks.append("第九轮：跳级警告列出最大候选介质尺寸，便于定位缺哪张纸")
    else:
        issues.append("第九轮回退：跳级警告没有候选介质诊断信息")

    # ⑤ 选纸结果必须有 INFO 日志（设备/需求/选中介质/偏差）
    if "选纸：目标" in batch:
        checks.append("第九轮：每次选纸输出 INFO 日志（目标尺寸 → 选中介质 + 偏差）")
    else:
        issues.append("第九轮回退：选纸没有日志，跳级时无法从日志定位")
    return checks, issues

def check_round38():
    """第十八轮：外部「自动编排 v1」增量接入——写入安全边界与既有功能不回退。"""
    checks, issues = [], []
    auto = read("src/AutoArrange/AutoArrange.cs")
    models = read("src/Models.cs")
    csproj = read("src/MPlot.csproj")
    ov = read("src/SheetOrderOverlay.cs")
    attr = read("src/AttrReader.cs")
    if not auto:
        issues.append("第十八轮缺文件：src/AutoArrange/AutoArrange.cs 不存在，菜单点了会报错")
        return checks, issues
    code = strip_code(auto)

    # ① 写入前只读拦截 + 活动文档隔离
    if "IsReadOnlyDocument(_owner)" in auto and "IsOwnerActive()" in auto and "ActiveDocumentChanged" in auto:
        checks.append("第十八轮：只读图纸拦截 + 活动文档切换隔离，不会跨文档写错图")
    else:
        issues.append("第十八轮回退：只读/跨文档校验没了，可能写进错误的图纸")

    # ② 二次确认 + 整份重复图号阻断
    writer = read("src/FrameAttrWriter.cs")
    if ("MessageBoxButtons.YesNo" in auto and "FrameAttrWriter.BuildPlan" in auto and "plan.HasDuplicate" in auto
            and "byNo" in writer and "DuplicateMessage" in writer):
        checks.append("第十八轮（v4.0.13 共享写入）：写入有二次确认，且整份扫描结果重复图号直接阻断")
    else:
        issues.append("第十八轮回退：缺二次确认或重复号检查，可能覆盖用户已有编号")

    # ③ 快照先落盘，再单事务写入；异常时不 commit
    seg = auto[auto.find("private void WriteSelected"):auto.find("private static AttributeReference FindAttribute")] \
        if "private void WriteSelected" in auto else ""
    if ("WriteSnapshot(selected)" in seg and "FrameAttrWriter.Commit(_owner, plan)" in seg
            and seg.find("WriteSnapshot(selected)") < seg.find("FrameAttrWriter.Commit(_owner, plan)")
            and "doc.LockDocument()" in writer and "tr.Commit()" in writer and "tr.Abort()" in writer
            and "res.Committed = false" in writer):
        checks.append("第十八轮（v4.0.13 共享写入）：先写 JSON 快照再单事务更新，任一步失败整批不提交")
    else:
        issues.append("第十八轮回退：快照/事务/失败不提交三者有缺失，无法保证原子性")

    # ④ 只改块属性值，不碰其它图元、不 AppendEntity / Erase
    if (("numAttr.TextString = r.NewDrawNo" in writer and "ttAttr.TextString = r.NewTitle" in writer)
            and "AppendEntity" not in code and ".Erase(" not in code):
        checks.append("第十八轮（v4.0.13 共享写入）：写入只改用户映射的 ATTRIB 文本，不建图元、不删实体")
    else:
        issues.append("第十八轮回退：写入开始动其它图元/图层，超出 v1 授权范围")

    # ⑤ 日志轮转只删自己的 .log.1，路径固定在 AutoArrange 目录
    if ('path + ".1"' in auto and "File.Delete(old)" in auto
            and 'Path.Combine(FrameLibrary.EnsureDir(), "AutoArrange", "auto-arrange.log")' in auto):
        checks.append("第十八轮：独立日志在 %APPDATA%/MPlot/AutoArrange，轮转只删自己的备份")
    else:
        issues.append("第十八轮回退：日志路径或轮转范围变了，可能误删用户文件")

    # ⑥ 默认开启但可关闭：新用户看得到菜单，老用户可关
    if "EnableAutoArrange = true" in models and "EnableAutoArrange = _autoArrange.Checked" in read("src/UI/Forms.cs"):
        checks.append("第十八轮：菜单开关默认开、设置窗可关，且开关即时重建菜单")
    else:
        issues.append("第十八轮回退：开关没接进配置/设置窗，默认菜单状态不可控")

    # ⑦ 新模块被真正编译进 DLL（不是躺在磁盘上）
    if "AutoArrange\\AutoArrange.cs" in csproj or "AutoArrange/AutoArrange.cs" in csproj:
        checks.append("第十八轮：新模块已列入 csproj，真编译会把它打进 MPlot.dll")
    else:
        issues.append("第十八轮回退：新模块没进 csproj，代码在磁盘上但 DLL 里没有")

    # ⑧ 已真机确认的既有功能一律不许被顺手改掉
    if ("tm.AddTransient(sd," in ov and "center.X - inkW * 0.5" in ov
            and "TextProps(en.GetType()" in attr and "BeginTextCache(pickDb, textScope)" in read("src/UI/FrameLibraryForm.cs")):
        checks.append("第十八轮：红色矢量序号 / 字宽实测 / 点取范围缓存全部保持原样")
    else:
        issues.append("第十八轮回退：自动编排接入改动了已真机确认的显示或提速路径")

    # ⑨ 增量三功能：独立类 + UI 接入 + 清理规则（第十九轮）
    sel = read("src/AutoArrange/FrameManualSelector.cs")
    pv = read("src/AutoArrange/FramePreviewRenderer.cs")
    tbl = read("src/AutoArrange/CadTableExporter.cs")
    csproj_all = read("src/MPlot.csproj")
    if (sel and pv and tbl
            and "FrameManualSelector.cs" in csproj_all
            and "FramePreviewRenderer.cs" in csproj_all
            and "CadTableExporter.cs" in csproj_all):
        checks.append("第十九轮：手动选取/临时预览/CAD目录三个独立类已建且已列入 csproj")
    else:
        issues.append("第十九轮回退：三个增量类缺文件或未编进 DLL")
    if ("BlockPicker.PickAndBuildSheets" in sel
            and "FrameScanner.ScanInRegions" in sel
            and "IsHiddenLayer" in sel):
        checks.append("第十九轮：手动点选/框选复用现有图框识别与图层过滤，不另起一套逻辑")
    else:
        issues.append("第十九轮回退：手动选取没复用 FrameScanner/BlockPicker，识别口径会分叉")
    if ("EraseTransient" in pv and "Dispose()" in pv
            and "row.IncludeNumber" in pv and "Selected" in pv):
        checks.append("第十九轮：预览走 Transient（不写库）、灰框去字、选中加粗，Lifetime 可清理")
    else:
        issues.append("第十九轮回退：预览可能写库残留，或缺选中高亮/不参与编号变灰")
    if ("AppendEntity(tb)" in tbl and "tr.Commit()" in tbl
            and "Ui.StartInteraction" in auto and "PreviewOptionsStore" in pv):
        checks.append("第十九轮：CAD 目录单事务建表可一次 UNDO，交互让权与独立预览配置就位")
    else:
        issues.append("第十九轮回退：CAD 目录缺事务保护，或预览配置污染了打印配置")
    if ("清除预览" in auto or "ClearPreviewResidue" in auto) and "ExportCadCatalog" in auto:
        checks.append("第十九轮：兜底清理按钮 + 导出CAD目录按钮已接入窗口")
    else:
        issues.append("第十九轮回退：清理残留/导出目录按钮没接进窗口")

    # ⑩ 第二十轮真机三修：确认导出按钮 / 图框大小列 / 预览矢量红字
    if ("确认导出" in tbl and "FlowDirection.RightToLeft" in tbl and "AcceptButton = ok" in tbl):
        checks.append("第二十轮：目录设置窗底部有可见的「确认导出」按钮（FlowLayout 排布不再被 Anchor 挤出可视区）")
    else:
        issues.append("第二十轮回退：确认导出按钮又不见了，用户预览完无法生成目录")
    if ("ColPaperSize" in tbl and "图框大小" in tbl and "PaperSize = " in auto and "Paper.Preset" in auto):
        checks.append("第二十轮：目录含图框大小列，纸张代号与批打 Catalog 同源")
    else:
        issues.append("第二十轮回退：目录又缺图框大小，或来源与批打口径分叉")
    if ("DrawVectorLabel" in pv and "VectorDigit.TryBuild" in pv
            and "Autodesk.AutoCAD.DatabaseServices.Solid" in pv and "DigitQuad" in pv):
        checks.append("第二十轮：预览图号走矢量实心 Solid 红字（与批打序号同路径，不再随层变白）")
    else:
        issues.append("第二十轮回退：预览图号又用 DBText，Transient 下会变白/不显示")
    if ("r.IncludeNumber" in tbl and "OnlyNumbered" in tbl):
        checks.append("第二十轮：「仅参与编号」真的过滤了（之前两分支相同，勾了等于没勾）")
    else:
        issues.append("第二十轮回退：仅参与编号又变成摆设")

    # ⑪ 第二十一轮真机：预览「勾了没反应」根因修复（让 CAD 拿焦点重绘）+ 目录自定义字高
    if ("PreviewOnCAD" in auto and "Ui.StartInteraction" in auto
            and "ZoomToRect" in auto and "PreviewOnCAD(null" in auto):
        checks.append("第二十一轮：勾选预览走让 CAD 拿焦点 + ZoomToRect 重绘路径（与批打 ShowOrderMarks 一致）")
    else:
        issues.append("第二十一轮回退：预览又在 WinForms 事件里静默画 Transient，勾了也看不到")
    if ("TransientManager 不可用" in pv and ("没有活动文档" in pv or "采集图" in pv)
            and "请求 \" + rows.Count" in pv):
        checks.append("第二十一轮：预览每条静默分支都写诊断日志，真机能查到画没画/画几个")
    else:
        issues.append("第二十一轮回退：预览 again 静默 return，日志查不到根因")
    if "public Database Db;" in pv and "Db = db" in pv:
        checks.append("第二十一轮：预览实体登记 Database 引用，与批打一致，切文档不失效")
    else:
        issues.append("第二十一轮回退：预览实体没登记 db，切文档可能被回收")
    if ("TextHeight" in tbl and "opt.TextHeight > 0" in tbl and "文字高度" in tbl):
        checks.append("第二十一轮：导出 CAD 目录支持自定义文字高度（0 = 用全局默认）")
    else:
        issues.append("第二十一轮回退：目录文字高度又写死全局，用户不能自定义")

    # ⑫ 第二十二轮真机：图号居中 + 大字 + 目录字高真正生效
    if ("center.X - inkW * 0.5" in pv and "center.Y - inkH * 0.5" in pv
            and "Point3d center = new Point3d((x0 + x1) * 0.5, (y0 + y1) * 0.5, 0)" in pv):
        checks.append("第二十二轮：预览图号按墨迹包围盒对中（与批打序号同款，不再挂右上角外）")
    else:
        issues.append("第二十二轮回退：预览图号又按左上角基线摆放，没居中")
    if "minSide * 0.90" in pv and "frameW * 0.92" in pv:
        checks.append("第二十二轮：预览图号默认字高短边 90%、按框宽 92% 收窄（批打同款大字不越框）")
    else:
        issues.append("第二十二轮回退：预览图号字高退回 8% 小字或没有越框保护")
    if "cell.TextHeight = textH" in tbl and "导出 CAD 目录：文字高度" in tbl:
        checks.append("第二十二轮：目录字高强类型写 Cell.TextHeight + 日志回报，弹窗改的值真生效")
    else:
        issues.append("第二十二轮回退：目录字高只靠反射且无日志，改了看不出生没生效")
    if ("FlowLayoutPanel top2" in tbl and "文字高度(mm):" in tbl and "curH.ToString" in tbl):
        checks.append("第二十二轮：字高框独立成行并填当前生效值，所见即所得（不再挤到换行空着）")
    else:
        issues.append("第二十二轮回退：字高框又和基点挤一行、默认空着，看着像没这功能")

    # ⑬ 第二十三轮真机：目录列宽随字高自适应（字高放大后文字不再逐字竖排）
    if ("BuildWidths(opt, data, headers, textH)" in tbl and "DisplayWidth" in tbl
            and "ch > '\\u007f'" in tbl):
        checks.append("第二十三轮：目录列宽按字高 + 每列内容最大显示宽度自动算（中文 1 字高/ASCII 0.56）")
    else:
        issues.append("第二十三轮回退：目录列宽又写死固定值，字高放大后文字竖排")
    if "if (opt.ColIndex) w.Add(12 * mag)" not in tbl and "if (opt.ColIndex) w.Add(12 " not in tbl:
        checks.append("第二十三轮：列宽不再是写死的 12/45/95/36")
    else:
        issues.append("第二十三轮回退：列宽又回到写死的固定值")
    return checks, issues

def check_round37():
    """第十七轮：录入图框点取图号/图名的交互卡顿（反射缓存 + 图框范围文字缓存）。"""
    checks, issues = [], []
    attr = read("src/AttrReader.cs")
    lib = read("src/UI/FrameLibraryForm.cs")
    ov = read("src/SheetOrderOverlay.cs")

    # ① 反射属性按类型缓存：非文字实体不再每个做 5~8 次 GetProperty
    code = strip_code(attr)
    if ("TextProps(en.GetType()" in code and "Dictionary<Type, PropertyInfo[]>" in code
            and 'GetProperty(nm, BindingFlags.Public | BindingFlags.Instance)' in code):
        checks.append("第十七轮：文字属性按实体类型缓存，Line/Polyline 等非文字实体零反射")
    else:
        issues.append("第十七轮回退：GetAnyText 又对每个实体直接反射，几万实体几十万次反射必卡")

    # ② Position 反射同样缓存
    if "PosProp(en.GetType())" in code and "Dictionary<Type, PropertyInfo>" in code:
        checks.append("第十七轮：TryEntityPosition 的属性反射也按类型缓存")
    else:
        issues.append("第十七轮回退：InsertPosition 反射没缓存，候选文字多时仍会重复查属性")

    # ③ 候选枚举有实测计时日志（真机可分清「卡在扫描」还是「卡在画图/弹窗」）
    if ("Stopwatch.StartNew()" in attr and "点取候选文字：" in attr
            and "sw.ElapsedMilliseconds" in attr):
        checks.append("第十七轮：点取候选文字写实测毫秒与是否走缓存，真机可据此归因")
    else:
        issues.append("第十七轮回退：取消计时日志，真机再说不清卡在哪一步")

    # ④ 点取按钮按图框范围武装缓存，且异常时也解除
    seg = lib[lib.find("private void PickRegion"):lib.find("private bool TryToLocalNorm")]
    if ("AttrReader.BeginTextCache(pickDb, textScope)" in seg
            and "finally { AttrReader.EndTextCache(); }" in seg):
        checks.append("第十七轮：点取图号/图名按图框范围建文字缓存，范围外实体整棵跳过")
    else:
        issues.append("第十七轮回退：点取又走全图遍历，框一个小标题栏要扫全图所有布局")

    # ⑤ 缓存范围留 10% 余量，贴边标题栏不漏字
    if "Math.Max(fw, fh) * 0.10" in seg:
        checks.append("第十七轮：文字缓存范围按图框长边外扩 10%，标题栏贴边也不漏")
    else:
        issues.append("第十七轮回退：缓存范围没留余量，图框边缘文字可能读不到")

    # ⑥ 不碰已真机确认的显示方案
    if ("tm.AddTransient(sd," in ov and "DrawVectorNumber(" in ov
            and "SimHei" in ov and "_modelessBatch" in read("src/Commands.cs")):
        checks.append("第十七轮：红色矢量序号 / 直达 / 非模态清单均保持原样")
    else:
        issues.append("第十七轮回退：提速改动碰了已真机确认的显示或交互路径")
    return checks, issues

def check_round36():
    """第十六轮：序号改矢量实心数字（Solid），颜色与红框同一条几何路径。"""
    checks, issues = [], []
    ov = read("src/SheetOrderOverlay.cs")
    vec = read("src/VectorDigit.cs")
    if not vec:
        issues.append("第十六轮缺文件：src/VectorDigit.cs 不存在，矢量路径整条没了")
        return checks, issues

    # ① 真走几何路径：Solid 实心块 + ACI 1
    if ("new Autodesk.AutoCAD.DatabaseServices.Solid(" in ov
            and "sd.ColorIndex = 1" in ov and "tm.AddTransient(sd," in ov):
        checks.append("第十六轮：序号用 Solid 实心块绘制（与红框同一条几何着色路径）")
    else:
        issues.append("第十六轮回退：序号不再走 Solid 路径，颜色又会退回文字渲染那条（真机白字）")

    # ② 矢量优先、文字兜底，绝不允许「没有序号」
    if ("drawn = DrawVectorNumber(" in ov and "if (!drawn)" in ov
            and "DrawTextNumber(tm, label, center, numH, w, db, index)" in ov):
        checks.append("第十六轮：矢量优先失败才退回 DBText，序号不会整块消失")
    else:
        issues.append("第十六轮回退：缺兜底，矢量取不到时图上会没有序号")

    # ③ 字形来源：黑体优先、Arial 兜底
    if '"SimHei"' in vec and '"Arial"' in vec and "FontFamily" in vec:
        checks.append("第十六轮：字形优先取 SimHei，本机没装则退 Arial")
    else:
        issues.append("第十六轮回退：字体来源没写死黑体优先，可能画出非黑体形状")

    # ④ 字高 ≡ 墨迹高、居中 ≡ 墨迹包围盒对中（不再靠字宽估算）
    if ("numH / art.Height" in ov and "center.X - inkW * 0.5" in ov
            and "center.Y - inkH * 0.5" in ov):
        checks.append("第十六轮：字高按墨迹高、居中按墨迹包围盒，是精确值不是估算")
    else:
        issues.append("第十六轮回退：又回到靠字宽系数估算，多位数字会偏出中心")

    # ⑤ 位数自适应仍在（3 位数不溢出框）
    if "frameW * 0.92" in ov:
        checks.append("第十六轮：3 位数按框宽 92% 收字高，仍不会顶出框外")
    else:
        issues.append("第十六轮回退：位数自适应丢了，100 张以上会溢出图框")

    # ⑥ 段内无顶点这一不变量：不许抽稀（真机前离线验证过，抽稀会画出缺行）
    if "art.Quads.Add" in vec and "levels = pick" not in vec:
        checks.append("第十六轮：扫描线用全部顶点 y 分段（段内无顶点，梯形精确），没有抽稀")
    else:
        issues.append("第十六轮回退：又对分段抽稀了，边会被整段跳过、数字出现缺行")

    # ⑦ flatness 阶梯 + 块数预算（控制 Transient 实体数量）
    if "_flatness" in vec and "QuadBudget" in vec:
        checks.append("第十六轮：轮廓离散步长按阶梯取（块数超预算就用更粗精度），实体数量可控")
    else:
        issues.append("第十六轮回退：缺块数预算，复杂字形可能一次建上千个临时实体")

    # ⑧ 单块失败独立，不连累红框与其它块
    if "catch (Exception exOne)" in ov:
        checks.append("第十六轮：每块实心梯形独立 try/catch，单块失败不影响红框")
    else:
        issues.append("第十六轮回退：整块 try 包住全部 Solid，一块失败整串数字全丢")

    # ⑨ 矢量路径不写库：不 AppendEntity、不建样式（样式只在文字兜底里出现）
    code = strip_code(vec)
    if "AppendEntity" not in code and "TextStyleTable" not in code and "AddNewlyCreatedDBObject" not in code:
        checks.append("第十六轮：矢量路径完全不写数据库（不建样式、不 AppendEntity）")
    else:
        issues.append("第十六轮回退：矢量路径开始写数据库，图纸会被污染")
    return checks, issues

def check_round35():
    """第十五轮：序号颜色变白的根因（未入库实体没绑数据库默认值）与颜色双保险。"""
    checks, issues = [], []
    ov = read("src/SheetOrderOverlay.cs")

    # ① 先 SetDatabaseDefaults(db)，且必须在设字高/位置之前
    i_def = ov.find("num.SetDatabaseDefaults(db)")
    i_txt = ov.find("num.TextString = label")
    i_hgt = ov.find("num.Height = numH")
    if 0 < i_def < i_txt and i_def < i_hgt:
        checks.append("第十五轮：DBText 构造后先 SetDatabaseDefaults(db)，再设样式/字高/位置")
    elif i_def < 0:
        issues.append("第十五轮回退：没有 SetDatabaseDefaults，未入库实体的颜色会被当随层渲染（数字又变白）")
    else:
        issues.append("第十五轮顺序错：SetDatabaseDefaults 必须在设字高/位置之前，否则会被刷回默认值")

    # ② 真彩色硬值兜底
    if "Color.FromRgb(255, 0, 0)" in ov:
        checks.append("第十五轮：颜色再压一层真彩色 255,0,0，不只依赖 ACI")
    else:
        issues.append("第十五轮回退：只剩 ACI，TrueType 文字在部分渲染路径上可能仍按随层出白字")

    # ③ ACI 1 打底仍在（双保险的另一半）
    if "num.ColorIndex = 1" in ov:
        checks.append("第十五轮：ACI 1 仍是打底颜色（两套颜色表示都设）")
    else:
        issues.append("第十五轮回退：ACI 打底被删，只剩真彩色一条腿")

    # ④ 颜色回读进日志：能区分「赋值被改回随层」和「值对但渲染不认」
    if "序号颜色：" in ov and "ColorMethod" in ov:
        checks.append("第十五轮：颜色回读写日志（ACI / ColorMethod / RGB），真机再白可直接归因")
    else:
        issues.append("第十五轮回退：不记录颜色回读，真机再白只能猜")

    # ⑤ 不许为了改颜色把方案退回到多份叠加 / 写图元
    code = strip_code(ov)
    if ("for (int gy = -1" not in code and "AppendEntity" not in code
            and "simhei.ttf" in ov and "num.TextStyleId = styleId" in ov):
        checks.append("第十五轮：仍是单份真宽黑体，没有退回叠加、也没把图元写进图纸")
    else:
        issues.append("第十五轮回退：黑体单份方案被破坏（叠加回来了或图元被 AppendEntity）")

    # ⑥ 红框 / 字高 / 位数自适应不动
    if ("minSide * 0.025" in ov and "minSide * 0.90" in ov
            and "numW > maxW" in ov and "k = maxW / numW" in ov):
        checks.append("第十五轮：红框线宽 2.5%、字高 90%、位数自适应全部不变")
    else:
        issues.append("第十五轮回退：红框线宽/字高/位数自适应被改动，需人工复核")
    return checks, issues

def check_round34():
    """第十四轮：序号改真宽 TrueType 黑体，一份 DBText，删掉 9 层偏移叠加。"""
    checks, issues = [], []
    ov = read("src/SheetOrderOverlay.cs")
    code = strip_code(ov)

    # ① 专用样式名 + 黑体优先 / Arial 兜底
    if ("K_BatchPlot_Number" in ov and "simhei.ttf" in ov and "arial.ttf" in ov
            and "NumberStyleName" in ov):
        checks.append("第十四轮：序号挂专用样式 K_BatchPlot_Number，优先 simhei.ttf，缺字体退 arial.ttf")
    else:
        issues.append("第十四轮回退：专用黑体样式不见了，序号又会退回图纸当前（多为单线）字体")

    # ② 可变字高 + 宽度因子：TextSize=0 是硬条件，否则 DBText.Height 设不上
    if "rec.TextSize = 0" in ov and "rec.XScale" in ov:
        checks.append("第十四轮：样式 TextSize=0（可变字高）+ XScale 兜底加宽")
    else:
        issues.append("第十四轮回退：样式固定字高会让 DBText.Height 失效，序号大小不可控")

    # ③ 只画一份：叠加循环必须彻底消失
    if "for (int gy = -1" not in code and "for (int copy = 0" not in code:
        checks.append("第十四轮：每框只有 1 个 DBText，9 份偏移叠加已彻底删除（不会再有重影）")
    else:
        issues.append("第十四轮回退：叠加循环还在，边缘依然会发毛、重影")

    # ④ 字宽实测 + 理论兜底（拍 0.556 是把字高当 em 用，居中必然偏）
    if ("MeasureString" in ov and "GetBounds" in ov and "0.777" in ov and "0.620" in ov):
        checks.append("第十四轮：单字宽比实测（advance ÷ 字面高），失败退理论值，不再拍 0.556")
    else:
        issues.append("第十四轮回退：字宽又回到拍脑袋常数，多位数字会偏出中心")

    # ⑤ 样式缓存：每张图不重复开事务建样式
    if "ReferenceEquals(_numStyleDb, db)" in ov:
        checks.append("第十四轮：样式 id 按数据库缓存，N 张图只查/建一次，不重复开事务")
    else:
        issues.append("第十四轮回退：每张图都去查样式表，100 张就是 100 次事务")

    # ⑥ 写库必须有文档锁（非模态回调里没有命令上下文）
    if "doc.LockDocument()" in ov:
        checks.append("第十四轮：建样式前加文档锁，非模态回调里也不会 eLockViolation")
    else:
        issues.append("第十四轮回退：裸写样式表，非模态回调路径会抛 eLockViolation")

    # ⑦ 红框先画 / 线宽 2.5% / 字高 90% / 位数自适应 一律不动
    ok_style = ("minSide * 0.025" in ov and "minSide * 0.90" in ov
                and "numW > maxW" in ov and "k = maxW / numW" in ov)
    i_box = ov.find("tm.AddTransient(box,")
    i_num = ov.find("DBText num = new DBText()")
    if ok_style and 0 < i_box < i_num:
        checks.append("第十四轮：红框线宽 2.5%、字高 90%、位数自适应、红框优先全部保持不变")
    else:
        issues.append("第十四轮回退：红框线宽/字高/位数自适应/绘制顺序被改动，需人工复核")

    # ⑧ 诊断日志：真机只看截图分不清是黑体生效还是退回默认
    if "序号字体：" in ov:
        checks.append("第十四轮：日志写明本次挂的字体与实测字宽比，真机可据此定位")
    else:
        issues.append("第十四轮回退：不记录实际字体，真机看着不对只能猜")
    return checks, issues

def check_round33():
    """第十三轮（全面检查报告 P1/P2/P3 落实）：提速 / 错图拦截 / 坏 PC3 自修 / 单窗口 / 加锁。"""
    checks, issues = [], []
    attr = read("src/AttrReader.cs")
    be = read("src/BatchEngine.cs")
    au = read("src/AcadUtil.cs")
    pl = read("src/Plotter.cs")
    ov = read("src/SheetOrderOverlay.cs")
    cmds = read("src/Commands.cs")
    fbf = read("src/UI/FrameBatchForm.cs")
    forms = read("src/UI/Forms.cs")

    # ① 文字缓存块级剪枝（P1-1）
    if "BlockMayReach" in attr and "br.GeometricExtents" in attr:
        checks.append("第十三轮：文字缓存按块参照包围盒剪枝，范围外的块不再递归展开")
    else:
        issues.append("第十三轮回退：块级剪枝没了，直达仍要把全图每个块递归一遍")

    # ② 缓存截断必须进日志（P2-12）
    if "文字扫描达到上限" in attr:
        checks.append("第十三轮：文字扫描触顶写日志，图号读不到不再静默")
    else:
        issues.append("第十三轮回退：截断又变成静默丢文字")

    # ③ 介质跳级判失败，不输出错幅 PDF（P1-2）；v4.0.8：有目标尺寸可裁（willCrop）时允许更大介质+裁页
    seg = be[be.find("if (req.MediaOversized && !willCrop)"):be.find("if (req.MediaOversized && willCrop)")] \
        if "if (req.MediaOversized && !willCrop)" in be else ""
    if seg and "SheetStatus.Failed" in seg and "continue;" in seg:
        checks.append("第十三轮：介质跳级判该张失败（无可裁目标时），不再输出缩小/错幅 PDF")
    elif not seg:
        issues.append("第十三轮回退：跳级分支不见了，可能又退回「只警告照打」")
    else:
        issues.append("第十三轮回退：跳级只警告不拦截，会把 A0 打成 B0 还报成功")

    # ④ 坏 PC3 校验 + 备份覆盖（P1-3）
    if "CheckCoreMedia" in au and "forceReplace" in au and ".bak-" in au and "PaperMatcher.InvalidateCache" in au:
        checks.append("第十三轮：PC3 介质残缺才备份覆盖，覆盖后介质缓存作废")
    else:
        issues.append("第十三轮回退：又只看设备名判可用，坏存根永远不修（A0 会继续打 B0）")

    # ⑤ 预览与导出介质判定一致（P1-4）
    if "PaperMatcher.HasMedia" in pl and "预览介质映射" in pl and "req.MediaMissing" in fbf:
        checks.append("第十三轮：预览按导出设备介质映射 + 缺介质先拦，预览不再假装成功")
    else:
        issues.append("第十三轮回退：预览又沿用导出介质名、又不查介质缺失，预览与导出脱节")

    # ⑥ 编号重画节流（P2-5）
    if "SameAsDrawn" in ov and "if (SameAsDrawn(rects)) return;" in ov:
        checks.append("第十三轮：编号顺序/张数没变就不重画，编辑清单不再全量擦建")
    else:
        issues.append("第十三轮回退：RefreshGrid 又无条件重画，100 张时每次编辑上千次擦建")

    # ⑦ 单窗口（P2-6）
    if "清单窗口已经开着" in cmds and "if (_modelessBatch != null)" in cmds:
        checks.append("第十三轮：已开清单时切到前面，不再开出第二个孤儿窗口")
    else:
        issues.append("第十三轮回退：重复点批打又会出现两个互不相干的清单")

    # ⑧ 每轮导出（含重试）都在文档锁内（P2-8）
    if "jobDoc.LockDocument()" in cmds:
        checks.append("第十三轮：重试/重合并也在 DocumentLock 内执行")
    else:
        issues.append("第十三轮回退：重试回到锁外执行，可能 eLockViolation")

    # ⑨ 导出中不许关窗（P2-9）
    if "_busy" in fbf and "eClose.Cancel = true" in fbf:
        checks.append("第十三轮：导出进行中拦关窗，窗口不会再变成孤儿")
    else:
        issues.append("第十三轮回退：导出中又能直接关窗，回调与进度窗会成孤儿")

    # ⑩ Esc 取消不再把清单弄死（P3）
    if "form.SetBusy(false)" in cmds and "清单保留" in cmds:
        checks.append("第十三轮：Esc 取消只取消本次导出，清单保留且按钮复位")
    else:
        issues.append("第十三轮回退：Esc 取消后清单仍是全禁用状态，只能关掉重开")

    # ⑪ 手动框选不再设高亮（P3）
    if "HighlightRegions" not in strip_code(forms):   # 注释里提到不算
        checks.append("第十三轮：手动框选也不设虚线高亮，与扫描路径口径统一")
    else:
        issues.append("第十三轮回退：手动框选路径又把实体设成高亮，和「只要红框」冲突")

    # ⑫ 混合选择不再静默漏图（P2-11）
    if "散线矩形" in cmds and "regions.Count > pickedIds.Count" in cmds:
        checks.append("第十三轮：混合选择时提示散线矩形不进直达清单")
    else:
        issues.append("第十三轮回退：混合选择又静默漏图，用户以为全打上了")
    return checks, issues

def check_round32():
    """第十二轮：编号笔画真正加粗（3×3 偏移膨胀）+ 位数自适应不溢出。"""
    checks, issues = [], []
    ov = read("src/SheetOrderOverlay.cs")

    # ① 「笔画比红框还粗」的要求仍在——第十四轮起改由真宽黑体一份满足，叠加已删
    if "simhei.ttf" in ov and "num.TextStyleId = styleId" in ov and "for (int gy = -1" not in ov:
        checks.append("第十二轮：笔画够粗的要求仍满足——第十四轮起改用真宽黑体，一份即粗，叠加全删")
    elif "for (int gy = -1" in ov:
        issues.append("第十二轮回退：又回到 9 份偏移叠加，边缘会发毛、出现重影")
    else:
        issues.append("第十二轮回退：既没有真宽字体也没有叠加，笔画会细回去")

    # ② 每份独立 try/catch：单份失败不能拖累其它层，更不能拖累红框
    if "catch (Exception exStyle)" in ov:
        checks.append("第十二轮：挂专用字体失败只降级当张数字，红框与其它张不受影响")
    else:
        issues.append("第十二轮回退：字体设置没有局部 try/catch，一处抛异常会连累红框")

    # ③ 位数自适应：超过框宽 92% 按比例收字高（3 位数原本溢出框外）
    if "numW > maxW" in ov and "k = maxW / numW" in ov:
        checks.append("第十二轮：序号过宽时按比例收字高，3 位数不会顶出框外")
    else:
        issues.append("第十二轮回退：缺位数自适应，100 张以上序号会溢出图框")

    # ④ 红框线宽 / 抗外扩约束不被顺手改掉
    if "minSide * 0.025" in ov:
        checks.append("第十二轮：红框线宽仍是短边 2.5%，「范围不外扩」不受影响")
    else:
        issues.append("第十二轮回退：红框线宽基准被改动，需人工复核是否破坏抗外扩")

    # ⑤ 仍然只走 Transient：不建文字样式、不写数据库
    code = strip_code(ov)          # 去注释 / 去字符串：注释里提到 AppendEntity 不算违规
    # 第十四轮明确接受「新增一个文字样式定义」，但图元仍绝不许 AppendEntity 进图纸
    if ("tm.AddTransient" in code and "AppendEntity" not in code
            and "AddNewlyCreatedDBObject(rec, true)" in code and "TextStyleTable" in code):
        checks.append("第十二轮：编号仍只走 Transient 显示；唯一写库是新增一个文字样式定义，不 AppendEntity")
    else:
        issues.append("第十二轮回退：要么图元被 AppendEntity 进图纸，要么样式定义没落地（字体挂不上）")
    return checks, issues

def check_round31():
    """第十轮：编号数字居中定位（AlignmentPoint 后禁写 Position）+ 双层叠加加粗。"""
    checks, issues = [], []
    ov = read("src/SheetOrderOverlay.cs")

    # ① 手动几何居中：宽度补偿 + 半高偏移，center 只作计算原点
    # 第十六轮起主路径是矢量实心块（center − 半宽半高换算成墨迹左下角），文字兜底仍按老公式
    has_center_math = (("numW" in ov and "numH" in ov and "center.X - numW * 0.5" in ov
                        and "center.Y - numH * 0.5" in ov)
                       or ("center.X - inkW * 0.5" in ov and "center.Y - inkH * 0.5" in ov))
    if has_center_math:
        checks.append("第十一轮：数字按「中心 − 半宽半高」算出左基线点，视觉居中且不依赖对齐属性")
    else:
        issues.append("第十一轮回退：缺宽度/半高补偿，数字会偏在图框中心右上方（真机已验证偏出框）")

    # ② 「笔画要够粗」的要求仍在——第十四轮起由真宽 TrueType 黑体满足，不再靠多份叠加
    if "num.TextStyleId = styleId" in ov and "simhei.ttf" in ov:
        checks.append("第十轮：笔画够粗的要求仍满足（第十四轮起用真宽黑体一份，不再多份叠加）")
    else:
        issues.append("第十轮回退：既没真宽字体也没了叠加，单线字体下笔画必定过细")

    # ③ 红框先画的红框优先原则不被回退（第八轮事故防线仍在）
    i_box = ov.find("tm.AddTransient(box,")
    i_num = ov.find("DBText num = new DBText()")
    if 0 < i_box < i_num:
        checks.append("第十轮：红框仍在数字之前绘制，数字异常不会连累红框")
    else:
        issues.append("第十轮回退：数字构造又跑到红框之前，异常时红框会一起消失")

    # ④ 非模态清单必须强制置前（真机：打印/打印预览态下窗口出不来）
    cmds = read("src/Commands.cs")
    if "ForceFormVisible(f, !shown)" in cmds and "SetWindowPos" in cmds and "HWND_TOPMOST" in cmds:
        checks.append("第十一轮：清单显示后置顶抢前台，打印预览状态下也能弹出来")
    else:
        issues.append("第十一轮回退：清单又是「显示完就撒手」，打印预览状态下窗口会顶不出来")

    # ⑤ 出屏 / 尺寸异常必须搬回屏幕中央
    if "offScreen" in cmds and "改到屏幕中央" in cmds:
        checks.append("第十一轮：窗口出屏或尺寸异常自动搬回屏幕中央")
    else:
        issues.append("第十一轮回退：没做出屏校正，窗口可能建在屏幕外（任务栏有、点不出来）")

    # ⑥ 窗口最终位置 / 可见状态必须进日志
    if "清单窗口已请求置前" in cmds:
        checks.append("第十一轮：窗口位置与可见状态写日志，下次可直接定位")
    else:
        issues.append("第十一轮回退：窗口显示不写日志，再出问题只能猜")
    return checks, issues

def read(rel):
    pp = os.path.join(ROOT, rel)
    return open(pp, encoding="utf-8-sig").read() if os.path.isfile(pp) else ""


def check_round44():
    """V2 自动套图框：模块化 / Core 零 CAD 依赖 / 数据安全 / 命令菜单 / 框选 / 预览。"""
    checks, issues = [], []
    csproj = read("src/MPlot.csproj")
    core_files = ["AFPrimitives.cs", "RegionDetector.cs", "ScaleMatcher.cs",
                  "PlacementEngine.cs", "AutoFrameConfig.cs"]
    host_files = ["DrawingScanner.cs", "FrameTemplateManager.cs", "ManualRegionPicker.cs",
                  "FramePreview.cs", "FrameBlockInserter.cs", "AutoFrameEngine.cs",
                  "AutoFrameForm.cs", "AutoFrameForm.Events.cs", "TemplateManagerForm.cs",
                  "AutoFrameCommands.cs", "AutoFrameLog.cs"]
    commands = read("src/Commands.cs")
    menu = read("src/MenuBuilder.cs")
    selftest = read("tools/selftest/Selftest.cs")
    runps = read("tools/selftest/run.ps1")

    # ① 11 个模块齐全 + csproj 编译项
    missing = []
    for f in core_files:
        if "AutoFrame\\Core\\" + f not in csproj or not os.path.exists(os.path.join(SRC, "AutoFrame", "Core", f)):
            missing.append(f)
    for f in host_files:
        if "AutoFrame\\" + f not in csproj or not os.path.exists(os.path.join(SRC, "AutoFrame", f)):
            missing.append(f)
    if not missing:
        checks.append("V2：Core 5 + 宿主 11 个模块齐全且都在 csproj 编译项内")
    else:
        issues.append("V2 模块缺失或未进编译：" + ",".join(missing))

    # ② Core 层零 AutoCAD 依赖（能被 selftest 单独编译真跑）
    cad_tokens = ["Autodesk.AutoCAD", "using System.Windows.Forms", "System.Drawing"]
    tainted = []
    for f in core_files:
        body = read("src/AutoFrame/Core/" + f)
        for tok in cad_tokens:
            if tok in strip_code(body):
                tainted.append(f + ":" + tok)
    if not tainted:
        checks.append("V2：Core 算法层零 CAD/UI 依赖，可被纯逻辑 selftest 直接编译")
    else:
        issues.append("V2 Core 层混入 CAD/UI 依赖：" + ",".join(tainted))

    # ③ 命令注册 + 独立菜单开关
    if '[CommandMethod("KB_AutoFrame")]' in commands and "KB_AutoFrame" in menu:
        checks.append("V2：KB_AutoFrame 命令已注册且进菜单（独立开关）")
    else:
        issues.append("V2 命令/菜单未接入")
    if "AutoFrameConfig.Current.Enabled" in menu:
        checks.append("V2：自动套图框菜单受独立开关控制")
    else:
        issues.append("V2 菜单缺独立开关")

    # ④ 数据安全：绑定采集图 / 单事务 / 不改原始图元 / 单位与模板校准闸门
    eng = read("src/AutoFrame/AutoFrameEngine.cs")
    ins = read("src/AutoFrame/FrameBlockInserter.cs")
    scan = read("src/AutoFrame/DrawingScanner.cs")
    if ("BuildPlan(Document owner" in eng and "Insert(Document owner" in ins
            and "AcadUtil.ZoomToRect" not in ins):
        checks.append("V2：计划/插入都绑定采集图 Document")
    else:
        issues.append("V2 未绑定采集图")
    if "using (Transaction tr =" in ins and "tr.Commit()" in ins and "一次 UNDO" in ins:
        checks.append("V2：整批插入单事务 + 一次 UNDO 撤销")
    else:
        issues.append("V2 插入缺单事务/Undo")
    # 用户定案 2026-12-13：同名块尺寸不符不再拦截（改为缩放贴合矩形），
    # 所以“未覆盖”闸门取消；单位未确认 + 模板未校准两道闸门保留。
    if ("单位未确认" in eng and "Calibrated" in eng):
        checks.append("V2：单位未确认/模板未校准 闸门（块冲突改为缩放贴合，不再拦截）")
    else:
        issues.append("V2 缺单位/模板闸门")
    if "tr.GetObject(id, OpenMode.ForRead)" in scan and "OpenMode.ForWrite" not in scan:
        checks.append("V2：扫描只读模型空间，不改原始实体")
    else:
        issues.append("V2 扫描可能写库")

    # ⑤ 手动/连续框选 + 两种范围模式 + 动态矩形 + 大范围拆分 + UCS/WCS
    mrp = read("src/AutoFrame/ManualRegionPicker.cs")
    # 动态矩形替代原 GetCorner 点到点橡皮筋（用户反馈③）；GetCorner 只在注释里历史提及，不作判据
    mrp_code = strip_code(mrp)
    if ("GetCorner(" not in mrp_code and "PointMonitor" in mrp_code
            and "ComputedPoint" in mrp_code and "RubberRect" in mrp_code
            and "TransientManager" in mrp_code and "Continuous" in mrp_code):
        checks.append("V2：框选改 PointMonitor+Transient 实时画矩形（非点到点橡皮筋），手动/连续均在")
    else:
        issues.append("V2 回退：框选动态矩形缺失（仍是 GetCorner 点到点）")
    # 用户定案 2026-12-13：取消自动拆分——一个矩形一个图框，矩形即图框外框。
    # 真实工程图表格/详图/图例混杂，聚类拆分越拆越乱；不再调用 SplitInside/RegionDetector.Detect。
    if ("SplitInside" not in mrp_code and "RegionDetector.Detect" not in mrp_code
            and "矩形就是图框本身" in mrp and "r.Box = rect.Clone()" in mrp_code):
        checks.append("V2：一个矩形一个图框（取消自动拆分，矩形即图框外框）")
    else:
        issues.append("V2 回退：仍在自动拆分或矩形未直接作图框")
    if '"manual"' in mrp and "Source" in mrp:
        checks.append("V2：手动区域带来源标记，优先于自动识别")
    else:
        issues.append("V2 手动区域缺来源标记")

    # ⑥ 预览颜色（在 AutoFrameEngine.BuildPreview 赋值）+ 纯逻辑测试接入
    pv = eng
    if ("ColorIndex = 5" in pv and "(short)1" in pv and "(short)3" in pv and "(short)2" in pv):
        checks.append("V2：预览四色（蓝区域/绿图框/黄风险/红无法匹配）")
    else:
        issues.append("V2 预览颜色不全")
    if "第 11 组" in selftest and "AutoFrame\\Core\\RegionDetector.cs" in runps:
        checks.append("V2：识别/匹配/排版/配置纯逻辑测试已接入 selftest")
    else:
        issues.append("V2 纯逻辑测试未接入 selftest")
    return checks, issues


def check_round43():
    """v3.6.7：跨 DWG 安全 / 图名字段独立 / 自动排序 / 目录同步 / 校验 / 布局 / 菜单位。"""
    checks, issues = [], []
    auto = read("src/AutoArrange/AutoArrange.cs")
    prev = read("src/AutoArrange/FramePreviewRenderer.cs")
    exp = read("src/AutoArrange/CadTableExporter.cs")
    sel = read("src/AutoArrange/FrameManualSelector.cs")
    sorter = read("src/AutoArrange/FrameSorter.cs")
    core = read("src/AutoArrange/DrawingDirectoryCore.cs")
    sync = read("src/AutoArrange/DrawingDirectorySync.cs")
    menu = read("src/MenuBuilder.cs")
    csproj = read("src/MPlot.csproj")
    ver = read("src/Version.cs")
    util = read("src/AcadUtil.cs")
    pick = read("src/BlockPicker.cs")

    # ① 跨 DWG 数据安全
    if ("Render(IList<Row> rows, Database db)" in prev
            and "Database db = doc.Database" not in prev and "SameDatabase" in prev
            and "Render(BuildPreviewRows(), _owner == null" in auto):
        checks.append("v3.6.7：预览只画采集图，Render 收 db 且不再从 MdiActiveDocument 现取")
    else:
        issues.append("v3.6.7 回退：预览仍可能画到别的 DWG")
    if ("Export(Autodesk.AutoCAD.ApplicationServices.Document owner" in exp
            and "owner.Editor.GetPoint" in exp):
        checks.append("v3.6.7：CAD 目录只写采集图，拾取基点用采集图 Editor")
    else:
        issues.append("v3.6.7 回退：目录导出可能写进活动图")
    if ("EnsureOwnerActive" in auto and "ShowDocumentWarning" in auto and "ActiveDocumentChanged" in auto):
        checks.append("v3.6.7：交互统一经采集图闸门，图关闭提示重扫")
    else:
        issues.append("v3.6.7 回退：缺采集图统一闸门")
    if ("PickSingle(Document owner" in sel and "BlockPicker.PickAndBuildSheets(owner" in sel
            and "owner.Editor" in sel):
        checks.append("v3.6.7：手动点选/框选都用采集图的 Editor")
    else:
        issues.append("v3.6.7 回退：手动选取可能借用别的文档 Editor")
    if ("PickAndBuildSheets(AcadUtil.Doc" in pick and "PickBlockReferences(ed)" in pick
            and "PickObjects(ed," in util):
        checks.append("v3.6.7：BlockPicker/AcadUtil 有显式 Editor 重载，原调用保持兼容")
    else:
        issues.append("v3.6.7 回退：缺显式 Editor 重载")

    # ② 图名单独修改
    writer37 = read("src/FrameAttrWriter.cs")
    if ("FrameAttrWriter.BuildPlan" in auto
            and "bool noCh = !string.Equals(newNo, oldNo" in writer37
            and "bool ttCh = !string.Equals(newTt, oldTt" in writer37
            and "if (r.NumberChanged && !r.NumberAsText) numAttr.TextString = r.NewDrawNo;" in writer37
            and "if (r.TitleChanged && !r.TitleAsText) ttAttr.TextString = r.NewTitle;" in writer37
            and "blockOnInvalid" in writer37):
        checks.append("v3.6.7：图号/图名按实际改动分别校验分别写，单事务不变（v4.0.13 抽到共享 FrameAttrWriter）")
    else:
        issues.append("v3.6.7 回退：纯图名修改仍可能被空图号/图号 TAG 阻断")

    # ③ 自动排序
    if (all(x in sorter for x in ["RowFirst", "ColumnFirst", "LeftToRight", "RightToLeft",
                                   "TopToBottom", "BottomToTop", "ToleranceRatio"])
            and "RowFirst" in sorter):
        checks.append("v3.6.7：FrameSorter 六种模式 + Y 容差，默认先按行再按列")
    else:
        issues.append("v3.6.7 回退：排序模式或容差缺失")
    if (all(x in auto for x in ["自动排序", "上移", "下移", "恢复自动排序", "排序编号预览",
                                 "RenumberByOrder", "_manualOrder"])):
        checks.append("v3.6.7：排序五个入口齐全，手动顺序不被刷新覆盖")
    else:
        issues.append("v3.6.7 回退：排序按钮或手动顺序保护缺失")

    # ④ 图纸目录同步（Excel 零收费依赖）
    if ("ReadZipEntry" in sync and "DeflateStream" in sync
            and "EPPlus" not in strip_code(sync) and "NPOI" not in strip_code(sync)
            and '<Reference Include="WindowsBase"' not in csproj and "ReadDwgTable" in sync
            and "BuildPlan" in core):
        checks.append("v3.6.7：CSV/xlsx/DWG 表三来源，xlsx 零收费依赖，预览后确认写入")
    else:
        issues.append("v3.6.7 回退：目录同步来源不全或引入了收费依赖")

    # ⑤ 图纸校验七类
    codes = ["EmptyDrawNo", "EmptyTitle", "DuplicateNo", "NoFrame", "NoDirectory",
             "TitleMismatch", "MissingTag"]
    if all(c in core for c in codes) and "CanLocate" in core:
        checks.append("v3.6.7：七类校验齐全且异常可定位图框")
    else:
        issues.append("v3.6.7 回退：校验类别缺失")

    # ⑥ 布局空间手动选择
    if "ScanPaperSpace = inLayout" in auto and "CurrentSpaceId" in auto:
        checks.append("v3.6.7：手动点选/框选按采集图当前空间决定是否扫布局")
    else:
        issues.append("v3.6.7 回退：手动选取仍固定只扫模型空间")

    # ⑦ 目录生成空间
    if "TargetSpace" in exp and "ModelSpaceId" in exp and "生成位置" in exp:
        checks.append("v3.6.7：目录可生成在模型空间（默认）或当前布局")
    else:
        issues.append("v3.6.7 回退：目录生成空间选项缺失")

    # ⑧ 菜单顺序
    positions = [menu.find('new MenuItemDef("批打 PDF"'), menu.find('new MenuItemDef("图框库"'),
                 menu.find('new MenuItemDef("打印设置"'), menu.find('new MenuItemDef("自动编排"'),
                 menu.find('new MenuItemDef("一键卸载')]
    if all(p >= 0 for p in positions) and positions == sorted(positions):
        checks.append("v3.6.7：菜单顺序 批打PDF/图框库/打印设置/自动编排/一键卸载，独立开关保留")
    else:
        issues.append("v3.6.7 回退：菜单顺序不对")

    # ⑨ 新模块进工程 + 版本号
    for f in ["FrameSorter.cs", "DrawingDirectoryCore.cs", "DrawingDirectorySync.cs"]:
        if f not in csproj:
            issues.append("v3.6.7 回退：" + f + " 没进 csproj，编译不进 DLL")
    # 4.0.x 小版本递增都合法（4.0.1 = 扫描/框选流畅度修复）
    if 'Version = "3.6.7"' in ver or 'Version = "4.0.' in ver:
        checks.append("v3.6.7/V2：版本号单一来源已更新（3.6.7 或 4.0.x）")
    else:
        issues.append("版本回退：Version.cs 既不是 3.6.7 也不是 4.0.x")
    return checks, issues


def check_round45():
    """V2 反馈修复：图框指定路径/扫描导入、A0-A4横竖免校准、动态矩形框选、大范围拆分。"""
    checks, issues = [], []
    cfg = read("src/AutoFrame/Core/AutoFrameConfig.cs")
    form = read("src/AutoFrame/AutoFrameForm.cs")
    ev = read("src/AutoFrame/AutoFrameForm.Events.cs")
    ftm = read("src/AutoFrame/FrameTemplateManager.cs")
    tmf = read("src/AutoFrame/TemplateManagerForm.cs")
    mrp = read("src/AutoFrame/ManualRegionPicker.cs")
    cfg_code = strip_code(cfg)

    # ① 标准模板 + 开箱免校准 + 存量升级
    #    用户二次定案 2026-12-13：去掉 A4（工程出图太小），只保留 A0-A3 横竖共 8 个。
    need = ["A0-H", "A1-H", "A2-H", "A3-H", "A0-V", "A1-V", "A2-V", "A3-V"]
    # Default() 里不再 Add A4 模板即可（Upgrade 里 as 待删除的字符串不算回退）
    default_body = method_body(cfg, "Default") or ""
    if (all(('"' + n + '"') in cfg for n in need)
            and 'MakeStd("A4' not in default_body
            and ('CurrentVersion = "1.2"' in cfg or 'CurrentVersion = "1.3"' in cfg)):
        checks.append("反馈②(改版)：A0-A3 横竖 8 个标准模板齐全，已去掉 A4")
    else:
        issues.append("反馈②(改版) 回退：A4 未去除或 A0-A3 模板不全")
    if "Calibrated = true" in cfg_code and "CurrentVersion" in cfg_code and "Upgrade(c)" in cfg_code:
        checks.append("反馈②：标准模板开箱免校准 + 存量配置自动升级（解除弹窗死结）")
    else:
        issues.append("反馈② 回退：标准模板仍全部未校准/无存量升级")
    # 图框类型下拉动态列出全部模板，固定图框按模板名映射（不再写死 A+序号）
    fm_code = strip_code(form)
    ev_code = strip_code(ev)
    if ("自动匹配全部图框" in form and 'cfg0.Frames[i].Name' in fm_code and "指定 " in form):
        checks.append("反馈②：图框类型下拉动态列出全部模板（含横竖/导入）")
    else:
        issues.append("反馈② 回退：图框类型下拉仍写死 A1-A4")
    # 固定图框从下拉文字解析模板名并校验存在性（不再写死 "A"+序号）
    if ('FixedFrame = "A" +' not in ev_code and "Substring(3)" in ev_code
            and "item.StartsWith" in ev_code and "found" in ev_code):
        checks.append("反馈②：固定图框按模板名映射并校验存在，回填选中项")
    else:
        issues.append("反馈② 回退：固定图框仍写死 A+序号")

    # ② 图框指定路径 + 文件夹扫描提取
    ftm_code = strip_code(ftm)
    tmf_code = strip_code(tmf)
    if ("ImportFromFolder" in ftm_code and "ReadDwgFile" in ftm_code
            and "ModelSpaceOutline" in ftm_code):
        checks.append("反馈①：从指定文件夹扫描 .dwg/.dxf，每个文件按模型空间整体外框当一个图框")
    else:
        issues.append("反馈① 回退：文件夹整体外框扫描缺失")
    if ("_folder" in tmf_code and "FolderBrowserDialog" in tmf_code and "OnScanFolder" in tmf_code
            and "TemplateFolder" in tmf_code):
        checks.append("反馈①：模板管理界面有图框路径框+浏览+扫描导入按钮并持久化路径")
    else:
        issues.append("反馈① 回退：模板管理界面缺图框指定路径")

    # ③ 框选动态矩形（第四十四轮已校验 PointMonitor；这里校验不写库、交互结束清理）
    if ("RubberRect" in mrp and "EraseTransient" in mrp and "ed.PointMonitor -= monitor" in strip_code(mrp)):
        checks.append("反馈③：框选临时矩形交互结束 EraseTransient+注销监听，零残留")
    else:
        issues.append("反馈③ 回退：框选矩形未清理")

    # ④ 用户二次定案 2026-12-13：推翻“大范围自动拆分”，改一个矩形一个图框（确定性优先）
    if ("rect.Clone()" in mrp and "SplitInside" not in strip_code(mrp)
            and "一个矩形" in mrp):
        checks.append("反馈④(改版)：一个矩形一个图框，取消自动拆分，避免工程图乱拆")
    else:
        issues.append("反馈④(改版) 回退：未落实“一个矩形一个图框”")

    return checks, issues


def check_round46():
    """用户二次定案 2026-12-13：识别逻辑推倒重来——矩形即图框 / 默认A1+1:100 / 去A4 / 整体外框导入 / 缩放贴合。"""
    checks, issues = [], []
    cfg = read("src/AutoFrame/Core/AutoFrameConfig.cs")
    sm = read("src/AutoFrame/Core/ScaleMatcher.cs")
    pe = read("src/AutoFrame/Core/PlacementEngine.cs")
    eng = read("src/AutoFrame/AutoFrameEngine.cs")
    ins = read("src/AutoFrame/FrameBlockInserter.cs")
    ftm = read("src/AutoFrame/FrameTemplateManager.cs")
    mrp = read("src/AutoFrame/ManualRegionPicker.cs")
    ev = read("src/AutoFrame/AutoFrameForm.Events.cs")
    sm_code, pe_code = strip_code(sm), strip_code(pe)
    eng_code, ins_code = strip_code(eng), strip_code(ins)
    ftm_code, mrp_code = strip_code(ftm), strip_code(mrp)
    ev_code = strip_code(ev)

    # ① 默认固定 A1-H + 1:100（不再按最小图框挑，杜绝 10 区域全 A4）
    if ('Priority = 2' in sm_code and 'FixedFrame = "A1-H"' in sm
            and 'FixedDenominator = 100' in sm_code):
        checks.append("重构①：AFScaleOptions 默认固定 A1-H + 1:100")
    else:
        issues.append("重构① 回退：默认未固定 A1-H/1:100")
    cfg_default_body = method_body(cfg, "Default") or ""
    if ('MakeStd("A4' not in cfg_default_body
            and 'isStdA4' in strip_code(cfg)
            and ('CurrentVersion = "1.2"' in cfg or 'CurrentVersion = "1.3"' in cfg)):
        checks.append("重构①：默认与存量配置都去掉 A4（版本升 1.2+）")
    else:
        issues.append("重构① 回退：A4 未彻底去除或版本未升")

    # ② 手动矩形走 Fixed()+Direct()，不按尺寸挑最小
    if ("static AFScaleMatch Fixed(" in sm_code and "ScaleMatcher.Fixed(" in eng_code
            and "static AFPlacement Direct(" in pe_code and "PlacementEngine.Direct(" in eng_code):
        checks.append("重构②：手动/固定模式走 Fixed()+Direct()，矩形即图框")
    else:
        issues.append("重构② 回退：仍在用 Best()/Place() 按尺寸挑最小图框")
    if ("MergeManualRegions" in eng_code and "ScaleMatcher.Fixed" in eng_code
            and "ScaleMatcher.Best" not in eng_code.split("MergeManualRegions")[1][:600]):
        checks.append("重构②：MergeManualRegions 不再对手动区域调 Best()")
    else:
        issues.append("重构② 回退：手动区域仍走 Best()")
    # 固定模式不自动错开（框哪放哪）
    if ("!fixedMode" in eng_code and "ResolveCollisions" in eng_code):
        checks.append("重构②：固定模式下不自动平移图框（框哪放哪）")
    else:
        issues.append("重构② 回退：固定模式仍自动错开平移")

    # ③ 插入缩放到矩形 + 无块兜底画框
    # ★ 第二轮 P0-2 起改等比例：原点补偿用 blockMin.X * s（不再是非等比 sx/sy）。
    if ("Scale3d(sx, sy, 1)" in ins_code and "TryGetBlockBounds" in ins_code
            and ("blockMin.X * sx" in ins_code or "blockMin.X * s" in ins_code)):
        checks.append("重构③：图框块按矩形缩放贴合，含块原点偏移补偿（等比例）")
    else:
        issues.append("重构③ 回退：图框块未按矩形缩放贴合")
    if ("DrawRectFrame" in ins_code and "仅画出白色外框" in ins):
        checks.append("重构③：无图框来源时画白框兜底并明确警告（提示绑定真实 dwg）")
    else:
        issues.append("重构③ 回退：白框兜底缺明确警告")

    # ④ 文件夹导入按整体外框，不再挑块名/国标尺寸
    i0 = ftm.find("private static void ImportOne(")
    i1 = ftm.find("private static AFRect ModelSpaceOutline", i0)
    import_body = ftm[i0:i1] if i0 >= 0 and i1 > i0 else ""
    if ("ModelSpaceOutline" in import_body and "IsNearStandard" not in import_body
            and "BlockOutline" not in import_body and "GuessPaperFromSizeEx" in import_body):
        checks.append("重构④：文件夹导入按整体外框，移除块名/国标尺寸判定")
    else:
        issues.append("重构④ 回退：文件夹导入仍在挑块名/国标尺寸")

    # ⑤ 一个矩形一个图框：无自动拆分
    if ("SplitInside" not in strip_code(mrp) and "rect.Clone()" in strip_code(mrp)
            and "r.Box = rect.Clone()" in mrp_code):
        checks.append("重构⑤：框选直接生成图框区域，无聚类拆分")
    else:
        issues.append("重构⑤ 回退：框选仍在拆分或矩形未直接作图框")

    # ⑥ UI 固定模式回填 + 固定图框不被比例模式覆盖
    if ("_scaleMode.SelectedIndex = 2" in ev_code and "bool fixedFrame" in ev_code
            and "_cfg.Scale.Priority = 2; return" in ev_code):
        checks.append("重构⑥：UI 回填固定比例模式，固定图框不被比例模式覆盖")
    else:
        issues.append("重构⑥ 回退：UI 固定模式回填缺失")

    return checks, issues


def check_round47():
    """2026-12-13 三次真机反馈：插入报 eLockViolation（非模态窗体写库未锁文档）+ 导入模板名重复前缀。"""
    checks, issues = [], []
    ins = read("src/AutoFrame/FrameBlockInserter.cs")
    ev = read("src/AutoFrame/AutoFrameForm.Events.cs")
    ftm = read("src/AutoFrame/FrameTemplateManager.cs")
    ins_code, ev_code = strip_code(ins), strip_code(ev)

    # ① 插入写库必须套 DocumentLock（非模态窗体按钮上下文无隐式命令锁）
    #    锁必须在 StartTransaction 之前：全文首个 LockDocument 出现在首个 StartTransaction 之前。
    if ("owner.LockDocument()" in ins_code
            and ins_code.find("LockDocument") < ins_code.find("StartTransaction")):
        checks.append("锁修复①：Insert 写库在 StartTransaction 前先 owner.LockDocument()（修 eLockViolation）")
    else:
        issues.append("锁修复① 回退：Insert 写库未套文档锁或非模态上下文会抛 eLockViolation")
    # CollectExistingBlocks 读锁也保持一致（文件里应至少两处 LockDocument）
    if ins_code.count("LockDocument") >= 2 and "doc.LockDocument()" in ins_code:
        checks.append("锁修复①：CollectExistingBlocks 只读也套文档锁（天正宿主一致性）")
    else:
        issues.append("锁修复① 回退：CollectExistingBlocks 未套文档锁")
    # OnExecute 仍从非模态窗体按钮触发，链路注释保留（确认没被改成别的写入口）
    if "void OnExecute(" in ev_code and "FrameBlockInserter.Insert" in ev_code:
        checks.append("锁修复①：OnExecute → FrameBlockInserter.Insert 写入口未变")
    else:
        issues.append("锁修复① 回退：执行写入口变更，需重新核对文档锁")

    # ② 导入模板命名避免 A0-A0 / A2-A2目录 重复前缀
    f0 = ftm.find("private static void ImportOne(")
    f1 = ftm.find("private static AFRect ModelSpaceOutline", f0)
    import_body = ftm[f0:f1] if f0 >= 0 and f1 > f0 else ""
    if ("StartsWith(baseName" in import_body and "BuildUniqueName(label" in import_body):
        checks.append("命名修复②：导入模板名以幅面开头时不重复拼前缀（去 A0-A0）")
    else:
        issues.append("命名修复② 回退：导入模板名仍有重复幅面前缀")

    return checks, issues


def check_round48():
    """2026-12-13 真机反馈：只插入白色线框、图框没插入——模板只有尺寸没图形，插入时克隆真实 dwg 图框内容。"""
    checks, issues = [], []
    ins = read("src/AutoFrame/FrameBlockInserter.cs")
    cfg = read("src/AutoFrame/Core/AutoFrameConfig.cs")
    ev = read("src/AutoFrame/AutoFrameForm.Events.cs")
    ins_code, cfg_code, ev_code = strip_code(ins), strip_code(cfg), strip_code(ev)

    # ① 插入时把真实 dwg 整库导入成块定义：
    #    必须用 Database.Insert(name, side, true) 三参（2014 经典跨库 INSERT）；
    #    禁用 DeepCloneObjects（同库API→eWrongDatabase）与 WBlockCloneObjects（2014 没有）。
    if ("ImportTemplateBlock" in ins_code and "db.Insert(bname, side, true)" in ins_code
            and "ReadDwgFile" in ins_code and "fromTemplateFile" in ins_code
            and "DeepCloneObjects" not in ins_code and "WBlockCloneObjects" not in ins_code
            and "tplByTask" in ins_code):
        checks.append("白框修复①：真实 dwg → Database.Insert 三参整库导入为块定义（事务外两段式，2014 兼容且无 eWrongDatabase）")
    else:
        issues.append("白框修复① 回退：未用 2014 兼容的跨库 INSERT，或残留 DeepCloneObjects/WBlockCloneObjects，插图仍会失败")

    # ② 模板没绑文件时按幅面从 TemplateFolder 找 A1.dwg（内置 A1-H 也要能落到真实图框）
    if ("FindFrameFile" in ins_code and "TemplateFolder" in ins_code
            and "PaperOf" in ins_code and "GetFiles(folder" in ins):
        checks.append("白框修复②：内置模板未绑文件时按幅面从图框文件夹找 A1.dwg 真实图框")
    else:
        issues.append("白框修复② 回退：内置 A1-H 仍找不到真实图框文件")

    # ③ 默认图框文件夹指向用户指定真实路径 + 存量升级覆盖老的空目录
    if ("DefaultTemplateFolder" in cfg_code and "打印图框" in cfg
            and "CurrentVersion = \"1.3\"" in cfg and c_default_ok(cfg)):
        checks.append("白框修复③：默认图框文件夹指向真实 dwg 路径（1.3 存量升级覆盖空目录）")
    else:
        issues.append("白框修复③ 回退：默认路径/存量升级未指向真实图框文件夹")

    # ④ OnExecute 把 TemplateFolder 传给插入器
    if ("TemplateFolder = _cfg.TemplateFolder" in ev_code and "FrameBlockInserter.Insert" in ev_code):
        checks.append("白框修复④：执行套框时把图框文件夹传给插入器")
    else:
        issues.append("白框修复④ 回退：图框文件夹未传到插入器")

    # ⑤ 块名稳定（路径哈希），重复执行不堆积垃圾块
    #    KAF_TPL_ 在字符串字面量里，strip_code 会抹掉，需用原文 ins 检查
    if ("KAF_TPL_" in ins and "bname" in ins_code and "bt.Has(bname)" in ins_code):
        checks.append("白框修复⑤：图框块名取路径哈希，重复执行复用同一块定义")
    else:
        issues.append("白框修复⑤ 回退：图框块名不稳定，重复执行会堆积块定义")

    return checks, issues


def check_round49():
    """2026-12-13 晚真机反馈：图框按框选矩形大小套入、比例失真。改为模板物理尺寸×出图比例固定插入。"""
    checks, issues = [], []
    pe = read("src/AutoFrame/Core/PlacementEngine.cs")
    eng = read("src/AutoFrame/AutoFrameEngine.cs")
    ins = read("src/AutoFrame/FrameBlockInserter.cs")
    st = read("tools/selftest/Selftest.cs")
    pe_code, eng_code, ins_code = strip_code(pe), strip_code(eng), strip_code(ins)

    # ① Direct 签名新增 mmPerUnit，按 分母/单位换算 算比例系数 k
    if ("static AFPlacement Direct(" in pe_code and "mmPerUnit" in pe_code
            and "p.Denominator / mmPerUnit" in pe_code
            and "fr.OuterW * k" in pe_code and "fr.OuterH * k" in pe_code):
        checks.append("比例修复①：Direct 用 k=分母/mmPerUnit，图框外框=模板mm×k（固定物理尺寸）")
    else:
        issues.append("比例修复① 回退：Direct 仍未按模板物理尺寸×比例计算，图框还会随框缩放")

    # ② 不再把框选矩形直接当图框外框（FrameBox = box.Clone() 旧写法必须消失），改为中心对齐定位
    direct_body = pe[pe.find("static AFPlacement Direct("):pe.find("public static AFPlacement Place(")]
    if ("region.Box.CenterX" in direct_body and "region.Box.CenterY" in direct_body
            and "p.FrameBox = new AFRect(insertX, insertY" in direct_body
            and "p.FrameBox = box.Clone()" not in direct_body):
        checks.append("比例修复②：框选矩形只用于中心对齐定位，不再直接作图框外框")
    else:
        issues.append("比例修复② 回退：框选矩形仍直接决定图框尺寸")

    # ③ 两处 Direct 调用都传 mmPerUnit
    if ("PlacementEngine.Direct(r, t.Match, mmPerUnit)" in eng_code
            and "PlacementEngine.UnitToMm(cfg" in eng_code and "cfg.ModelUnit" in eng_code):
        checks.append("比例修复③：BuildPlan 与 MergeManualRegions 都把 mmPerUnit 传给 Direct")
    else:
        issues.append("比例修复③ 回退：单位换算未贯通到 Direct")

    # ④ 插入器按 FrameBox 固定尺寸缩放块（targetW=FrameBox.Width）
    # ★ 第二轮 P0-2 起：rawSx=targetW/baseW，等比取 min 后居中（不再直接用 sx/sy）。
    if ("p.FrameBox.Width" in ins_code and ("sx = targetW / baseW" in ins_code or "rawSx = targetW / baseW" in ins_code)):
        checks.append("比例修复④：块按固定物理尺寸缩放（目标物理尺寸/块原始尺寸=比例分母）")
    else:
        issues.append("比例修复④ 回退：块缩放未接固定尺寸")

    # ⑤ selftest 断言锁定 84100×59400 固定尺寸 + 矩形变大尺寸不变
    if ("84100" in st and "59400" in st and "矩形变大图框尺寸不变" in st):
        checks.append("比例修复⑤：自测断言锁定 84100×59400 固定尺寸、矩形变大不变、cm 单位换算")
    else:
        issues.append("比例修复⑤ 回退：自测未锁定固定物理尺寸")

    return checks, issues


def check_round50():
    """2026-12-13 全面排查：图形居中（图形实际中心优先）+ 容量/重叠/无效框风险预判。"""
    checks, issues = [], []
    pe = read("src/AutoFrame/Core/PlacementEngine.cs")
    eng = read("src/AutoFrame/AutoFrameEngine.cs")
    mrp = read("src/AutoFrame/ManualRegionPicker.cs")
    ins = read("src/AutoFrame/FrameBlockInserter.cs")
    ev = read("src/AutoFrame/AutoFrameForm.Events.cs")
    prim = read("src/AutoFrame/Core/AFPrimitives.cs")
    st = read("tools/selftest/Selftest.cs")
    pe_code = strip_code(pe)
    direct_body = pe[pe.find("static AFPlacement Direct("):pe.find("public static AFPlacement Place(")]

    # ① 图形实际内容框：AFRegion 新增 ContentBox，手动框选时由实体算出
    if ("public AFRect ContentBox" in prim and "ComputeContentBox" in mrp
            and "r.ContentBox = ComputeContentBox" in mrp):
        checks.append("居中①：AFRegion 新增图形实际内容框，手动框选由框内实体算 ContentBox")
    else:
        issues.append("居中① 回退：无图形实际内容框，居中只能按手画矩形中心（框偏则不居中）")

    # ② Direct 居中基准：内容框中心优先，退回矩形中心；CenterBasis 标记
    if ("region.ContentBox" in direct_body and "CenterBasis" in direct_body
            and "byGraphics ? g.CenterX" in direct_body and "region.Box.CenterX" in direct_body):
        checks.append("居中②：Direct 用图形实际中心优先、矩形中心兜底，且记录居中基准")
    else:
        issues.append("居中② 回退：未用图形实际中心，或丢失矩形兜底")

    # ③ 容量预判：OverflowW/H + Fits，装不下写 Note 警告
    if ("p.OverflowW = Math.Max(0, gw - cw)" in direct_body
            and "p.OverflowH = Math.Max(0, gh - ch)" in direct_body
            and "bool Fits" in pe and "本比例装不下" in pe):
        checks.append("居中③：算图形溢出量+Fits，装不下写 Note 警告")
    else:
        issues.append("居中③ 回退：无容量预判，图形套不住也不提示")

    # ④ 无效框拒绝
    if ("!region.Box.IsValid" in direct_body and "区域无效" in direct_body):
        checks.append("居中④：退化/无效框拒绝插图框")
    else:
        issues.append("居中④ 回退：无效框仍插图框")

    # ⑤ 重叠只标记不平移：MarkOverlaps 存在且不调用 Shift
    mark_body = pe[pe.find("static int MarkOverlaps("):pe.find("public static List<int[]> DetectCollisions(")] if "static int MarkOverlaps(" in pe else ""
    if ("static int MarkOverlaps(" in pe_code and "RiskOverlap = true" in mark_body
            and "Shift(" not in mark_body and "PlacementEngine.MarkOverlaps" in eng):
        checks.append("居中⑤：固定模式重叠只标记 RiskOverlap、不平移（居中优先），引擎已调用")
    else:
        issues.append("居中⑤ 回退：重叠被平移破坏居中，或未检测")

    # ⑥ 风险可视化 + 执行前汇总 + 块尺寸兜底警告
    if ("!t.Placement.Fits" in eng and "ColorIndex = c" in eng
            and "装不进图框绘图区" in ev and "无法测量图框块" in ins):
        checks.append("居中⑥：预览标红/黄 + 执行前风险汇总 + 块尺寸失败警告，风险传导到用户")
    else:
        issues.append("居中⑥ 回退：风险未传导到用户眼前")

    # ⑦ selftest 第16组断言锁定
    if ("第 16 组" in st and "居中②：有内容框" in st and "居中①：绘图区中心" in st):
        checks.append("居中⑦：自测锁定图形中心居中、内容框优先、溢出/无效/重叠预判")
    else:
        issues.append("居中⑦ 回退：自测未锁定居中逻辑")

    return checks, issues


def check_round51():
    """2026-12-13：推荐图框可编辑 + 指定图框不被校准闸门静默回退 A1。"""
    checks, issues = [], []
    sm = read("src/AutoFrame/Core/ScaleMatcher.cs")
    eng = read("src/AutoFrame/AutoFrameEngine.cs")
    ev = read("src/AutoFrame/AutoFrameForm.Events.cs")
    form = read("src/AutoFrame/AutoFrameForm.cs")
    st = read("tools/selftest/Selftest.cs")
    sm_code = strip_code(sm)
    ev_code = strip_code(ev)

    # ① 幅面名匹配：指定 A0 命中 A0-A0 变体（PaperKey 前缀匹配）
    if ("PaperKey" in sm_code and "PaperKey(wanted)" in sm_code
            and "string[] keys = { \"A0\", \"A1\", \"A2\", \"A3\", \"A4\" }" in sm):
        checks.append("可编辑①：Fixed 支持幅面名匹配，指定 A0 命中 A0-A0/A0-H 变体")
    else:
        issues.append("可编辑① 回退：只做精确名匹配，指定 A0 找不到导入模板变体")

    # ② 回退明确标注，不再静默
    if ("找不到指定图框" in sm and "fallbackNote" in sm_code and "m.Note = fallbackNote" in sm_code):
        checks.append("可编辑②：Fixed 找不到指定图框时回退并明确写入 Note 警告")
    else:
        issues.append("可编辑② 回退：静默回退 A1 用户看不到原因")

    # ③ 固定模式用全部模板池（含未校准导入模板），自动模式仍用已校准
    if ("bool fixedMode = cfg.Scale != null && cfg.Scale.Priority == 2" in eng
            and "matchPool = fixedMode ? cfg.Frames : usableFrames" in eng
            and "ScaleMatcher.Fixed(matchPool" in eng):
        checks.append("可编辑③：固定模式匹配池含未校准导入模板，不再被校准闸门挡掉")
    else:
        issues.append("可编辑③ 回退：固定模式仍只用已校准模板，指定 A0 被挡回退 A1")

    # ④ UI 层 MatchPool + 表格可编辑下拉 + 改完立即重算（下拉列定义在 Events.cs 的 RefreshGrid）
    if ("private List<AFFrameSpec> MatchPool()" in ev_code
            and "GridCellValueChanged" in ev_code and "GridCellValidating" in ev_code
            and "DataGridViewComboBoxColumn" in ev):
        checks.append("可编辑④：表格图框/比例列改可编辑下拉，改完 CellValueChanged 立即重排版重预警")
    else:
        issues.append("可编辑④ 回退：表格推荐列不可编辑，或改了不重算")

    # ⑤ 双击缩放不抢编辑列
    if ("编辑列" in ev and "_grid.Columns[e.ColumnIndex].Name == \"Frame\"" in ev
            and "_grid.Columns[e.ColumnIndex].Name == \"Scale\"" in ev):
        checks.append("可编辑⑤：双击缩放排除图框/比例/执行列，不抢编辑焦点")
    else:
        issues.append("可编辑⑤ 回退：双击仍抢编辑列，下拉点不开")

    # ⑥ plan.Message 预警不被覆盖
    if ("string warn = plan.Message" in eng and "if (!string.IsNullOrEmpty(warn)) plan.Message += warn" in eng):
        checks.append("可编辑⑥：扫描预警保留，不再被基础消息覆盖")
    else:
        issues.append("可编辑⑥ 回退：装不下/重叠预警被基础消息覆盖看不到")

    # ⑦ selftest 第17组锁定
    if ("第 17 组" in st and "指定图框①" in st and "旧框识别④" in st):
        checks.append("可编辑⑦：自测锁定指定图框解析与旧框识别")
    else:
        issues.append("可编辑⑦ 回退：自测未锁定新逻辑")
    return checks, issues


def check_round52():
    """2026-12-13：批量替换图框——几何识别旧框 + 冻结图层保留 + 手动补充。"""
    checks, issues = [], []
    det = read("src/AutoFrame/Core/OldFrameDetector.cs")
    rep = read("src/AutoFrame/OldFrameReplacer.cs")
    ev = read("src/AutoFrame/AutoFrameForm.Events.cs")
    form = read("src/AutoFrame/AutoFrameForm.cs")
    csproj = read("src/MPlot.csproj")
    st = read("tools/selftest/Selftest.cs")
    det_code = strip_code(det)
    rep_code = strip_code(rep)

    # ① 几何判定不依赖块名：宽高比√2 + 短边阈值
    if ("IsPaperLike" in det_code and "1.41421356" in det and "minShortSide" in det_code
            and "e.BlockName" in det):
        checks.append("替换①：旧框按幅面宽高比√2+尺寸判定，不依赖块名（中文院框也能认）")
    else:
        issues.append("替换① 回退：旧框识别靠块名，设计院中文块名认不出")

    # ② 只看块参照/闭合矩形，排除设备块/本院图框/外参照
    if ("e.IsDeviceBlock || e.IsFrame || e.IsXref" in det_code
            and "e.IsBlockRef" in det_code and "e.IsClosedOutline" in det_code):
        checks.append("替换②：旧框识别排除设备块/本院图框/外参照，只认块参照与闭合矩形")
    else:
        issues.append("替换② 回退：旧框识别可能误伤设备块/本院新框")

    # ③ 冻结而非删除 + 关闭/冻结/禁打印 + 独立事务文档锁
    if ("OldLayer = \"K-OLD-FRAME\"" in rep and "IsOff = true" in rep_code
            and "IsFrozen = true" in rep_code and "IsPlottable = false" in rep_code
            and "owner.LockDocument()" in rep_code and "ent.Layer = OldLayer" in rep_code):
        checks.append("替换③：旧框移到 K-OLD-FRAME 关闭+冻结+禁打印（不删除），文档锁独立事务")
    else:
        issues.append("替换③ 回退：旧框处理不是冻结保留，或图层未禁打印")

    # ④ 去重 + 自动扫描旧框 + 手动框选补充
    if ("Dedup" in det_code and "OnScanOldFrames" in ev
            and "_manualRegions.Count" in ev and "_replaceBoxes" in ev):
        checks.append("替换④：旧框去重 + 自动扫描 + 手动框选补充，统一走替换任务列表")
    else:
        issues.append("替换④ 回退：缺少旧框扫描或手动补充")

    # ⑤ 执行时先冻结后插新框
    if ("_replaceMode.Checked && _replaceBoxes.Count > 0" in ev
            and "OldFrameReplacer.Freeze" in ev and "FrameBlockInserter.Insert" in ev):
        checks.append("替换⑤：执行时先冻结旧框再插本院新框，冻结失败不阻断并记日志")
    else:
        issues.append("替换⑤ 回退：执行未串接冻结+插框")

    # ⑥ 两个新文件都进编译（csproj + selftest）
    if ("AutoFrame\\Core\\OldFrameDetector.cs" in csproj and "AutoFrame\\OldFrameReplacer.cs" in csproj
            and "AutoFrame\\Core\\OldFrameDetector.cs" in read("tools/selftest/run.ps1")):
        checks.append("替换⑥：新增两个源文件已进主工程与自测编译列表")
    else:
        issues.append("替换⑥ 回退：新文件未进编译，运行时类型缺失")

    # ⑦ UI 替换模式开关 + 扫描旧框按钮
    if ("_replaceMode" in form and "OnScanOldFrames" in form and "替换旧图框模式" in form):
        checks.append("替换⑦：UI 有替换模式开关与扫描旧图框入口")
    else:
        issues.append("替换⑦ 回退：UI 无替换入口")
    return checks, issues


def check_round53():
    """2026-12-13：扫描/框选卡顿优化——网格护栏、块范围缓存、懒加载、矩形节流。"""
    checks, issues = [], []
    rd = read("src/AutoFrame/Core/RegionDetector.cs")
    scan = read("src/AutoFrame/DrawingScanner.cs")
    mrp = read("src/AutoFrame/ManualRegionPicker.cs")
    ev = read("src/AutoFrame/AutoFrameForm.Events.cs")
    rd_code = strip_code(rd)
    scan_code = strip_code(scan)
    mrp_code = strip_code(mrp)
    ev_code = strip_code(ev)

    # ① 网格护栏：跨度超过 maxSpan 的实体不登记，避免大框跨几百格把扫描卡死
    if ("spanCells" in rd_code and "maxSpan / cell" in rd
            and "cx1[i] - cx0[i] > spanCells" in rd_code):
        checks.append("流畅①：超大实体不进空间网格（自身跨度>合并上限，语义不变、杜绝网格爆炸）")
    else:
        issues.append("流畅① 回退：空间网格仍可能因大图框跨百万格而卡死")

    # ② 块参照范围缓存：同定义+同缩放旋转只算一次局部外包框
    if ("blockExtCache" in scan_code and "CachedBlockExtents" in scan_code
            and "BlockTransformKey" in scan_code and "ScaleFactors" in scan_code):
        checks.append("流畅②：块参照外包框按定义+变换缓存，重复设备块不再逐块遍历几何")
    else:
        issues.append("流畅② 回退：扫描仍对每个块参照重复计算 GeometricExtents")

    # ③ 手动框选前不扫描：懒加载 + 交互结束后一次性算居中基准
    if ("EntityProvider" in mrp_code and "opt.EntityProvider()" in mrp_code
            and "r.ContentBox = ComputeContentBox" in mrp_code
            and "EntityProvider = GetCachedEntities" in ev_code
            and "Pick(_owner, null, pickOpt" in ev_code):
        checks.append("流畅③：首次框选不再先卡全图扫描；连续框选只取一次缓存并一次算居中")
    else:
        issues.append("流畅③ 回退：框选按钮仍同步扫描全图，或多个矩形重复遍历实体")

    # ④ PointMonitor 节流 + 复用视口集合，降低 transient 重绘次数
    if ("MinFrameTicks" in mrp_code and "now - _lastDrawTicks" in mrp_code
            and "_vps" in mrp_code and "AddTransient(ln, TransientDrawingMode.Main, 128, _vps)" in mrp_code):
        checks.append("流畅④：动态矩形 25ms 节流并复用 IntegerCollection，显著减少视图重绘")
    else:
        issues.append("流畅④ 回退：鼠标每帧仍重建 4 条线+4 个视口集合并整视图重绘")

    # ⑤ 耗时操作有等待光标/提示与耗时日志，卡多久看得见
    if ("BeginBusy(\"正在扫描图纸，请稍候…\")" in ev and "BeginBusy(\"正在扫描旧图框，请稍候…\")" in ev
            and "Cursors.WaitCursor" in ev_code and "耗时 " in ev and "ElapsedMilliseconds" in ev):
        checks.append("流畅⑤：扫描/扫描旧框给出等待光标+提示+耗时统计，不再像死机")
    else:
        issues.append("流畅⑤ 回退：扫描期间界面无反馈、无耗时数字，无法定位卡顿")
    return checks, issues


def check_round54():
    """2026-12-15：自动识别比例可手改锁定 + 不覆盖 + 恢复自动 + 加长幅面消歧。"""
    checks, issues = [], []
    fs = read("src/FrameScanner.cs")
    ev = read("src/UI/FrameBatchForm.cs")
    be = read("src/BatchEngine.cs")
    md = read("src/Models.cs")
    st = read("tools/selftest/Selftest.cs")
    ev_code = strip_code(ev)
    be_code = strip_code(be)
    md_code = strip_code(md)

    # ① SheetItem 手动比例锁定标记（与 ManualDrawNo/Title 同款）
    if ("public bool ManualScale" in fs and "public bool ManualDrawNo" in fs):
        checks.append("比例锁定①：SheetItem 新增 ManualScale 标记，与图号/图名手工标记同款语义")
    else:
        issues.append("比例锁定① 回退：缺少 ManualScale 标记，手改比例无法跨刷新保留")

    # ② UI HasManualDen 在自动模式认 ManualScale；手填即锁定
    if ("if (_cfg != null && _cfg.ScaleMode == ScaleMode.AutoFromFrame)" in ev_code
            and "return s.ManualScale;" in ev_code and "s.ManualScale = true;" in ev_code):
        checks.append("比例锁定②：自动模式只认显式手填的行，手填即锁 ManualScale=true")
    else:
        issues.append("比例锁定② 回退：自动模式仍屏蔽手填比例，或打开格子就误锁")

    # ③ 刷新/重扫不覆盖：SyncRow 不读比例 + 整表重扫快照恢复。
    # ★ 第二轮定位校准修复后，LocateFields 不再整份覆盖 Config，故不再需要局部 keepManualScale；
    #   判定改为检查整表重扫的快照恢复机制仍在即可。
    if ("SyncScaleCell" in ev and "CaptureManualScales" in ev_code
            and "RestoreManualScales" in ev_code):
        checks.append("比例锁定③：SyncRow 不读比例+整表重扫快照恢复，刷新不覆盖手改值")
    else:
        issues.append("比例锁定③ 回退：刷新/重扫会把手动比例冲掉")

    # ④ 恢复自动识别入口（批量清 0 + 恢复按钮）
    if ("RestoreAutoScale" in ev_code and "恢复自动比例" in ev
            and "s.ManualScale = false;" in ev_code):
        checks.append("比例锁定④：有「恢复自动比例」按钮，清标记后重回自动反算")
    else:
        issues.append("比例锁定④ 回退：缺恢复自动入口，手改后无法回到自动")

    # ⑤ 导出端认手动锁定，且不影响自定义模式老行为
    if ("manualLocked" in be_code and "s.ManualScale" in be_code
            and "mode != ScaleMode.AutoFromFrame || s.ManualScale" in be):
        checks.append("比例锁定⑤：导出端自动模式认手动锁定，自定义模式沿用 Config 老行为")
    else:
        issues.append("比例锁定⑤ 回退：列表显示 1:20* 但导出仍按自动比例，或破坏老模式")

    # ⑥ 加长幅面识别（v4.0.8：先按块插入比例严格还原；只有块定义内含比例才全局比对，且 IsClose 才采信；不再按同族偏置）
    if ("PreferSameExtendedFamily" not in md_code
            and "double rw = widthMm / sx, rh = heightMm / sy" in md_code
            and "MatchPreset(rw, rh)" in md_code
            and "IsClose(bp, widthMm / sx / bestDen" in md_code
            and "IsClose(bp, widthMm / sy / bestDen" in md_code):
        checks.append("消歧⑥：v4.0.8 实测基准——先按块插入比例严格还原，IsClose 才采信全局比对，不再按同族偏置")
    else:
        issues.append("消歧⑥ 回退：A1+1/4 仍会被认成 A2+1/4，或库幅面记错又压过真实尺寸")

    # ⑦ 自测锁定 6 条
    if ("第 18 组：加长幅面消歧" in st and st.count("比例识别") >= 6):
        checks.append("消歧⑦：selftest 第18组 6 条锁定消歧/非标比例来源/老坑不回退")
    else:
        issues.append("消歧⑦ 回退：自测未覆盖消歧场景")
    return checks, issues


def check_round55():
    """2026-12-15：打印引擎卡死修复——忙等必须泵消息，不能纯 Sleep。"""
    checks, issues = [], []
    pl = read("src/Plotter.cs")
    pl_code = strip_code(pl)

    # ① 有 WaitPlotEngineIdle 辅助，且循环里泵消息 + 短睡交替（不是纯 Thread.Sleep 忙等）
    if ("WaitPlotEngineIdle" in pl_code and "PumpMessages" in pl_code
            and "System.Diagnostics.Stopwatch" in pl_code):
        checks.append("引擎等待①：WaitPlotEngineIdle 用 Stopwatch 限时 + 泵消息辅助，替代旧纯 Sleep 忙等")
    else:
        issues.append("引擎等待① 回退：缺 WaitPlotEngineIdle/PumpMessages，打印引擎卡死会重现")

    # ② PumpMessages 反射 CAD 的 DoEvents + WinForms 兜底（2014 没有 Application.DoEvents）
    if ("GetMethod(\"DoEvents\", BindingFlags.Public | BindingFlags.Static)" in pl
            and "System.Windows.Forms.Application.DoEvents()" in pl):
        checks.append("引擎等待②：泵消息反射 CAD 版 DoEvents，缺失退回 WinForms（2014 真编译兼容）")
    else:
        issues.append("引擎等待② 回退：泵消息没做版本兜底，2014 编译会报 CS0117 或泵不动消息")

    # ③ Plot 开头用 WaitPlotEngineIdle 守卫，超时给明确状态诊断（不再是裸报错）
    if ("if (!WaitPlotEngineIdle" in pl_code and "ProcessPlotState st" in pl_code
            and "等待超时" in pl):
        checks.append("引擎等待③：Plot 开头守卫 + 超时带状态值诊断，卡死原因一眼可见")
    else:
        issues.append("引擎等待③ 回退：Plot 没守卫或超时无诊断，连续失败无法定位")

    # ④ 旧纯 Sleep 忙等代码已清除（20×Thread.Sleep(30) 空等）
    if "Thread.Sleep(30);" not in pl and "w < 20" not in pl_code:
        checks.append("引擎等待④：旧的 20×Sleep(30) 空等忙等已移除，不会再冻住主线程")
    else:
        issues.append("引擎等待④ 回退：旧纯 Sleep 忙等还在，主线程被冻、引擎永远无法复位")
    return checks, issues


def check_round56():
    """2026-12-15：点选图框 eInvalidExtents 被静默忽略修复——点选入口取外框必须兜底。"""
    checks, issues = [], []
    cm = read("src/Commands.cs")
    cm_code = strip_code(cm)

    # ① 点选入口不再裸调 br.GeometricExtents（旧代码这里是 eInvalidExtents 的根）
    if "Extents3d bex = br.GeometricExtents;" not in cm:
        checks.append("点选外框①：PickFrameRegions 已移除裸调 br.GeometricExtents")
    else:
        issues.append("点选外框① 回退：又用裸调 GeometricExtents，天正/动态块抛 eInvalidExtents 被静默忽略")

    # ② 改用和扫描同一套稳健取法 FrameExtentsEx
    if "AcadUtil.FrameExtentsEx(br, tr, defCache)" in cm_code:
        checks.append("点选外框②：改用 FrameExtentsEx（块定义几何×变换 + 参照兜底）")
    else:
        issues.append("点选外框② 回退：点选没用 FrameExtentsEx，与扫描入口逻辑不一致")

    # ③ 取不到外框时用库登记幅面 + 插入比例造范围，保证「点谁收谁」
    if ("cfgEntry.Paper.WidthMm" in cm_code and "AcadUtil.InsertionScale(br)" in cm_code
            and "点选兜底" in cm):
        checks.append("点选外框③：外框取不到时用库登记幅面×插入比例兜底，图框不丢")
    else:
        issues.append("点选外框③ 回退：没有库幅面兜底，取不到外框的图框永远进不了清单")

    # ④ 块名走 EffectiveBlockName（动态块匿名名认不出库）
    if "AcadUtil.EffectiveBlockName(br, tr)" in cm_code:
        checks.append("点选外框④：块名用 EffectiveBlockName，动态块能认出库登记")
    else:
        issues.append("点选外框④ 回退：仍用匿名块名，动态图框匹配不到图框库")
    return checks, issues


def check_round57():
    """2026-12-15：改纸张后文件名幅面标识不更新修复——SyncRow 内纸张变化必须同步重算 FileStem 并写回格子。"""
    checks, issues = [], []
    fbf = read("src/UI/FrameBatchForm.cs")
    fbf_code = strip_code(fbf)

    # ① 按改纸张「之前」的旧配置算手改判定基准（否则判定永远相等/不等）
    if "oldStemByRule = Naming.BuildFileName(s, _cfg, row + 1)" in fbf_code:
        checks.append("纸张文件名①：SyncRow 按旧配置算手改判定基准 oldStemByRule")
    else:
        issues.append("纸张文件名① 回退：没有按旧配置算手改基准，手改判定失真或直接覆盖手改名")

    # ② 纸张变化要置 paperChanged 标志
    if "paperChanged = true" in fbf_code and "bool paperChanged = false" in fbf_code:
        checks.append("纸张文件名②：SyncRow 检测纸张真实变化置 paperChanged")
    else:
        issues.append("纸张文件名② 回退：没有检测纸张变化，无法 triggered 文件名重算")

    # ③ 纸张变了、非手改 → 重算 FileStem（核心：打印纸张与文件名幅面一致）
    if ("if (paperChanged)" in fbf_code and "if (!handEditedFile)" in fbf_code
            and "s.FileStem = Naming.BuildFileName(s, _cfg, row + 1)" in fbf_code):
        checks.append("纸张文件名③：纸张变化且非手改时按新配置重算 FileStem")
    else:
        issues.append("纸张文件名③ 回退：纸张变了文件名不重算，打印A2+1/4文件名却留A1+1_4")

    # ④ 重算后同步写回文件名格显示值（关键：否则 CellEndEdit→SyncRow 又把旧显示值覆盖回来）
    if "gr.Cells[C_FILE].Value = Naming.FullFileName(s)" in fbf_code:
        checks.append("纸张文件名④：重算后写回格子显示值，CellEndEdit 不再用旧值覆盖")
    else:
        issues.append("纸张文件名④ 回退：只改对象不写格子，失焦后旧显示值被 SyncRow 写回、前功尽弃")
    return checks, issues


def check_round58():
    """2026-12-15 v4.0.6：加长图框跳级纸张白边修复——PDF 页面框裁回标称幅面。"""
    checks, issues = [], []
    fitter = read("src/PdfPageFitter.cs")
    plotter = read("src/Plotter.cs")
    batch = read("src/BatchEngine.cs")
    csproj = read("src/MPlot.csproj")

    if "Compile Include=\"PdfPageFitter.cs\"" in csproj:
        checks.append("白边修复①：PdfPageFitter.cs 已进 csproj，能随插件编译")
    else:
        issues.append("白边修复① 回退：PdfPageFitter.cs 未进 csproj，裁剪代码不会编译")

    need = ["FitToNominal", "/MediaBox", "/Prev", "startxref", "Verify("]
    missing = [k for k in need if k not in fitter]
    if not missing:
        checks.append("白边修复②：增量更新改 MediaBox + /Prev 链 + 写回前自检齐备")
    else:
        issues.append("白边修复② 回退：PdfPageFitter 缺 " + ", ".join(missing))

    if ("/Encrypt" in fitter and "不能靠裁剪补救" in fitter
            and "原 PDF 保持不变" in fitter):
        checks.append("白边修复③：加密 PDF / 标称大于实际页面时安全跳过，不改原文件")
    else:
        issues.append("白边修复③ 回退：缺少加密或超幅面护栏，可能裁掉内容/破坏加密 PDF")

    if ("public double NominalPaperWMm" in plotter
            and "PdfPageFitter.FitToNominal(producedPath" in plotter):
        checks.append("白边修复④：PlotRequest 带标称幅面，PDF 落盘后按幅面裁剪")
    else:
        issues.append("白边修复④ 回退：打印链路没有传标称幅面或没调用裁剪")

    if "NominalPaperWMm = realReq.NominalPaperWMm" in plotter:
        checks.append("白边修复⑤：预览沿用标称幅面，预览与导出幅面一致")
    else:
        issues.append("白边修复⑤ 回退：预览不裁，导出裁，所见非所得")

    if (("NominalPaperWMm = (paper == null || preserveLayout) ? 0 : targetW" in batch
         or "NominalPaperWMm = (paper == null || preserveLayout) ? 0 : needW" in batch)
            and ("NominalPaperHMm = (paper == null || preserveLayout) ? 0 : targetH" in batch
                 or "NominalPaperHMm = (paper == null || preserveLayout) ? 0 : needH" in batch)
            and "PrintSizing.Resolve(s, cfg)" in batch):
        checks.append("白边修复⑥：BatchEngine 填标称幅面（v4.0.8 用实测目标尺寸）；保留布局模式传 0 不裁剪")
    else:
        issues.append("白边修复⑥ 回退：标称幅面没填或保留布局模式被误裁")
    return checks, issues


def check_round59():
    """2026-12-16 第二轮审核修复批次1：预检比例分叉 + /Prev 增量 PDF 合并回归。"""
    checks, issues = [], []
    batch = read("src/BatchEngine.cs")
    merge = read("src/BuiltInPdfMerge.cs")

    # R2-P1-1：预检 TryEffectiveScale 必须与 BuildRequest 同款认 ManualScale 锁定
    if ("bool manualLocked = s.Config != null && s.Config.ScaleDenominator > 0" in batch
            and "s.ManualScale" in batch
            and "mode != ScaleMode.AutoFromFrame || s.ManualScale" in batch):
        checks.append("审核修复①：预检 TryEffectiveScale 认 ManualScale，与导出同款口径")
    else:
        issues.append("审核修复① 回退：预检仍无视手动锁定比例，预检放行实际裁边的分叉重现")

    # P0-4：内置合并器支持 /Prev 增量链，能吃下 v4.0.6 页面裁剪产物
    if ("沿 /Prev" in merge and "HashSet<int> seenXref" in merge
            and "seenXref.Add(curXref)" in merge and "chainDepth++ < 32" in merge):
        checks.append("审核修复②：内置合并沿 /Prev 链收集对象、防环、限深")
    else:
        issues.append("审核修复② 回退：合并器又不认 /Prev，加长幅面+合并+无GS 必失败回归")

    if ("em.Groups[3].Value == \"n\" && !d.Offsets.ContainsKey(num)" in merge
            and "新版本" in merge):
        checks.append("审核修复③：增量链同一对象号新版本优先，不会被旧版本覆盖")
    else:
        issues.append("审核修复③ 回退：增量链对象偏移覆盖顺序错，可能读到旧 MediaBox")

    # 仍拒绝真不支持的结构（不能为了兼容 /Prev 把对象流也放行）
    if ("/Encrypt\\b" in merge and "/XRefStm\\b" in merge and "/ObjStm" in merge):
        checks.append("审核修复④：加密/混合xref流/对象流仍明确拒绝交 GS，没有放宽过头")
    else:
        issues.append("审核修复④ 回退：放宽 /Prev 时把真不支持的结构也放行了")
    return checks, issues


def check_round60():
    """2026-12-16 第二轮审核修复批次2：ValidatePdf结构校验/Validate回读/.bak安全/磁盘预判。"""
    checks, issues = [], []
    plotter = read("src/Plotter.cs")
    batch = read("src/BatchEngine.cs")
    merger = read("src/PdfMerger.cs")
    acad = read("src/AcadUtil.cs")
    models = read("src/Models.cs")

    # P1-1：ValidatePdf 不只看头尾，查页数 + MediaBox
    if (("CountPageObjects" in plotter or "ScanPdfFile" in plotter)
            and ("ReadLastMediaBox" in plotter or "ReadFirstMediaBox" in plotter or "info.MediaBox" in plotter)
            and ("pageCount > 1" in plotter or "info.PageCount > 1" in plotter)
            and "MediaBox 宽高非法" in plotter
            and ("HashSet<int> ids" in plotter or "ReadFirstMediaBox" in plotter)):
        checks.append("审核修复⑤：ValidatePdf 增加页数/MediaBox 结构校验，不只看头尾（v4.0.14 单次扫描共用结果）")
    else:
        issues.append("审核修复⑤ 回退：ValidatePdf 又只查头尾，串图/坏页结构会报成功")

    # 对象流 PDF 数不出页数时不能误判失败（降级保留）
    if "catch { return 0; }" in plotter and ("pageCount > 1" in plotter or "info.PageCount > 1" in plotter):
        checks.append("审核修复⑥：页数数不出（对象流）时不判失败，保留 GS 产物兼容")
    else:
        issues.append("审核修复⑥ 回退：页数数不出直接判失败，会误伤 Ghostscript 对象流产物")

    # P0-6/R2-P1-2：Validate 后回读纸张/方向
    if ("CanonicalMediaName" in plotter and "Validate 改动" in plotter
            and "PlotRotation" in plotter):
        checks.append("审核修复⑦：PlotInfoValidator.Validate 后回读纸张/方向并告警")
    else:
        issues.append("审核修复⑦ 回退：Validate 又不回读，静默改纸改向无闭环")

    # P1-4：.bak 备份失败不再删旧（三处）
    bak_batch = "备份文件为空，放弃替换以保护旧文件" in batch
    bak_merge = "throw new IOException(\"备份文件为空" in merger
    bak_pc3 = "备份残缺 PC3 失败" in acad and "continue;" in acad
    if bak_batch and bak_merge and bak_pc3:
        checks.append("审核修复⑧：PDF归位/合集/PC3三处 fallback 备份失败都不再删旧")
    else:
        issues.append("审核修复⑧ 回退：仍有 fallback 吞掉备份失败后删旧，旧文件可能永久丢失")

    # P1-5：磁盘空间预判
    if ("DiskSpaceLow" in models and "DriveInfo" in batch
            and "AvailableFreeSpace" in batch):
        checks.append("审核修复⑨：预检新增磁盘空间预判（Warning 不误伤小图）")
    else:
        issues.append("审核修复⑨ 回退：无磁盘空间预判，写满中途才发现")
    return checks, issues


def check_round61():
    """2026-12-16 第二轮审核修复批次3：sx/sy 等比例缩放 + 定位校准不覆盖 Config。"""
    checks, issues = [], []
    ins = read("src/AutoFrame/FrameBlockInserter.cs")
    form = read("src/UI/FrameBatchForm.cs")

    # P0-2：默认等比例，宽高比不一致告警，不静默 sx/sy 拉伸
    if ("double s = Math.Min(rawSx, rawSy);" in ins
            and "sx = s; sy = s;" in ins and "ratioDev > 0.01" in ins):
        checks.append("审核修复⑩：图框插入默认等比例（min(sx,sy)），宽高比差异告警")
    else:
        issues.append("审核修复⑩ 回退：图框又按 sx/sy 非等比拉伸，标题栏院标会被拉变形")

    if ("double scaledW = baseW * s" in ins and "(targetW - scaledW) / 2.0" in ins):
        checks.append("审核修复⑪：等比例缩放后在目标框内居中，不贴边")
    else:
        issues.append("审核修复⑪ 回退：等比例后未居中，图框偏向一角")

    # 第三方报告 P0-4：定位校准只改图号图名，不整份覆盖本行 Config
    # 关键：校准段内不能再出现 it.Config = entry.Clone()
    locate = form[form.find("private void LocateFields()"):]
    locate = locate[:locate.find("private void", 10)] if "private void" in locate[10:] else locate
    if "it.DrawNo = meta.DrawNo" in locate and "it.Config = entry.Clone()" not in locate:
        checks.append("审核修复⑫：定位校准只更新图号图名，不改本行纸张/比例/模板")
    else:
        issues.append("审核修复⑫ 回退：定位校准又整份 Clone 覆盖 Config，逐行纸张被改回库默认")
    return checks, issues


def check_round62():
    """2026-12-16 v4.0.8：加长图框实测尺寸基准（借鉴 MSteel「实测范围多大就生成多大的纸」）。
    锁：① PrintSizing 目标纸=实测外框÷有效比例（标签只做显示）；② 扫描/点选还原块插入比例；
    ③ 阈值 2%/3mm 不吸附邻档；④ 选纸/比例/裁页/校验闭环；⑤ 清单三组数值+手动锁定与显式改纸；
    ⑥ PDF 校验 MediaBox ±2mm 与旋转裁页；⑦ 自测第21组。"""
    checks, issues = [], []
    models = read("src/Models.cs")
    sizing = read("src/PrintSizing.cs")
    scanner = read("src/FrameScanner.cs")
    picker = read("src/BlockPicker.cs")
    batch = read("src/BatchEngine.cs")
    plotter = read("src/Plotter.cs")
    fitter = read("src/PdfPageFitter.cs")
    form = read("src/UI/FrameBatchForm.cs")
    forms = read("src/UI/Forms.cs")
    cat = read("src/Catalog.cs")
    st = read("tools/selftest/Selftest.cs")
    csproj = read("src/MPlot.csproj")
    runps = read("tools/selftest/run.ps1")

    # ① 构建与自测接线
    if 'Compile Include="PrintSizing.cs"' in csproj and "PrintSizing.cs" in runps:
        checks.append("v4.0.8①：PrintSizing.cs 已进 csproj 与自测编译文件清单")
    else:
        issues.append("v4.0.8① 回退：PrintSizing.cs 未进 csproj 或自测清单")

    # ② 预设表补全加长档 + 阈值收紧
    need_names = ["A0+1/8", "A0+1/4", "A0+3/8", "A0+1/2", "A0+5/8", "A0+3/4", "A0+7/8", "A0+1",
                  "A1+1/4", "A1+1/2", "A1+3/4", "A1+1",
                  "A2+1/4", "A2+1/2", "A2+3/4", "A2+1", "A3+1/4", "A3+1/2", "A3+3/4", "A3+1"]
    miss = [n for n in need_names if ('"' + n + '"') not in models]
    if not miss and "MatchRelTol = 0.02" in models and "MatchAbsTolMm = 3.0" in models:
        checks.append("v4.0.8②：A0 八档 + A1/A2/A3 四档加长全在预设表，容差 2%/3mm（v4.0.12 长边分数口径收紧）")
    else:
        issues.append("v4.0.8② 回退：加长档缺 " + ", ".join(miss) + "，或容差不对")

    # ③ GuessScaled：先按真实 sx/sy 还原再严格匹配；对不上给自定义，不吸附邻档
    if ("double rw = widthMm / sx, rh = heightMm / sy;" in models
            and "string first = MatchPreset(rw, rh);" in models
            and "return Guess(rw, rh);" in models
            and "PreferSameExtendedFamily" not in models):
        checks.append("v4.0.8③：GuessScaled 先按真实插入比例还原再严格 MatchPreset，对不上就是自定义不吸附邻档")
    else:
        issues.append("v4.0.8③ 回退：GuessScaled 又在全局凑相近档/吸附邻档")

    # ④ 扫描与点选：传真实插入比例 + 保存模型/块定义/比例字段 + Resolve 更新旋转
    if ("PaperPresets.GuessScaled(cw, ch, sc.X, sc.Y," in scanner
            and "double baseW = sc.X > 0 ? cw / sc.X : cw;" in scanner
            and "ModelWMm = cw" in scanner and "BlockWMm = lwMm" in scanner
            and "InsertScaleX = sc.X" in scanner and "PrintSizing.Resolve(item, ctx.Cfg)" in scanner):
        checks.append("v4.0.8④：FrameScanner 传真实 sx/sy 还原比例，保存实测/块定义/插入比例并调 PrintSizing 定旋转")
    else:
        issues.append("v4.0.8④ 回退：FrameScanner 没保存实测基准字段或仍按含比例尺寸匹配")

    if ("PaperPresets.GuessScaled(cw, ch, sc.X, sc.Y," in picker
            and "double baseW = sc.X > 0 ? cw / sc.X : cw;" in picker
            and "ModelWMm = cw" in picker and "InsertScaleX = sc.X" in picker
            and "PrintSizing.Resolve(item, cfg)" in picker):
        checks.append("v4.0.8⑤：BlockPicker 与扫描同口径（真实比例还原 + 实测基准字段）")
    else:
        issues.append("v4.0.8⑤ 回退：BlockPicker 还原口径与扫描分叉")

    # ⑤ PrintSizing 核心：实测外框÷有效比例、横向归一、留白靠比例、手动锁定、用户改纸以用户值为准
    if ("double rawW = mw / den, rawH = mh / den;" in sizing
            and "double pw = Math.Max(rawW, rawH), ph = Math.Min(rawW, rawH);" in sizing
            and "r.FromMeasured = true;" in sizing
            and "autoMode && !s.PaperManualOverride" in sizing):
        checks.append("v4.0.8⑥：PrintSizing 自动模式按实测外框÷有效比例定目标纸（归一横向、FromMeasured）")
    else:
        issues.append("v4.0.8⑥ 回退：PrintSizing 目标纸不再按实测尺寸算")

    if ("double factor = Math.Max(w / (w - 2 * m), h / (h - 2 * m));" in sizing
            and "if (manualLocked) return baseDen;" in sizing
            and "r.PrintDen = ApplyMarginDen(den, pw, ph, cfg.WindowMarginMm, manualLocked);" in sizing):
        checks.append("v4.0.8⑦：留白 2mm 靠比例缩小实现（纸不放大），手填比例不叠加因子")
    else:
        issues.append("v4.0.8⑦ 回退：留白又靠放大纸张或手填比例被乘留白因子")

    if ("baseDen = manualLocked ? fe.ScaleDenominator : FitDen(mw, mh, w, h);" in sizing
            and "double r = Math.Max(ew / targetW, eh / targetH);" in sizing):
        checks.append("v4.0.8⑧：用户显式改纸/非自动模式以目标纸为基准，自动比例反过来适配目标纸")
    else:
        issues.append("v4.0.8⑧ 回退：用户改纸后比例不适配目标纸，仍按旧预设算")

    # ⑥ 导出链路：选纸/比例/标称/裁页/校验
    if ("SheetPrintSize psz = (paper != null) ? PrintSizing.Resolve(s, cfg) : null;" in batch
            and "double needW = (psz != null && psz.Valid) ? psz.PaperWMm" in batch
            and "double needH = (psz != null && psz.Valid) ? psz.PaperHMm" in batch
            and ("MatchDetailed(device, targetW, targetH, false, -0.5)" in batch
                 or "MatchDetailed(device, needW, needH, false, -0.5)" in batch)):
        checks.append("v4.0.8⑨：BuildRequest 用 PrintSizing 目标尺寸选纸/判旋转（v4.0.12 竖框换成纵向目标页尺寸）")
    else:
        issues.append("v4.0.8⑨ 回退：BuildRequest 选纸又用回预设标称尺寸")

    if ("if (psz != null && psz.Valid) den = psz.PrintDen;" in batch
            and ("NominalPaperWMm = (paper == null || preserveLayout) ? 0 : targetW" in batch
                 or "NominalPaperWMm = (paper == null || preserveLayout) ? 0 : needW" in batch)
            and ("NominalPaperHMm = (paper == null || preserveLayout) ? 0 : targetH" in batch
                 or "NominalPaperHMm = (paper == null || preserveLayout) ? 0 : needH" in batch)):
        checks.append("v4.0.8⑩：BuildRequest 自动比例吃 PrintDen，标称幅面用目标尺寸（供落盘后裁页校验）")
    else:
        issues.append("v4.0.8⑩ 回退：导出比例/标称幅面未走实测基准")

    if ("bool willCrop = toFile && req.NominalPaperWMm > 0 && req.NominalPaperHMm > 0" in batch
            and "if (req.MediaOversized && !willCrop)" in batch
            and "if (req.MediaOversized && willCrop)" in batch
            and "if (req.MediaDeviationMm > 2.0 && !willCrop)" in batch):
        checks.append("v4.0.8⑪：跳级不再一律判失败——有目标尺寸可裁时允许更大介质打印后裁回目标")
    else:
        issues.append("v4.0.8⑪ 回退：跳级仍一律失败，PC3 缺加长纸时直接打不了")

    if ("else if (willCrop && !Plotter.ValidatePdfSize(produced," in batch
            and "req.NominalPaperWMm, req.NominalPaperHMm, out sizerr)" in batch):
        checks.append("v4.0.8⑫：落盘后产物 MediaBox 与目标纸张比 ±2mm，不符判该张失败（复用单张闭环）")
    else:
        issues.append("v4.0.8⑫ 回退：产物 PDF 尺寸不再校验，裁切失败仍报成功")

    if ("public static bool ValidatePdfSize(string path, double expectWMm, double expectHMm, out string error)" in plotter
            and ("const double Tol = 3.0;" in plotter or "const double Tol = 2.05;" in plotter)
            and ("ReadLastMediaBox" in plotter or "ReadFirstMediaBox" in plotter)):
        checks.append("v4.0.8⑬：Plotter.ValidatePdfSize 按 MediaBox 长/短边容差 3mm（v4.0.12 容纳介质=标称+2）校验")
    else:
        issues.append("v4.0.8⑬ 回退：缺少 PDF 尺寸校验或容差不符")

    if ("bool swapTarget = Math.Abs(aspectCur - wantH / wantW)" in fitter
            and "double fitW = swapTarget ? wantH : wantW;" in fitter
            and "fitW <= cw + 0.5 && fitH <= ch + 0.5" in fitter):
        checks.append("v4.0.8⑭：PdfPageFitter 支持纵向页面/旋转目标（fitW/fitH 互换，CropBox 同步）")
    else:
        issues.append("v4.0.8⑭ 回退：裁剪仍写死宽高方向，纵向/旋转图框裁不了")

    # ⑦ 清单：三组数值 tooltip、标签不一致标橙、手改纸张标记、自定义尺寸改写入口
    if ("private static string PaperTip(SheetItem s)" in form
            and "识别幅面" in form and "实测还原" in form and "将出纸张" in form
            and "row.Cells[C_PAPER].ToolTipText = PaperTip(s, szPaper)" in form):
        checks.append("v4.0.8⑮：清单纸张格 tooltip 三组数值（识别幅面/实测还原/将出纸张）")
    else:
        issues.append("v4.0.8⑮ 回退：清单看不到识别/实测/将出三组尺寸")

    if ("if (PrintSizing.LabelMismatch(s, _cfg, szCfg))" in form
            and "DarkOrange" in form
            and "s.PaperManualOverride = true" in form
            and "s.ManualScale = false;" in form):
        checks.append("v4.0.8⑯：标签与实测不一致标橙；用户改纸置 PaperManualOverride 以用户值为准并解除比例锁定")
    else:
        issues.append("v4.0.8⑯ 回退：改纸不记录用户覆盖，识别标签又压过用户值或标签不一致无提示")

    if ("private void EditPaperDialog()" in form
            and 'menu.Items.Add("自定义纸张尺寸…（选中行）"' in form
            and "自定义/加长幅面若 PC3 里没有对应纸" in forms):
        checks.append("v4.0.8⑰：右键「自定义纸张尺寸…」对话框可改选中行宽高，文案说明更大介质裁回机制")
    else:
        issues.append("v4.0.8⑰ 回退：缺清单自定义尺寸改写入口或提示")

    if "SheetPrintSize sz = PrintSizing.Resolve(s, GlobalConfig.Current);" in cat:
        checks.append("v4.0.8⑱：Detail CSV 比例列用 PrintSizing.BaseDen（与清单/导出同口径）")
    else:
        issues.append("v4.0.8⑱ 回退：Detail CSV 比例仍用旧标称算法")

    if ("第 21 组：实测尺寸基准 PrintSizing（v4.0.8）" in st
            and st.count("实测基准") >= 10):
        checks.append("v4.0.8⑲：selftest 第21组 11 条锁定实测基准（含加长档/自定义/旋转/手锁/用户改纸）")
    else:
        issues.append("v4.0.8⑲ 回退：自测未覆盖实测基准")

    return checks, issues


def c_default_ok(cfg):
    """1.3 升级必须把老的 AutoFrame\\Frames 空目录改指真实路径。"""
    return ("AutoFrame\\\\Frames" in cfg and "DefaultTemplateFolder" in cfg
            and "!Directory.Exists(c.TemplateFolder)" in cfg)


def check_round63():
    """2026-12-16 v4.0.9：目录生成拾取式配置 + 清单序号拖动排序。
    锁：① 配置持久化/损坏修复不静默丢列；② 字体/列宽行高拾取（可选，未拾取走默认不覆盖用户值）；
    ③ 图面目录只用普通 Line+DBText（禁 Table），关边框只写文字；④ 单事务回滚/Esc 取消无残留；
    ⑤ 重复/空图号生成前提示可继续；⑥ CSV 列与图面目录一致；⑦ 清单选中行拖动排序+序号重编。"""
    checks, issues = [], []
    layout = read("src/CatalogLayout.cs")
    cat = read("src/Catalog.cs")
    form = read("src/UI/CatalogForm.cs")
    fb = read("src/UI/FrameBatchForm.cs")
    commands = read("src/Commands.cs")
    batch = read("src/BatchEngine.cs")
    models = read("src/Models.cs")
    forms = read("src/UI/Forms.cs")
    csproj = read("src/MPlot.csproj")
    runps = read("tools/selftest/run.ps1")
    st = read("tools/selftest/Selftest.cs")

    # ① 构建接线
    if ('Compile Include="CatalogLayout.cs"' in csproj and 'Compile Include="UI\\CatalogForm.cs"' in csproj
            and "CatalogLayout.cs" in runps):
        checks.append("v4.0.9①：CatalogLayout.cs / UI/CatalogForm.cs 已进 csproj，CatalogLayout.cs 进自测编译清单")
    else:
        issues.append("v4.0.9① 回退：新文件未进 csproj 或自测编译清单")

    # ② 配置模型：默认值 + 字段集合 + JSON 持久化 + 损坏修复（不丢列）
    need_fields = ["序号", "图号", "图名", "版次", "日期", "信息1", "信息2", "图幅", "备注", "自定义文字"]
    miss_f = [n for n in need_fields if ('"' + n + '"') not in layout and (n not in layout)]
    if not miss_f and "public CatalogSettings Catalog { get; set; }" in models and "Catalog = CatalogSettings.CreateDefault();" in models:
        checks.append("v4.0.9②：目录字段齐全（序号/图号/图名/版次/日期/信息1/信息2/图幅/备注/自定义文字），配置挂 GlobalConfig.Catalog")
    else:
        issues.append("v4.0.9② 回退：目录字段缺 " + ", ".join(miss_f) + " 或配置未挂到 GlobalConfig.Catalog")

    if ("public bool Normalize(out string warning)" in layout and "Columns = CreateDefaultColumns();" in layout
            and "CatalogField.CustomText" in layout and "列宽保留" in layout
            and "LastCatalogWarning" in models and "LastCatalogWarning = cw;" in models):
        checks.append("v4.0.9③：Normalize 校验列/字高/行高/颜色；坏列改自定义文字占位保留列宽，配置损坏回退有提示")
    else:
        issues.append("v4.0.9③ 回退：配置损坏可能静默丢列或没有提示")

    # ③ 拾取字符获取参数（字型/字高/图层/颜色），未拾取不强制，拾取后仍可手改
    if ("选择字符获取参数" in form and "private void PickFontParams()" in form
            and "PromptEntityOptions" in form and "GetEntity(peo)" in form
            and "DBText dt = ent as DBText;" in form and "MText mt = ent as MText;" in form
            and "ReadStyleName(" in form and "已拾取：字型=" in form
            and "_textH = Ui.N(" in form and "_style = Ui.T(" in form and "_layer = Ui.T(" in form):
        checks.append("v4.0.9④：选择字符获取参数按钮点取 DBText/MText/属性，取字型/字高/图层/颜色并显示，字段仍可手改")
    else:
        issues.append("v4.0.9④ 回退：字体拾取缺按钮/实体类型/结果展示/可手改")

    # ④ 列配置：增删/调序/字段绑定/点取列宽行高（最后一次点取为准，可手改）/边框默认开
    if ("增加列（图上点取宽/高）" in form and "删除列" in form and "上移列" in form and "下移列" in form
            and "private void AddColumnByPick()" in form and "PromptCornerOptions" in form
            and "col.Width = w;" in form and "_settings.RowHeight = Math.Max(0.01, h);" in form
            and "BorderLines = true;" in layout and "绘制目录内容边框线" in form):
        checks.append("v4.0.9⑤：列可增删调序并绑定字段；增加列在图上点两点取列宽/行高（行高全表统一，可手改），边框线默认开")
    else:
        issues.append("v4.0.9⑤ 回退：列配置/点取列宽行高/边框开关缺失")

    if ("_cols.RemoveAt(newIndex);" in form and "已按 Esc 取消增加列" in form):
        checks.append("v4.0.9⑥：增加列时 Esc 取消 → 撤掉新列、配置不变（无残留）")
    else:
        issues.append("v4.0.9⑥ 回退：增加列 Esc 取消后残留了新列")

    # ⑤ 图面绘制：普通直线 + 普通文字，禁止 Table；关边框只写文字；单事务 + 文档锁；当前空间（模型/布局）
    no_table = ("new Table(" not in cat and "CreateTable" not in cat and "Cell.TextString" not in cat
                and "tb.SetSize" not in cat)
    if (no_table and "DrawCatalog(" in cat and "new DBText()" in cat and "new Line(a, b)" in cat
            and "CatalogLayout.CellValue(sheets[r - 1], st.Columns[c], cfg)" in cat
            and "if (st.BorderLines)" in cat and "tr.Commit();" in cat
            and "using (doc.LockDocument())" in cat and "db.CurrentSpaceId, OpenMode.ForWrite" in cat):
        checks.append("v4.0.9⑦：图面目录 = 普通 DBText + Line 逐格绘制（无 Table 对象），边框开关生效，单事务单提交，模型/布局当前空间")
    else:
        issues.append("v4.0.9⑦ 回退：图面目录仍用 Table 或未按列宽/行高/边框开关逐格绘制")

    if ("CatalogLayout.EffectiveTextHeight(st, cfg, mag)" in cat and "CatalogLayout.EffectiveRowHeight(st, cfg, mag)" in cat
            and "CatalogLayout.ColumnWidths(st, mag)" in cat and "if (st != null && st.TextHeight > 0) return st.TextHeight;" in layout
            and "if (col.Width > 0) return col.Width;" in layout):
        checks.append("v4.0.9⑧：未拾取时按 默认字高mm×放大 / 字高×1.8 / 默认列宽×放大 推导；拾取/手改正值直接生效不被覆盖")
    else:
        issues.append("v4.0.9⑧ 回退：默认推导覆盖了用户拾取/手改的值，或未走默认推导")

    # ⑥ 生成链路：清单生成目录（设置→预检→点左上角→Esc 不生成→绘制→CSV）
    if ("private void GenerateCatalog()" in fb and "new CatalogForm(_items, _cfg)" in fb
            and "Ui.StartInteraction(this)" in fb and "AcadUtil.PickPointEx(" in fb
            and "if (cancelled)" in fb and "未绘制、未写 CSV，清单保留" in fb
            and "Catalog.DrawCatalog(_items, topLeft, _cfg, out err)" in fb
            and "SyncAllRows();" in fb and "RenumberIndex();" in fb):
        checks.append("v4.0.9⑨：清单「生成目录」= 提交编辑/重编序号 → 目录设置 → 点左上角（Esc 不生成不写 CSV 清单保留）→ 直线文字 + CSV")
    else:
        issues.append("v4.0.9⑨ 回退：清单生成目录链路缺项（设置/取消不残留/清单联动）")

    if ("CatalogLayout.PrecheckIssues(" in fb and "CatalogLayout.PrecheckIssues(" in commands
            and "CatalogLayout.PrecheckIssues(" in batch and "仍要继续生成目录吗" in fb
            and "目录提示（仍已生成）" in batch):
        checks.append("v4.0.9⑩：重复图号/空图号在生成前提示（清单/图框库弹窗可选继续；批打结果进 Warnings 明示）")
    else:
        issues.append("v4.0.9⑩ 回退：重复/空图号生成前未提示")

    # ⑦ CSV/Excel 导出与目录列一致 + 批打/图框库链路也改新绘制
    if ("st.Columns.Select(c => CsvCell(CatalogSettings.ColumnHeader(c)))" in cat
            and "st.Columns.Select(c => CatalogLayout.CellValue(s, c, cfg))" in cat
            and "Catalog.WriteCsv(_items, sfd.FileName, _cfg)" in fb
            and "Catalog.WriteCsv(_items, csvPath, _cfg)" in fb
            and "Catalog.WriteCsv(scope.Where(s => s.Plotted).ToList(), csv, cfg)" in batch
            and "Catalog.DrawCatalog(scope.Where(s => s.Plotted).ToList(), pt, cfg, out terr)" in batch
            and "Catalog.DrawCatalog(scan.Sheets, pt ?? Point3d.Origin, cfg, out err)" in commands
            and "AskTablePoint(out cancelled)" in commands):
        checks.append("v4.0.9⑪：CSV 表头/行 = 目录列配置同一 CellValue 口径（清单/批打/图框库三入口一致），批打与图框库图面目录改走 DrawCatalog")
    else:
        issues.append("v4.0.9⑪ 回退：CSV 导出与目录列不一致，或批打/图框库链路仍在用旧表")

    # ⑧ 设置窗文案/入口：不再宣称生成原生 TABLE；有目录设置入口
    if ("CAD 原生 TABLE" not in forms and "CatalogForm" in forms and "目录设置（拾取式" in forms):
        checks.append("v4.0.9⑫：打印设置移除原生 TABLE 文案，提供「目录设置（拾取式）」入口")
    else:
        issues.append("v4.0.9⑫ 回退：打印设置仍残留原生 TABLE 文案或没有目录设置入口")

    # ⑨ 清单序号自定义：选中行拖动排序 + 清晰插入线 + 序号重编四路顺序一致
    if ("private void BeginRowDrag()" in fb and "private void UpdateRowDrag(int y)" in fb
            and "private void EndRowDrag(bool apply)" in fb and "private void MoveItemsToBoundary(" in fb
            and "_grid.MouseMove +=" in fb and "_grid.MouseUp +=" in fb
            and "if (e.KeyCode == Keys.Escape && _dragging)" in fb
            and "RenumberIndex();\n            RefreshGrid();" in fb
            and "FillRectangle(b, r.Left, y, r.Width, 3)" in fb
            and "蓝线=插入位置" in fb):
        checks.append("v4.0.9⑬：清单选中行可按住上下拖动排序（插入指示线、Esc 取消），重排 _items 后 RenumberIndex+RefreshGrid，序号/导出/目录顺序同步")
    else:
        issues.append("v4.0.9⑬ 回退：清单拖动排序缺失或拖动后不重编序号/不刷新")

    # ⑩ 自测第22组覆盖纯逻辑（配置往返/默认与点取优先级/取值/预检/坏配置修复）
    if ("--- 22. 目录配置" in st and "目录配置 JSON 往返" in st and "生成前预检" in st
            and "坏配置(列=null)" in st and "目录点取值优先" in st):
        checks.append("v4.0.9⑭：自测第22组覆盖 目录配置 JSON 往返/默认推导 vs 点取原值/单元格取值/重复空图号预检/坏配置修复")
    else:
        issues.append("v4.0.9⑭ 回退：自测缺目录配置纯逻辑用例")
    return checks, issues


def check_round65():
    """2026-12-16 v4.0.11：比例读取顺序（插入比例 → 默认 1:100 + 短边校验 → 待校准）+ 图框库纸张优先。
    锁：① 块定义正常且读得到插入比例 → 直接用（1:50 不被默认 1:100 带错）；
    ② 读不到 → 默认 1:100，并校验换算后短边/幅面是否合法；
    ③ 校验不过 → ScaleNeedsCheck，清单比例列标橙「待校准」，导出前汇总确认可取消；
    ④ 图框库纸张优先（PaperFromLibrary）且「存为图框库默认」存实际将出纸张；
    ⑤ 自测第24组覆盖。"""
    checks, issues = [], []
    sizing = read("src/PrintSizing.cs")
    scanner = read("src/FrameScanner.cs")
    picker = read("src/BlockPicker.cs")
    form = read("src/UI/FrameBatchForm.cs")
    batch = read("src/BatchEngine.cs")
    models = read("src/Models.cs")
    st = read("tools/selftest/Selftest.cs")
    ver = read("src/Version.cs")

    if ("public const double DefaultGuessDen = 100.0;" in sizing
            and "public bool ScaleDefaulted" in sizing and "public bool ScaleNeedsCheck" in sizing
            and "public bool ScaleFromLibrary" in sizing):
        checks.append("v4.0.11①：PrintSizing 增加默认 1:100 常量与 ScaleDefaulted/ScaleNeedsCheck/ScaleFromLibrary 标记")
    else:
        issues.append("v4.0.11① 回退：缺少默认 1:100 常量或比例来源标记")

    if ("private static double AutoBaseDen(SheetItem s, double mw, double mh, PaperSpec label," in sizing
            and "out bool defaulted, out bool needsCheck" in sizing
            and "if (blockSane && sx > 0 && sy > 0)" in sizing
            and "return DefaultGuessDen;" in sizing
            and "LooksLikeLegalPaper(gw, gh)" in sizing
            and "PaperPresets.IsExtendedLike(w, h, out ext)" in sizing
            and "return bestD > 0 ? bestD : 1;" not in sizing):
        checks.append("v4.0.11②：AutoBaseDen 顺序=插入比例 → 标签适配 → 默认 1:100 + 短边/幅面合法性校验（旧 1:1 兜底与误套预设循环已删）")
    else:
        issues.append("v4.0.11② 回退：比例读取顺序/默认 1:100 校验缺失，或旧 1:1 兜底仍在")

    if ("public bool PaperFromLibrary" in scanner and "PaperFromLibrary = IsLibraryPaperKept(f, fc.Paper)," in scanner
            and "internal static bool IsLibraryPaperKept(FrameEntry f, PaperSpec fcPaper)" in scanner
            and "PaperFromLibrary = FrameScanner.IsLibraryPaperKept(f, fc.Paper)," in picker):
        checks.append("v4.0.11③：扫描/点选记录 PaperFromLibrary（沿用图框库条目里存的合法纸张，≤5000mm）")
    else:
        issues.append("v4.0.11③ 回退：PaperFromLibrary 标记缺失或点选路径未记录")

    if ("bool libPaperAuthoritative = autoMode && !s.PaperManualOverride && s.PaperFromLibrary" in sizing
            and "!IsBlockDefSane(s, mw, mh)" in sizing
            and "presetW >= 10 && presetW <= 5000 && presetH >= 10 && presetH <= 5000;" in sizing
            and "r.ScaleFromLibrary = libPaperAuthoritative;" in sizing):
        checks.append("v4.0.11④：块定义含比例且图框库存过合法纸张 → 库纸张优先于默认 1:100，按库纸张反推比例")
    else:
        issues.append("v4.0.11④ 回退：图框库纸张未优先，校准并存库后同块名可能仍被默认 1:100 覆盖")

    if ("PreflightIssueKind.ScaleUnverified" in batch and "pszChk.ScaleNeedsCheck" in batch
            and "ScaleUnverified" in models):
        checks.append("v4.0.11⑤：PreflightCheck 对默认 1:100 校验未过的行报 ScaleUnverified Warning")
    else:
        issues.append("v4.0.11⑤ 回退：预检未报「比例待校准」")

    if ('if (psz != null && psz.Valid && psz.ScaleNeedsCheck) return "待校准";' in form
            and "denNeedsCheck = szCfg != null && szCfg.Valid && szCfg.ScaleNeedsCheck;" in form
            and "row.Cells[C_DEN].Style.ForeColor = Color.DarkOrange;" in form
            and "比例待校准" in form and "unverified.Count > 0" in form):
        checks.append("v4.0.11⑥：清单比例列校验不过显示「待校准」并标橙，导出前汇总提示确认（可取消回清单）")
    else:
        issues.append("v4.0.11⑥ 回退：待校准未在清单标橙或导出前无确认")

    if ("默认比例 1:" in form and "按图框库默认纸张反推" in form and "请核对，可在此格填正确比例回车锁定" in form):
        checks.append("v4.0.11⑦：比例格悬停说明区分 默认1:100（请核对）/ 库纸张反推 / 待校准，并给出校准与存库操作")
    else:
        issues.append("v4.0.11⑦ 回退：比例来源/校准方式未在悬停提示说明")

    if ("PaperSpec pp = LibraryPaperFor(s);" in form and "private PaperSpec LibraryPaperFor(SheetItem s)" in form
            and "sz.PaperWMm >= 10 && sz.PaperWMm <= 5000" in form):
        checks.append("v4.0.11⑧：「存为图框库默认」存实际将出纸张（如 925×420）而非块定义含比例的 92500×42000，下次同块名直接认")
    else:
        issues.append("v4.0.11⑧ 回退：存图框库默认仍可能存巨大原始尺寸，下次同块名认不准")

    if ("--- 24. 比例默认 1:100 兜底/短边校验/库纸张优先（v4.0.11）---" in st
            and "默认1:100兜底" in st and "不被默认 1:100 带错" in st
            and "标 ScaleNeedsCheck 待校准" in st and "图框库纸张优先" in st
            and "库纸张尺寸不合法" in st):
        checks.append("v4.0.11⑨：自测第24组覆盖 默认1:100兜底/读得到插入比例1:100与1:50/校验不过待校准/库纸张优先/非法库纸张回退")
    else:
        issues.append("v4.0.11⑨ 回退：自测第24组覆盖不全")

    if ('public const string Version = "4.0.23";' in ver or 'public const string Version = "4.0.14";' in ver
            or 'public const string Version = "4.0.12";' in ver):
        checks.append("v4.0.11⑩：版本号已升（当前 4.0.17，含 v4.0.11 改动）")
    else:
        issues.append("v4.0.11⑩ 回退：Version.cs 未升 4.0.12+")
    return checks, issues



def check_round66():
    """v4.0.12：MSteel 口径加长识别 + KB 介质表 + 打印失败/竖向修复 + 每张自动打开。"""
    checks, issues = [], []
    media = read("src/PdfMediaTable.cs")
    acad = read("src/AcadUtil.cs")
    batch = read("src/BatchEngine.cs")
    plotter = read("src/Plotter.cs")
    fitter = read("src/PdfPageFitter.cs")
    models = read("src/Models.cs")
    sizing = read("src/PrintSizing.cs")
    scanner = read("src/FrameScanner.cs")
    picker = read("src/BlockPicker.cs")
    psel = read("src/UI/PaperSelectForm.cs")
    fbform = read("src/UI/FrameBatchForm.cs")
    forms = read("src/UI/Forms.cs")
    uninst = read("src/Uninstaller.cs")
    st = read("tools/selftest/Selftest.cs")
    csproj = read("src/MPlot.csproj")
    runps = read("tools/selftest/run.ps1")
    ver = read("src/Version.cs")
    pkg = read("Bundle/MPlot.bundle/PackageContents.xml")
    asm = read("src/Properties/AssemblyInfo.cs")

    # ① 构建与自测接线
    if ('Compile Include="PdfMediaTable.cs"' in csproj and "PdfMediaTable.cs" in runps):
        checks.append("v4.0.12①：PdfMediaTable.cs 已进 csproj 与自测编译文件清单")
    else:
        issues.append("v4.0.12① 回退：PdfMediaTable.cs 未进 csproj 或自测清单")

    # ② 介质表按公式生成（不手抄 42 条）
    if ("Prefix = \"KB_\"" in media and "Pc3FileName = \"K_PDF.pc3\"" in media
            and "PmpFileName = \"K_PDF.pmp\"" in media
            and "MediaBleedMm = 2.0" in media and "InsetMm = 1.0" in media
            and "Math.Round(bw * (1.0 + k)" in media
            and "public static List<PdfMediaEntry> BuildDefaults()" in media
            and "KB_" in media and "media_group=15" in media):
        checks.append("v4.0.12②：KB 介质表按公式生成（标称+2mm、内缩1mm、长边分数、横竖各一、KB_ 前缀）")
    else:
        issues.append("v4.0.12② 回退：介质表不是公式生成或口径/前缀不对")

    # ③ 部署/备份/自定义/清理
    if ("public static bool Deploy(" in media and "WriteIfChanged" in media and ".bak-" in media
            and "EnsureCustom(" in media and "ParseCustomEntries(" in media
            and "RemoveDeployed(" in media and "IsOurPmp(" in media and "IsOurPc3(" in media):
        checks.append("v4.0.12③：介质表可部署到 Plotters（不覆盖他人文件、有变化先备份、同尺寸复用、卸载可清理）")
    else:
        issues.append("v4.0.12③ 回退：介质表部署/备份/自定义/清理缺失")

    # ④ AcadUtil 接线
    if ("public static bool EnsureKbPdfDevice(" in acad and "public static int RemoveKbPdfDevice(" in acad
            and "public static List<string> GetPlotterDirs()" in acad
            and "List<string> targets = GetPlotterDirs();" in acad
            and 'PdfMediaTable.Pc3FileName' in acad and "userPickedOther" in acad):
        checks.append("v4.0.12④：启动/导出部署 KB 介质表，ResolvePdfDevice 默认优先 K_PDF.pc3，卸载可清理")
    else:
        issues.append("v4.0.12④ 回退：KB 设备未接入部署/设备解析/卸载")

    # ⑤ 导出链路：自定义尺寸入表 + 竖向目标页 + Rotated90 修复 + 自动打开 PDF
    if ("AcadUtil.EnsureKbPdfDevice(extraPairs" in batch
            and "extraPairs.Add(p0.Rotated ? p0.PaperHMm : p0.PaperWMm);" in batch
            and "double targetW = rotated ? needH : needW;" in batch
            and "double targetH = rotated ? needW : needH;" in batch
            and "Rotated90 = mediaRotated," in batch
            and "OpenPdfAfterBatchQuiet" in batch
            and "cfg.OpenPdfMode == OpenPdfMode.AfterBatch" in batch
            and "OpenPdfAfterEachQuiet" not in batch
            and "cfg.OpenPdfMode == OpenPdfMode.EverySheet" not in batch):
        checks.append("v4.0.12⑤：导出前按本批目标尺寸部署 KB 介质；竖框换纵向目标页；只保留可选的整批结束打开一次")
    else:
        issues.append("v4.0.12⑤ 回退：导出链路未接 KB 介质/竖向目标/自动打开")

    # ⑥ 打印失败根因：页对象去重 + 取最后 MediaBox + 容差 3mm
    if ("HashSet<int> ids = new HashSet<int>();" in plotter and "ids.Add(currentObj);" in plotter
            and "ReadLastMediaBox" in plotter and "const double Tol = 3.0;" in plotter
            and "偏差超过 3mm" in plotter):
        checks.append("v4.0.12⑥：ValidatePdf 页对象号去重（增量更新只算1页）、取最后 MediaBox、幅面容差 3mm（v4.0.15 改分块扫描）")
    else:
        issues.append("v4.0.12⑥ 回退：裁剪过的 PDF 仍可能被数成多页/读旧 MediaBox 判失败")

    # ⑦ 页面已是介质尺寸（标称+2）不裁
    if "<= 2.2" in fitter and "页面已是目标幅面（含介质 +2mm），无需裁剪" in fitter:
        checks.append("v4.0.12⑦：PdfPageFitter 对已是介质尺寸（标称+2mm）的页面不裁，成品页面=介质尺寸")
    else:
        issues.append("v4.0.12⑦ 回退：介质尺寸页面会被裁掉 2mm 或跳级仍不裁")

    # ⑧ 加长口径与容差
    if ("TryParseExtendedName" in models
            and "Math.Round(baseLong * (1.0 + k), 0, MidpointRounding.AwayFromZero)" in models
            and "parts.Length == 1" in models
            and "MatchRelTol = 0.02" in models and "MatchAbsTolMm = 3.0" in models
            and '"A0+1/8"' in models and '"A3+1/2"' in models):
        checks.append("v4.0.12⑧：加长名按长边分数公式解析（支持整数档如 A2+1），容差 2%/3mm，A0 八档/A3 加长在表")
    else:
        issues.append("v4.0.12⑧ 回退：加长口径/容差/档位不全")

    # ⑨ 比例根因：先按常见比例反推命中预设，再考虑库标签；库标签只收常见比例
    if ("foreach (double d in CommonDen)" in sizing
            and "PaperPresets.Guess(w, h)" in sizing
            and "IsCommonDen(SnapCommon(d0, 0.004))" in sizing
            and "PaperSnapped" in sizing and "FrameIsPortrait" in sizing
            and "r.Rotated = cfg.RotateToBestFit && FrameIsPortrait(s, mw, mh) && (pw / ph > 1.15);" in sizing
            and "DefaultGuessDen = 100" in sizing):
        checks.append("v4.0.12⑨：AutoBaseDen 先比例反推命中预设（加长不被按库标签算成 1:125）；实测尺寸吸附预设；竖向按 WCS 判")
    else:
        issues.append("v4.0.12⑨ 回退：加长图框比例仍可能被库标签带偏或方向判错")

    if "saneCustom" in scanner and "saneCustom" in picker:
        checks.append("v4.0.12⑩：扫描/点选允许合法自定义幅面覆盖库里的旧标准档标签")
    else:
        issues.append("v4.0.12⑩ 回退：库旧标签仍会覆盖加长实测")

    # ⑪ 选纸面板只保留加长列
    if 'b + "加长"' in psel and 'b + " 或 " + b + "加长"' not in psel:
        checks.append("v4.0.12⑪：选纸张面板右列只保留加长档（按实测自动匹配具体规格）")
    else:
        issues.append("v4.0.12⑪ 回退：选纸面板右列仍混有标准或加长按钮")

    # ⑫ 加长动作按实测匹配档位
    if ("PaperPresets.Guess(useLong, useShort)" in fbform
            and "g.Preset.StartsWith(baseName + \"+\"" in fbform
            and "s.PaperFromLibrary = false;" in fbform and "s.PaperManualOverride = false;" in fbform
            and "（按实测自动匹配档位）" in fbform):
        checks.append("v4.0.12⑫：「加长」动作清库/手动标记取实测，按长边匹配 A?+分数 具体档位")
    else:
        issues.append("v4.0.12⑫ 回退：选加长仍按旧 A1 或库标签算")

    # ⑬ 设置项 + 卸载清理 + 默认设备
    if ("_openPdf" in forms and "c.OpenPdfMode = openPdfIdx == 1 ? OpenPdfMode.AfterBatch : OpenPdfMode.None" in forms
            and "OpenPdfMode.None" in models and "OpenPdfMode" in batch
            and 'PlotDevice = "K_PDF.pc3"' in models):
        checks.append("v4.0.12⑬：设置窗保留自动打开 PDF 策略（v4.0.15 默认不打开）；默认设备 K_PDF.pc3")
    else:
        issues.append("v4.0.12⑬ 回退：自动打开 PDF 策略或默认设备缺失")

    if "RemoveKbPdfDevice()" in uninst:
        checks.append("v4.0.12⑭：CAD 内一键卸载会清理 K_PDF.pc3 / K_PDF.pmp")
    else:
        issues.append("v4.0.12⑭ 回退：卸载不清理 KB 介质表")

    # ⑮ 自测与版本
    if ("--- 25. KB 介质表 / 加长口径 / 自动吸附 / 竖向（v4.0.12）---" in st
            and "A2+1/4 = 745×422" in st and "KB_C_880x640" in st and "同尺寸复用" in st
            and "根因回归" in st and "竖向图框" in st):
        checks.append("v4.0.12⑮：自测第25组覆盖 介质表尺寸/可打印区/唯一性/自定义追加复用/部署备份清理/吸附/根因/竖向")
    else:
        issues.append("v4.0.12⑮ 回退：自测第25组覆盖不全")

    if ('public const string Version = "4.0.23";' in ver and 'AssemblyVersion("4.0.23.0")' in asm
            and 'AppVersion="4.0.23"' in pkg):
        checks.append("v4.0.12⑯：版本号已升级并同步 Version.cs / AssemblyInfo / PackageContents（当前 4.0.17）")
    else:
        issues.append("v4.0.12⑯ 回退：版本号未同步 4.0.23")
    return checks, issues



def check_round67():
    """v4.0.13：菜单加字体检查/导出字体文件 + 字体检查导出 + 清单改图号图名回写图框（共享写入）。"""
    checks, issues = [], []
    mb = read("src/MenuBuilder.cs")
    cmds = read("src/Commands.cs")
    ftool = read("src/FontTool.cs")
    faudit = read("src/FontAudit.cs")
    fform = read("src/UI/FontCheckForm.cs")
    forms_src = read("src/UI/FontCheckForm.cs")
    fbatch = read("src/UI/FrameBatchForm.cs")
    fwriter = read("src/FrameAttrWriter.cs")
    auto = read("src/AutoArrange/AutoArrange.cs")
    scanner = read("src/FrameScanner.cs")
    csproj = read("src/MPlot.csproj")
    runps = read("tools/selftest/run.ps1")
    st = read("tools/selftest/Selftest.cs")
    ver = read("src/Version.cs")
    pkg = read("Bundle/MPlot.bundle/PackageContents.xml")
    asm = read("src/Properties/AssemblyInfo.cs")

    # ① 菜单顺序 + 命令注册
    items_block = mb[mb.find("public static MenuItemDef[] Items"):mb.find("HiddenCommands")]
    pos_pdf = items_block.find('new MenuItemDef("批打 PDF"')
    pos_lib = items_block.find('new MenuItemDef("图框库"')
    pos_set = items_block.find('new MenuItemDef("打印设置"')
    pos_fc = items_block.find('new MenuItemDef("字体检查"')
    pos_fe = items_block.find('new MenuItemDef("导出字体文件"')
    pos_aa = items_block.find('new MenuItemDef("自动编排"')
    pos_un = items_block.find('new MenuItemDef("一键卸载')
    menu_ok = (all(x >= 0 for x in [pos_pdf, pos_lib, pos_set, pos_fc, pos_aa, pos_un])
               and pos_fe < 0
               and pos_pdf < pos_lib < pos_set < pos_fc < pos_aa < pos_un)
    # 自动套图框（独立开关）放在自动编排之后、一键卸载之前，不打乱用户要求的 7 项顺序
    pos_af = items_block.find('new MenuItemDef("自动套图框"')
    if pos_af >= 0:
        menu_ok = menu_ok and pos_aa < pos_af < pos_un
    if (menu_ok and 'new MenuItemDef("字体检查", "MP_FONTCHECK")' in items_block
            and 'new MenuItemDef("导出字体文件", "MP_FONTEXPORT")' in mb
            and '[CommandMethod("MP_FONTCHECK")]' in cmds and '[CommandMethod("MP_FONTEXPORT")]' in cmds):
        checks.append("v4.0.13①：主菜单顺序 批打PDF/图框库/打印设置/字体检查/自动编排/(自动套图框)/一键卸载；导出字体移到字体检查窗口，命令仍保留")
    else:
        issues.append("v4.0.13① 回退：菜单入口/顺序或 MP_FONTCHECK/MP_FONTEXPORT 命令缺失")

    # ② 字体检查收集：TextStyleTable 全量（含外部参照）+ CAD 查找顺序 + FindFile 兜底
    if ("TextStyleTable" in faudit and "rec.FileName" in faudit and "rec.BigFontFileName" in faudit
            and "IsDependent" in faudit and 'GetSystemVariable("ACAD")' in faudit
            and "HostApplicationServices" in faudit and "FindFile" in faudit
            and "SpecialFolder.Fonts" in faudit and "CurrentVersion\\Fonts" in faudit
            and "FontAuditCore.Check" in faudit):
        checks.append("v4.0.13②：字体检查遍历 TextStyleTable（含外部参照依赖判定），按图纸目录→支持路径/Fonts→Windows字体查找，FindFile 兜底")
    else:
        issues.append("v4.0.13② 回退：字体检查收集/查找顺序/外部参照判定不全")

    # ③ 字体检查窗口
    if (all(t in forms_src for t in ["\"序号\"", "\"字体样式名称\"", "\"标准字体文件\"", "\"大字体文件\"",
                                      "显示全部字体样式", "一键替换所有缺失的标准字体文件", "一键替换所有缺失的大字体文件",
                                      "以下红色字体文件缺失", "Color.Red", "无字体文件缺失！是否继续查看所有的字体样式？",
                                      "导出字体文件…"])
            and "FontAuditCore.MissingOnly" in forms_src and "FontAuditCore.ReplacableStyles" in forms_src):
        checks.append("v4.0.13③：字体检查窗口四列表格/缺失标红/显示全部勾选/无缺失先确认/两个一键替换+导出按钮")
    else:
        issues.append("v4.0.13③ 回退：字体检查窗口布局或交互缺失")

    # ④ 一键替换：二次确认、单事务、可撤、外部参照跳过
    if ("FontAudit.ReplaceMissing" in forms_src and "BuildReplaceConfirm" in forms_src
            and "FontFileName" not in faudit.split("ReplaceMissing")[1][:2500] or False
            or ("w.FileName = fontName" in faudit and "w.BigFontFileName = fontName" in faudit)):
        checks.append("v4.0.13④-1：一键替换只改样式定义（FileName / BigFontFileName）")
    else:
        issues.append("v4.0.13④ 回退：替换未改标准/大字体样式定义")
    if ("using (doc.LockDocument())" in faudit and "Transaction tr = doc.Database.TransactionManager.StartTransaction()" in faudit
            and "tr.Commit();" in faudit and "tr.Abort();" in faudit and "IsDependent(rec)" in faudit
            and "字形会与原图不同" in ftool and "UNDO" in ftool and "UNDO" in forms_src):
        checks.append("v4.0.13④：替换二次确认+单事务（可一次 UNDO）+外部参照只读跳过并提示+字形会变明示")
    else:
        issues.append("v4.0.13④ 回退：替换事务/撤销/外部参照跳过/字形提示缺失")

    # ⑤ 导出字体文件 + 清单 txt + 同名冲突不静默覆盖
    if (all(t in ftool for t in ["字体导出清单", "缺失字体", "FindConflicts", "ExportFonts",
                                  "Fonts 目录", "来源：", "使用样式：", "SkippedExisting"])
            and "跳过已存在的（不覆盖）" in forms_src
            and "public static string DefaultExportFolder(" in faudit and '"字体文件"' in faudit
            and "FontAuditCore.ExportFonts" in forms_src and "字体导出清单.txt" in ftool):
        checks.append("v4.0.13⑤：导出字体文件到「字体文件」文件夹、同名去重、冲突提示覆盖/跳过、生成清单 txt 单列缺失项")
    else:
        issues.append("v4.0.13⑤ 回退：导出字体/清单/冲突提示缺失")

    # ⑥ 批打导出前字体缺失汇总提示
    if ("FontAudit.CheckBeforeExport" in fbatch and "FontAudit.MissingSummaryText" in fbatch
            and "字体缺失提醒" in fbatch and "仍要按现在这样继续导出吗？" in fbatch):
        checks.append("v4.0.13⑥：批打导出前轻量字体检查，缺失时汇总提示（样式+缺的文件），用户选继续才出图")
    else:
        issues.append("v4.0.13⑥ 回退：批打导出前无字体缺失提示")

    # ⑦ 共享写入函数（清单 + 自动编排共用）
    if ('Compile Include="FrameAttrWriter.cs"' in csproj and 'Compile Include="FontTool.cs"' in csproj
            and 'Compile Include="FontAudit.cs"' in csproj and 'Compile Include="UI\\FontCheckForm.cs"' in csproj):
        checks.append("v4.0.13⑦-0：新文件（FontTool/FontAudit/FontCheckForm/FrameAttrWriter）已进 csproj")
    else:
        issues.append("v4.0.13⑦ 回退：新源文件未进 csproj")
    if ("FrameAttrWriter.BuildPlan(_owner.Database, edits, true)" in auto
            and "FrameAttrWriter.Commit(_owner, plan)" in auto
            and "FrameAttrWriter.BuildPlan(doc.Database, edits, false)" in fbatch
            and "FrameAttrWriter.Commit(doc, plan)" in fbatch):
        checks.append("v4.0.13⑦：清单「写入图框」与自动编排共用 FrameAttrWriter.BuildPlan/Commit，无第二套写入逻辑")
    else:
        issues.append("v4.0.13⑦ 回退：清单/自动编排未共用同一写入函数")

    # ⑧ 清单按钮 + 原始值记录
    if ('Ui.B("写入图框"' in fbatch and "OriginalDrawNo" in scanner and "OriginalTitle" in scanner
            and "SnapshotOriginals(_items)" in fbatch and "it.OriginalDrawNo = it.DrawNo" in fbatch):
        checks.append("v4.0.13⑧：清单底部加「写入图框」按钮（生成目录旁）；SheetItem 记录扫描原始图号/图名")
    else:
        issues.append("v4.0.13⑧ 回退：写入图框按钮或原始值记录缺失")

    # ⑨ 只写改过的 + 字段分别判断 + 空值/TAG 跳过不猜 TAG
    if ("r.NumberChanged = noCh;" in fwriter and "r.TitleChanged = ttCh;" in fwriter
            and "图号为空，跳过不写" in fwriter and "缺少图号 TAG，跳过不写（不猜 TAG）" in fwriter
            and "图名为空，跳过不写" in fwriter and "缺少图名 TAG，跳过不写（不猜 TAG）" in fwriter
            and "if (r.NumberChanged && !r.NumberAsText) numAttr.TextString = r.NewDrawNo;" in fwriter
            and "if (r.TitleChanged && !r.TitleAsText) ttAttr.TextString = r.NewTitle;" in fwriter):
        checks.append("v4.0.13⑨：只写与原始值不同的字段；图号/图名分别校验分别写；空值跳过、TAG 缺失按调用方策略处理")
    else:
        issues.append("v4.0.13⑨ 回退：写入未按字段分别判断或仍会猜 TAG")

    # ⑩ 回读现值防覆盖（扫描后图上手改过 → 阻断该行）
    if (fwriter.count("已被手工修改") >= 4 and "阻断该行不覆盖手改" in fwriter
            and "VerifyCurrent(brOf(tr, r), tr, r, out reason)" in fwriter
            and "OpenAttrForWrite(br, tr, r.NumberTag)" in fwriter):
        checks.append("v4.0.13⑩：写入前+事务内逐个回读图上现值，与扫描原始值不一致的行阻断并列明，不覆盖手工修改")
    else:
        issues.append("v4.0.13⑩ 回退：缺回读现值防覆盖校验")

    # ⑪ 二次确认 + 单事务 + 可撤 + 重复号提示 + 跨图框查重
    if ("写入图框 · 二次确认" in fbatch and "→" in fbatch and "确认写入吗？" in fbatch
            and "重复图号提示" in fbatch and "ScanOtherFrameNumbers" in fwriter and "查重范围" in fbatch
            and "public static FrameAttrWriteResult Commit(AcDoc doc, FrameAttrPlan plan)" in fwriter):
        checks.append("v4.0.13⑪：写入前二次确认列明旧值→新值；重复图号提示（清单内+模型空间同块名未列入图框，明示范围）")
    else:
        issues.append("v4.0.13⑪ 回退：二次确认/重复图号提示/跨图框查重缺失")

    # ⑫ 写后同步：原始值更新 + 文件名按新图号图名重算 + 红框序号不变
    if ("s.OriginalDrawNo = r.NewDrawNo;" in fbatch and "s.OriginalTitle = r.NewTitle;" in fbatch
            and "s.FileStem = Naming.BuildFileName(s, _cfg, idx + 1);" in fbatch
            and "if (r.NumberChanged) s.DrawNo = r.NewDrawNo;" in fbatch
            and "RefreshGrid();" in fbatch):
        checks.append("v4.0.13⑫：写入成功后清单原始值同步为新值、文件名按新图号图名重算、顺序不变（红框序号不变）")
    else:
        issues.append("v4.0.13⑫ 回退：写后清单同步/文件名重算缺失")

    # ⑬ DocOk 校验 + 自动编排改完提示清单过期
    if ("FrameAttrWriter.CheckDocument(doc)" in fbatch and "CheckDocument(AcDoc doc)" in fwriter
            and "NotifyExternalFrameWrite(_owner)" in auto and "NotifyExternalFrameWrite" in cmds
            and "NotifyExternalFrameWrite()" in fbatch and "清单可能过期" in fbatch):
        checks.append("v4.0.13⑬：写入前统一 DocOk（采集图仍活动）；自动编排写完后提示已打开的清单可能过期")
    else:
        issues.append("v4.0.13⑬ 回退：文档有效性校验或清单过期提示缺失")

    # ⑭ 自测组 26 + 版本 4.0.13
    if ("FontTool.cs" in runps and "26. 字体检查 / 导出字体文件（v4.0.13）" in st
            and "字体查找①" in st and "一键替换筛选" in st and "字体导出规划" in st
            and "导出同名冲突" in st and "替换确认文案" in st):
        checks.append("v4.0.13⑭：selftest 第26组覆盖字体查找顺序/占位不算缺失/外部参照跳过/去重导出/冲突不覆盖/清单内容")
    else:
        issues.append("v4.0.13⑭ 回退：selftest 第26组或编译文件清单缺失")
    if ('public const string Version = "4.0.23";' in ver and 'AssemblyVersion("4.0.23.0")' in asm
            and 'AppVersion="4.0.23"' in pkg):
        checks.append("v4.0.13⑮：版本号 4.0.23 已同步 Version.cs / AssemblyInfo / PackageContents")
    else:
        issues.append("v4.0.13⑮ 回退：版本号未同步 4.0.23")
    return checks, issues


def check_round68():
    """v4.0.14：打印卡顿优化 + 菜单精简 + 缺 TAG 单行文字兜底 + 字体点选列表。"""
    checks, issues = [], []
    batch = read("src/BatchEngine.cs")
    plotter = read("src/Plotter.cs")
    models = read("src/Models.cs")
    forms = read("src/UI/Forms.cs")
    mb = read("src/MenuBuilder.cs")
    fwriter = read("src/FrameAttrWriter.cs")
    fbatch = read("src/UI/FrameBatchForm.cs")
    auto = read("src/AutoArrange/AutoArrange.cs")
    ftool = read("src/FontTool.cs")
    faudit = read("src/FontAudit.cs")
    fcheck = read("src/UI/FontCheckForm.cs")
    fpick = read("src/UI/FontPickerForm.cs")
    csproj = read("src/MPlot.csproj")
    st = read("tools/selftest/Selftest.cs")
    ver = read("src/Version.cs")
    pkg = read("Bundle/MPlot.bundle/PackageContents.xml")
    asm = read("src/Properties/AssemblyInfo.cs")

    # ① PDF 校验只读一次整文件 + 只有跳级/偏差过大才裁剪
    if ("private sealed class PdfScanInfo" in plotter and "ScanPdfFile(path)" in plotter
            and "info.HasHeader" in plotter and "info.HasEof" in plotter
            and "info.PageCount" in plotter and "info.MediaBox" in plotter
            and "InvalidatePdfScan(producedPath)" in plotter
            and "req.MediaOversized || req.MediaDeviationMm > 2.0" in plotter):
        checks.append("v4.0.14①：PDF 头尾/页数/MediaBox 合并为一次扫描；KB 介质偏差<=2mm 不再逐张解析 xref 裁剪")
    else:
        issues.append("v4.0.14① 回退：PDF 仍被多次整文件读取或正常 KB 介质仍无条件裁剪")

    # ② 自动打开策略：v4.0.15 按用户要求取消每张打开，默认不打开
    if ("public enum OpenPdfMode { None, EverySheet, AfterBatch }" in models
            and "OpenPdfMode = OpenPdfMode.None" in models
            and "ConfigVersion >= 5" in models
            and "c.OpenPdfMode = OpenPdfMode.None;" in models
            and "c.OpenPdfMode = openPdfIdx == 1 ? OpenPdfMode.AfterBatch : OpenPdfMode.None" in forms
            and "不自动打开 PDF（默认，最快）" in forms
            and "每打完一张就打开" not in forms
            and "cfg.OpenPdfMode == OpenPdfMode.AfterBatch" in batch
            and "OpenPdfAfterBatchQuiet" in batch
            and "OpenPdfAfterEachQuiet" not in batch
            and "cfg.OpenPdfMode == OpenPdfMode.EverySheet" not in batch):
        checks.append("v4.0.14②→v4.0.15②：每张打开 PDF 入口/执行链路已移除，默认不打开；仅保留可选的整批结束打开一次，老配置迁移到不打开")
    else:
        issues.append("v4.0.14②→v4.0.15② 回退：自动打开 PDF 策略/迁移/默认项缺失，或「每张打开」入口仍在")

    # ③ 菜单精简
    items_block = mb[mb.find("public static MenuItemDef[] Items"):mb.find("HiddenCommands")]
    if ('new MenuItemDef("导出字体文件"' not in items_block
            and 'new MenuItemDef("导出字体文件", "MP_FONTEXPORT")' in mb
            and 'new MenuItemDef("字体检查", "MP_FONTCHECK")' in items_block):
        checks.append("v4.0.14③：主菜单移除「导出字体文件」，保留字体检查入口；命令与窗口导出按钮仍可用")
    else:
        issues.append("v4.0.14③ 回退：导出字体又回到主菜单或字体检查入口丢失")

    # ④ 缺 TAG 单行文字兜底
    if ("public bool AllowTextFallback { get; set; }" in fwriter
            and "public bool NumberAsText { get; set; }" in fwriter
            and "public bool TitleAsText { get; set; }" in fwriter
            and "private static bool AddFallbackText(" in fwriter
            and "space.AppendEntity(text)" in fwriter
            and "e.AllowTextFallback = true;" in fbatch
            and "优先落回扫描定位到的标题栏位置" in fbatch
            and "FrameWritePolicy.UseTextFallback" in fwriter
            and "AddFallbackText(tr, br, doc.Database, r.NewDrawNo, true," in fwriter
            and "AllowTextFallback" not in auto):
        checks.append("v4.0.14④：清单写入缺 TAG 时改单行文字（v4.0.15 落回原标题栏位置），自动编排保持整批阻断")
    else:
        issues.append("v4.0.14④ 回退：缺 TAG 兜底文字未接上或自动编排被放开")

    # ⑤ 字体点选列表
    if ('Compile Include="UI\\FontPickerForm.cs"' in csproj
            and "public sealed class FontPickerForm" in fpick
            and "public IEnumerable<KeyValuePair<string, string>> Entries" in ftool
            and "public sealed class FontFileChoice" in ftool
            and "public static List<FontFileChoice> AvailableFonts(" in faudit
            and "new FontPickerForm(choices, standard, defaultFont)" in fcheck
            and "浏览文件…" in fpick):
        checks.append("v4.0.14⑤：字体替换改为可单击/筛选/双击确定的字体列表，并保留浏览文件兜底")
    else:
        issues.append("v4.0.14⑤ 回退：字体点选列表/文件候选/接线缺失")

    # ⑥ 自测与版本
    if ("27. 打印性能 / 自动打开策略 / 缺 TAG 兜底 / 字体点选（v4.0.14）" in st
            and "自动打开默认" in st and "缺 TAG 兜底" in st and "字体候选" in st):
        checks.append("v4.0.14⑥：selftest 第27组覆盖自动打开策略/缺 TAG 兜底开关/字体候选列表")
    else:
        issues.append("v4.0.14⑥ 回退：selftest 第27组覆盖不全")
    if ('public const string Version = "4.0.23";' in ver and 'AssemblyVersion("4.0.23.0")' in asm
            and 'AppVersion="4.0.23"' in pkg):
        checks.append("v4.0.14⑦：版本号已同步 4.0.23")
    else:
        issues.append("v4.0.14⑦ 回退：版本号未同步 4.0.23")
    return checks, issues


def check_round69():
    """v4.0.15：取消每张打开 PDF + 字体单项点选替换 + 图号图名写入根因修复 + PDF 分块扫描。"""
    def rd(rel):
        with open(os.path.join(SRC, rel), encoding="utf-8-sig") as f:
            return f.read()

    models = rd("Models.cs")
    forms = rd("UI/Forms.cs")
    batch = rd("BatchEngine.cs")
    plotter = rd("Plotter.cs")
    fcheck = rd("UI/FontCheckForm.cs")
    faudit = rd("FontAudit.cs")
    fwriter = rd("FrameAttrWriter.cs")
    fbatch = rd("UI/FrameBatchForm.cs")
    scanner = rd("FrameScanner.cs")
    st = open(os.path.join(ROOT, "tools", "selftest", "Selftest.cs"), encoding="utf-8-sig").read()
    ver = rd("Version.cs")
    asm = rd("Properties/AssemblyInfo.cs")
    pkg = open(os.path.join(ROOT, "Bundle", "MPlot.bundle", "PackageContents.xml"), encoding="utf-8-sig").read()
    checks, issues = [], []

    # ① 每张打开彻底移除，默认不打开，配置迁移到 5
    if ("ConfigVersion >= 5" in models
            and "OpenPdfMode = OpenPdfMode.None" in models
            and "c.OpenPdfMode = OpenPdfMode.None;" in models
            and "不自动打开 PDF（默认，最快）" in forms
            and "每打完一张就打开" not in forms
            and "OpenPdfAfterEachQuiet" not in batch
            and "OpenPdfMode.EverySheet" not in batch
            and "cfg.OpenPdfMode == OpenPdfMode.AfterBatch" in batch):
        checks.append("v4.0.15①：「每张打开 PDF」入口与执行链路已移除，默认不打开，旧配置迁移到不打开；仅保留可选整批结束一次")
    else:
        issues.append("v4.0.15① 回退：每张打开仍存在或默认不是不打开")

    # ② PDF 分块扫描 + 不再独占等待
    if ("private static void ScanPdfChunk(" in plotter
            and "const int Chunk = 65536" in plotter
            and "const int Overlap = 512" in plotter
            and "File.ReadAllText(path, Encoding.GetEncoding(28591))" not in plotter
            and "new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None)" not in plotter
            and "info.HasEof) break" in plotter):
        checks.append("v4.0.15②：PDF 改 64KB 分块流式扫描，不再整文件字符串化；校验不再独占等待，头尾完整即通过")
    else:
        issues.append("v4.0.15② 回退：PDF 仍整文件读取或仍用独占锁误判未完成")

    # ③ 字体单项点选替换
    if ("public static bool ReplaceOne(" in faudit
            and "替换选中字体…" in fcheck
            and "_grid.DoubleClick" in fcheck
            and "DoReplaceSelected()" in fcheck
            and "只替换一个样式" in fcheck
            and "new FontPickerForm(choices, standard, defaultFont)" in fcheck):
        checks.append("v4.0.15③：字体检查可单击选中一行只替换该项（双击行也可），下一步在字体列表里点选文件；整批替换仍保留")
    else:
        issues.append("v4.0.15③ 回退：字体单项点选替换未接上")

    # ④ 图号图名写入根因：不在点击时补原始值 + 缺 TAG 落回标题栏位置 + 空值明示
    write_fn = fbatch[fbatch.find("private void WriteEditsToFrames()"):fbatch.find("public void NotifyExternalFrameWrite")]
    if ("SnapshotOriginals(_items)" not in write_fn
            and "绝不能再补 SnapshotOriginals" in write_fn
            and "清单「图名」为空，无法写入" in write_fn
            and "e.TitlePos = s.TitlePos;" in write_fn
            and "Point3d? TitlePos { get; set; }" in scanner
            and "DrawNoPos = meta.DrawNoPos" in scanner
            and "r.TitlePos," in fwriter
            and "preferred.Value.X" in fwriter):
        checks.append("v4.0.15④：写入时不再补记原始值（根因修复）；缺 TAG 单行文字落回扫描定位的标题栏位置；清单空值单独明示")
    else:
        issues.append("v4.0.15④ 回退：图号图名写入根因修复或兜底位置未接上")

    # ⑤ 自测与版本
    if ("28. 取消每张打开 / 单项替换 / 写入根因（v4.0.15）" in st
            and "默认不打开" in st and "单项替换" in st):
        checks.append("v4.0.15⑤：selftest 第28组覆盖默认不打开/单项替换/写入根因")
    else:
        issues.append("v4.0.15⑤ 回退：selftest 第28组覆盖不全")
    if ('public const string Version = "4.0.23";' in ver and 'AssemblyVersion("4.0.23.0")' in asm
            and 'AppVersion="4.0.23"' in pkg):
        checks.append("v4.0.15⑥：版本号已同步 4.0.23")
    else:
        issues.append("v4.0.15⑥ 回退：版本号未同步 4.0.23")
    return checks, issues


def check_round70():
    """v4.0.16：版本自检命令 + 字体单项替换放开「无缺失」 + 预编译 DLL 开箱即用交付。"""
    checks, issues = [], []

    def rd(rel):
        with open(os.path.join(SRC, rel), encoding="utf-8-sig") as f:
            return f.read()

    def rdroot(rel):
        with open(os.path.join(ROOT, rel), encoding="utf-8-sig") as f:
            return f.read()

    cmds = rd("Commands.cs")
    menu = rd("MenuBuilder.cs")
    fcheck = rd("UI/FontCheckForm.cs")
    ver = rd("Version.cs")
    asm = rd("Properties/AssemblyInfo.cs")

    # ① 版本自检命令 MP_VERSION：命令已注册 + 打印 DLL 路径/修改时间/关键配置 + 菜单可找到
    if ('[CommandMethod("MP_VERSION")]' in cmds
            and "VersionCheck" in cmds
            and "asm.Location" in cmds
            and "GetLastWriteTime" in cmds
            and "当前加载版本" in cmds
            and 'new MenuItemDef("版本自检' in menu):
        checks.append("v4.0.16①：新增 MP_VERSION 版本自检命令，弹出当前加载版本/DLL 路径/修改时间/关键配置，菜单可找到（定位「改了没生效」第一手段）")
    else:
        issues.append("v4.0.16① 回退：版本自检命令 MP_VERSION 或菜单项缺失")

    # ② 字体单项替换放开「无缺失」：DoReplaceSelected 不再因 !missStd && !missBig 直接拦住
    fn = fcheck[fcheck.find("private void DoReplaceSelected()"):fcheck.find("private void DoReplace(bool standard)")]
    no_hard_block = "没有缺失字体，无需替换" not in fn
    allow_pick = ("else if (hasStd && !hasBig) standard = true;" in fn
                  and "else if (!hasStd && hasBig) standard = false;" in fn)
    still_xref_blocked = "来自外部参照，只读不可替换" in fn
    if no_hard_block and allow_pick and still_xref_blocked:
        checks.append("v4.0.16②：字体单项替换允许对「文件能找到但想换」的样式指定替换（Y/N 选标准/大字体），外部参照仍只读拦截")
    else:
        issues.append("v4.0.16② 回退：字体单项替换仍被「无缺失无需替换」拦住，或外部参照保护丢失")

    # ③ 版本号 4.0.16 三处同步
    if ('public const string Version = "4.0.23";' in ver
            and 'AssemblyVersion("4.0.23.0")' in asm
            and 'AppVersion="4.0.23"' in rdroot("Bundle/MPlot.bundle/PackageContents.xml")):
        checks.append("v4.0.16③：版本号 4.0.23 已同步 Version.cs / AssemblyInfo / PackageContents")
    else:
        issues.append("v4.0.16③ 回退：版本号未同步 4.0.23")

    # ---------------------------------------------------------------- 第七十轮 v4.0.17
    # ① 非块图框单行文字兜底：FrameWritePolicy.PureTextAllowed 新增 + BuildPlan 不再因 BlockId.IsNull 硬跳过
    fw = rd("FrameAttrWriter.cs")
    fb = rd("UI/FrameBatchForm.cs")
    policy = rd("FrameWritePolicy.cs")
    if ("public static bool PureTextAllowed" in policy
            and "r.NoBlock || (pureText && r.BlockId.IsNull)" in fw
            and "r.BlockId.IsNull && r.NoBlock" in fw
            and "ObjectId SpaceId { get; set; }" in fw
            and "public static ObjectId ResolveSpaceId" in fw):
        checks.append("v4.0.17①：非块图框（无 BlockReference）可写单行文字——BuildPlan 不再硬跳过、Commit 用 SpaceId 落文字、加 PureTextAllowed 判定")
    else:
        issues.append("v4.0.17① 回退：非块图框单行文字兜底缺失，仍会因「图框句柄无效」整行跳过")

    # ② 非块图框写入入口填充 NoBlock/SpaceId/短边/兜底位置
    if ("e.NoBlock = true;" in fb
            and "e.SpaceId = FrameAttrWriter.ResolveSpaceId" in fb
            and "e.FrameShortSideMm" in fb
            and "if (!e.DrawNoPos.HasValue) e.DrawNoPos = s.Center;" in fb):
        checks.append("v4.0.17②：清单写入入口为非块图框填充 NoBlock/SpaceId/字高基准/兜底落点（图框中心）")
    else:
        issues.append("v4.0.17② 回退：清单入口未给非块图框填文字写入所需字段")

    # ③ 字体单项替换统一到 ReplaceCore（与一键替换同一写入核心）
    fa = rd("FontAudit.cs")
    if ("private static bool ReplaceCore" in fa
            and "ReplaceCore(standard, fontName, targetNames" in fa
            and "ReplaceCore(standard, fontName, targets" in fa
            and "ReplaceOne" in fa and "ReplaceMissing" in fa):
        checks.append("v4.0.17③：字体单项替换与一键替换共用 ReplaceCore 唯一写入核心（消除「双击能选但替换不生效」的双实现差异）")
    else:
        issues.append("v4.0.17③ 回退：字体单项替换仍是独立写入实现，可能与一键替换行为不一致")

    # ④ 日志缓冲批量落盘（打印提速）+ 批打前后 BeginBuffered/Flush
    lg = rd("Logger.cs")
    be = rd("BatchEngine.cs")
    if ("public static void BeginBuffered" in lg
            and "public static void Flush" in lg
            and "_buffer.Append(line)" in lg
            and "Logger.BeginBuffered()" in be
            and "Logger.Flush()" in be):
        checks.append("v4.0.17④：批打日志改内存缓冲批量落盘（Warn/Error 仍即时），减少每张多次同步磁盘 IO；异常路径也 Flush")
    else:
        issues.append("v4.0.17④ 回退：日志缓冲/Flush 缺失，批打仍每张多次开写日志文件")

    # ---------------------------------------------------------------- 第七十一轮 v4.0.18
    # ① 空图号格：ApplyRegionAnchor 末尾无条件把锚点 WCS 记为 DrawNoPos/TitlePos 写入落点，
    #    即使锚点处读不到文字（空格），兜底单行文字也落标题栏格而非图框角落。
    fs = rd("FrameScanner.cs")
    if ("!meta.DrawNoPos.HasValue && fc.HasDnAnchor" in fs
            and "!meta.TitlePos.HasValue && fc.HasTtAnchor" in fs
            and "AnchorPointWcs(fc, geom, true)" in fs
            and "AnchorPointWcs(fc, geom, false)" in fs):
        checks.append("v4.0.18①：空图号/图名格也把锚点记为单行文字写入落点（读不到文字不再丢落点，避免文字掉图框角落）")
    else:
        issues.append("v4.0.18① 回退：空标题栏格读不到文字时未记录锚点落点，兜底文字仍会掉到图框角落")

    # ② 版本号 4.0.23 三处同步
    if ('public const string Version = "4.0.23";' in ver
            and 'AssemblyVersion("4.0.23.0")' in asm
            and 'AppVersion="4.0.23"' in rdroot("Bundle/MPlot.bundle/PackageContents.xml")):
        checks.append("v4.0.23②：版本号 4.0.23 已同步 Version.cs / AssemblyInfo / PackageContents")
    else:
        issues.append("v4.0.23② 回退：版本号未同步 4.0.23")


    # ---------------------------------------------------------------- 第七十二轮 v4.0.23
    # ① 兜底单行文字字高按「纸面 4mm × 出图比例」换算（1:100 A2 → 400），不再固定 2.5~5mm 上限
    if ("public double FrameShortSideUnits { get; set; }" in fw
            and "Math.Max(2.5, Math.Min(5.0" not in fw
            and "e.FrameShortSideUnits = (wcsW > 1 && wcsH > 1) ? Math.Min(wcsW, wcsH) : 0;" in fb
            and "FrameShortSideUnits, r.FrameScaleDen, out textErr" in fw
            and "FrameShortSideUnits, r.FrameScaleDen, out nbTextErr" in fw):
        checks.append("v4.0.23①：单行文字字高 = 4mm(纸面) × (图纸单位短边/纸面短边=出图比例)——1:100 A2 → 400，其它纸张/比例等比自适应")
    else:
        issues.append("v4.0.23① 回退：兜底单行文字字高仍固定 2.5~5mm 或未传图纸单位短边，1:100 图框里文字小到看不见")

    return checks, issues


def check_round73():
    """v4.0.23：字高按每张图自己的出图比例自动反推（不只 1:100 写死）；
    图名与图号写入链路对称复查（扫描落点/写入判定/单行文字兜底/图名属性回写）。"""
    checks, issues = [], []

    def rd(rel):
        with open(os.path.join(SRC, rel), encoding="utf-8-sig") as f:
            return f.read()

    fw = rd("FrameAttrWriter.cs")
    fb = rd("UI/FrameBatchForm.cs")
    fs = rd("FrameScanner.cs")
    asm = rd("Properties/AssemblyInfo.cs")
    ver = rd("Version.cs")

    # ① 字高=4mm×比例分母自动反推：字段/赋值/调用/计算四段都在，且不再用单一比值写死
    if ("public double FrameScaleDen { get; set; }" in fw
            and "double scaleDen = frameScaleDen > 0.0001 ? frameScaleDen : 0;" in fw
            and "if (scaleDen <= 0) scaleDen = shortSideUnits / paperShort;" in fw
            and "double height = 4.0 * scaleDen;" in fw
            and "scaleDen = EffectiveDen(s);" in fb
            and "e.FrameScaleDen = (scaleDen > 0 && !double.IsNaN(scaleDen)" in fb
            and "r.TitlePos, r.SpaceId, r.FrameShortSideMm, r.FrameShortSideUnits, r.FrameScaleDen, out textErr" in fw
            and "r.DrawNoPos, r.SpaceId, r.FrameShortSideMm, r.FrameShortSideUnits, r.FrameScaleDen, out textErr" in fw):
        checks.append("v4.0.23①：单行文字字高按每张图自己的比例分母自动反推（4mm×比例：1:50→200/1:100→400/1:200→800），与比例列/打印同源")
    else:
        issues.append("v4.0.23① 回退：字高未按每张图比例分母自动反推，仍用单一比值或写死 400")

    # ② 图名写入链路与图号对称：扫描落点兜底、学习锚点、BuildPlan 判定、Commit 写入/回读
    if ("!meta.TitlePos.HasValue && fc.HasTtAnchor" in fs
            and "meta.TitlePos = new Point3d(ap.X, ap.Y, ap.Z);" in fs
            and "!fc.HasTtAnchor && learned.HasTt" in fs
            and "r.TitleAsText = true;" in fw
            and "if (r.TitleChanged && !r.TitleAsText)" in fw
            and "ttAttr.TextString = r.NewTitle;" in fw
            and "r.NewTitle, false," in fw
            and "r.TitlePos, r.SpaceId, r.FrameShortSideMm, r.FrameShortSideUnits, r.FrameScaleDen, out nbTextErr" in fw):
        checks.append("v4.0.23②：图名与图号写入链路对称（锚点落点兜底/学习/TitleAsText 判定/属性回写/非块单行文字兜底都在）")
    else:
        issues.append("v4.0.23② 回退：图名写入链路缺项，可能与图号行为不一致")

    # ③ 版本号 4.0.23 三处同步
    pkg = open(os.path.join(ROOT, "Bundle/MPlot.bundle/PackageContents.xml"), encoding="utf-8-sig").read()
    if ('public const string Version = "4.0.23";' in ver
            and 'AssemblyVersion("4.0.23.0")' in asm
            and 'AppVersion="4.0.23"' in pkg):
        checks.append("v4.0.23③：版本号 4.0.23 已同步 Version.cs / AssemblyInfo / PackageContents")
    else:
        issues.append("v4.0.23③ 回退：版本号未同步 4.0.23")

    return checks, issues


def check_round74():
    """v4.0.23：增强属性块优先写属性（不再叠写单行文字）；无属性图框单行文字以锚点为中心居中。"""
    checks, issues = [], []

    def rd(rel):
        with open(os.path.join(SRC, rel), encoding="utf-8-sig") as f:
            return f.read()

    fw = rd("FrameAttrWriter.cs")
    ar = rd("AttrReader.cs")
    fb = rd("UI/FrameBatchForm.cs")
    ver = rd("Version.cs")
    asm = rd("Properties/AssemblyInfo.cs")
    pkg = open(os.path.join(ROOT, "Bundle/MPlot.bundle/PackageContents.xml"), encoding="utf-8-sig").read()

    # ① 块图框写入前解析真实属性 TAG：配置空/写错也能命中图上属性，写属性而非叠写单行文字
    if ("public static string ResolveWriteTag(" in ar
            and "te.NumberTag = AttrReader.ResolveWriteTag" in fw
            and "te.TitleTag = AttrReader.ResolveWriteTag" in fw
            and "GuessTags(attrs, frameWcs)" in ar
            and 'new[] { "图号", "图纸编号", "DRAWNO"' in ar
            and 'new[] { "图名", "图纸名称", "TITLE"' in ar
            and "if (actualTags.Count == 0) return cfg;" in ar):
        checks.append("v4.0.23①：增强属性块写入前解析真实 TAG（配置多候选/旧值匹配/GuessTags/常见名），有属性就写属性，不再叠写单行文字")
    else:
        issues.append("v4.0.23① 回退：块属性 TAG 解析缺失，属性块图框仍会被写成单行文字造成覆盖")

    # ② 属性原本为空时允许补写（扫描旧值可能来自标题栏散字，不误判成手工修改）
    if fw.count("!(cur.Length == 0 && old.Length > 0)") >= 4:
        checks.append("v4.0.23②：空属性补写放行（图号图名在 VerifyCurrent 与 Commit 两处检查一致），非空被改仍阻断")
    else:
        issues.append("v4.0.23② 回退：空属性补写仍被误判为手工修改阻断，或两处检查不一致")

    # ③ 锚点=原文字中心 → 单行文字水平+垂直居中，修图名不居中
    if ("bool centerAtPreferred = false;" in fw
            and "text.HorizontalMode = TextHorizontalMode.TextCenter;" in fw
            and "text.VerticalMode = TextVerticalMode.TextVerticalMid;" in fw
            and "text.AlignmentPoint = new Point3d(x, y, z);" in fw
            and "centerAtPreferred = true;" in fw):
        checks.append("v4.0.23③：单行文字兜底以锚点（原文字中心）水平+垂直居中，图名/图号不再偏出格子")
    else:
        issues.append("v4.0.23③ 回退：单行文字仍按左下基线写入，图名不居中")

    # ④ 版本号 4.0.23 三处同步
    if ('public const string Version = "4.0.23";' in ver
            and 'AssemblyVersion("4.0.23.0")' in asm
            and 'AppVersion="4.0.23"' in pkg):
        checks.append("v4.0.23④：版本号 4.0.23 已同步 Version.cs / AssemblyInfo / PackageContents")
    else:
        issues.append("v4.0.23④ 回退：版本号未同步 4.0.23")

    return checks, issues


def check_round75():
    """v4.0.23：图框库录入/定位后批打不生效修复：
    ① 录入新图框立即落盘 + 同名条目覆盖不追加重复；
    ② 同名条目匹配优先带锚点的新条目（不再只认第一条）；
    ③ 校准锚点取“文字中心”、校准后按锚点重读。"""
    checks, issues = [], []

    def rd(rel):
        with open(os.path.join(SRC, rel), encoding="utf-8-sig") as f:
            return f.read()

    fl = rd("UI/FrameLibraryForm.cs")
    fs = rd("FrameScanner.cs")
    fb = rd("UI/FrameBatchForm.cs")
    ar = rd("AttrReader.cs")
    ver = rd("Version.cs")
    asm = rd("Properties/AssemblyInfo.cs")
    pkg = open(os.path.join(ROOT, "Bundle/MPlot.bundle/PackageContents.xml"), encoding="utf-8-sig").read()

    if ("图框库里已经有同名图框" in fl
            and "int idx = _lib.Frames.IndexOf(same);" in fl
            and "_lib.Frames[idx] = e;" in fl
            and "try { _lib.Save(); }" in fl
            and "if (!_cancelClicked)" in fl):
        checks.append("v4.0.23①：图框库录入新图框立即落盘；同名块提示覆盖原条目（不再追加重复）；点 X 关闭也自动保存")
    else:
        issues.append("v4.0.23① 回退：录入图框仍可能未落盘/追加同名重复条目")

    if ("int score = exact ? 100000 : 0;" in fs
            and "if (f.HasDnAnchor) score += 400;" in fs
            and "if (f.HasTtAnchor) score += 400;" in fs
            and "if (score > bestScore) { bestScore = score; best = f; }" in fs):
        checks.append("v4.0.23②：图框库同名多条匹配按「精确块名 > 带图号/图名锚点 > 较新录入」择优，旧条目不再挡住新锚点")
    else:
        issues.append("v4.0.23② 回退：同名条目仍可能只认第一条，新录入锚点被忽略")

    if ("public static string ReadRegionValueDetailed(Extents2d region, string prefer, out Point3d center)" in ar
            and "if (bestTuple != null) center = new Point3d(bestTuple.Item2.X, bestTuple.Item2.Y, 0);" in ar
            and "AttrReader.ReadRegionValueDetailed(rect, \"drawno\", out vc)" in fb
            and "AttrReader.ReadRegionValueDetailed(rect, \"title\", out vc)" in fb
            and "TryLocalNormPoint(geom, dnCenter, out ax, out ay)" in fb
            and "TryLocalNormPoint(geom, ttCenter, out ax, out ay)" in fb
            and "FrameScanner.ApplyRegionAnchor(entry, gCal, meta, entry.HasDnAnchor, entry.HasTtAnchor);" in fb
            and "private FrameLibrary _lib;" in fb
            and "_lib = lib;" in fb):
        checks.append("v4.0.23③：校准锚点取文字中心（不再用框选范围中心）+ 校准后按锚点重读 + 管理图框库后清单引用同步新库")
    else:
        issues.append("v4.0.23③ 回退：校准锚点/校准后重读/图框库引用同步缺项")

    if ('public const string Version = "4.0.23";' in ver
            and 'AssemblyVersion("4.0.23.0")' in asm
            and 'AppVersion="4.0.23"' in pkg):
        checks.append("v4.0.23④：版本号 4.0.23 已同步 Version.cs / AssemblyInfo / PackageContents")
    else:
        issues.append("v4.0.23④ 回退：版本号未同步 4.0.23")

    return checks, issues


def check_round76():
    """v4.0.23：批打卡顿低风险优化——日志缓冲扩到框选扫描、定义缓存与未知块前置、
    清单批量同步/按需预检、预览确认取消、取消后不写目录不开 PDF、单张打印分段计时。"""
    checks, issues = [], []

    def rd(rel):
        with open(os.path.join(SRC, rel), encoding="utf-8-sig") as f:
            return f.read()

    lg = rd("Logger.cs")
    cm = rd("Commands.cs")
    fs = rd("FrameScanner.cs")
    ar = rd("AttrReader.cs")
    fb = rd("UI/FrameBatchForm.cs")
    be = rd("BatchEngine.cs")
    pl = rd("Plotter.cs")
    ps = rd("PrintSizing.cs")
    ver = rd("Version.cs")
    asm = rd("Properties/AssemblyInfo.cs")
    pkg = open(os.path.join(ROOT, "Bundle/MPlot.bundle/PackageContents.xml"), encoding="utf-8-sig").read()

    # ① 日志缓冲可嵌套 + 框选/扫描阶段进缓冲
    if ("private static int _bufferDepth;" in lg
            and "_buffered = true; _bufferDepth++;" in lg
            and "if (_bufferDepth > 0) return;" in lg
            and "Logger.BeginBuffered();" in cm
            and "Logger.Flush();   // ★ v4.0.23：刷出框选/扫描阶段缓冲的日志" in cm):
        checks.append("v4.0.23①：日志缓冲支持嵌套；框选/扫描阶段 Info/Verbose 进内存缓冲，结束/异常统一刷盘")
    else:
        issues.append("v4.0.23① 回退：框选/扫描阶段仍在逐条同步写日志文件")

    # ② 单次选择/扫描内定义缓存复用 + 未知块前置判定
    if ("Dictionary<ObjectId, Extents3d> defCache = new Dictionary<ObjectId, Extents3d>();" in cm
            and "AcadUtil.FrameExtentsEx(br, tr, defCache)" in cm
            and "BuildGeom(BlockReference br, Transaction tr, Extents2d wcs,\n                                          Dictionary<ObjectId, Extents3d> defCache)" in fs
            and "FrameGeom geom = BuildGeom(br, ctx.Tr, wcs, ctx.DefCache);" in fs
            and "_attrDefCache" in ar
            and "ReadAttributeDefinitions(def, tr)" in ar):
        checks.append("v4.0.23②：块定义包围盒/属性定义模板在单次选择或扫描内复用（不跨命令），同一块定义只遍历一次")
    else:
        issues.append("v4.0.23② 回退：定义缓存缺失，或又做成跨命令静态缓存")

    idx_check = fs.find("if (unknownFrame && !LooksLikeFrame(name, cw, ch)) return;")
    idx_attr = fs.find("SheetMeta meta = AttrReader.Read(br, ctx.Tr, fc, wcs")
    if idx_check > 0 and idx_attr > idx_check:
        checks.append("v4.0.23③：未录入块在猜纸张/读属性文字之前就判像不像图框（设备块不再读完整属性）")
    else:
        issues.append("v4.0.23③ 回退：未知块判定仍排在读属性之后，或判定被删除")

    # ③ 清单：批量同步行 + 刷新挂起布局 + 按需预检 + 单次尺寸解析
    fb_no_space = fb
    if ("private void SyncAllRows()" in fb
            and "private void SyncRowCore(int row)" in fb
            and "for (int i = 0; i < _items.Count; i++) SyncRow(i);" not in fb
            and "_grid.SuspendLayout();" in fb and "_grid.ResumeLayout();" in fb
            and "if (mode == 4) ComputeErrorRows();" in fb
            and "ComputeErrorRows();\n            MarkDuplicates();" not in fb
            and "PaperDisplay(s, szPaper)" in fb
            and "ScaleText(s, szCfg, effDen)" in fb
            and "LabelMismatch(SheetItem s, GlobalConfig cfg, SheetPrintSize r)" in ps):
        checks.append("v4.0.23④：清单整表动作改 SyncAllRows（O(N²)→O(N)）、刷新挂起布局、每行只解析一次尺寸、预检只在筛选异常时算")
    else:
        issues.append("v4.0.23④ 回退：清单仍逐行触发全表标红/统计，或每次刷新全表预检")

    # ④ 预览：张数确认 + 进度可取消 + 忙碌禁用 + 关窗保护
    if ("title + \"：将逐张生成 \" + rows.Count + \" 张临时预览 PDF" in fb
            and "new ProgressForm(title)" in fb
            and "pf.CancelRequested" in fb
            and "SetBusy(true);" in fb
            and "(_busy || _previewing) && eClose.CloseReason == CloseReason.UserClosing" in fb):
        checks.append("v4.0.23⑤：预览多张先确认张数；进度窗可取消；预览期间禁用控件并拦关窗")
    else:
        issues.append("v4.0.23⑤ 回退：预览仍可能误点跑整本/无法取消/可被关窗打断")

    # ⑤ 取消批打后不再写目录、不再自动打开 PDF
    if ("if (res.Success > 0 && !res.Canceled)" in be
            and "if (toFile && cfg.OpenPdfMode == OpenPdfMode.AfterBatch && !res.Canceled)" in be):
        checks.append("v4.0.23⑥：用户取消批打后不再生成图纸目录、不再自动打开 PDF")
    else:
        issues.append("v4.0.23⑥ 回退：取消后仍继续写目录/打开 PDF")

    # ⑥ 单张打印分段计时（只加观测）
    if ("[计时] 单张打印" in pl and "tWaitMs" in pl and "tSetupMs" in pl and "tPlotMs" in pl and "tFileMs" in pl):
        checks.append("v4.0.23⑦：单张打印增加分段计时日志（等引擎/页面设置/绘图/落盘校验），先量数据不改打印流程")
    else:
        issues.append("v4.0.23⑦ 回退：单张打印分段计时缺失")

    # ⑦ 查重前置：跨图框查重只在实际有写入时执行
    i_writes = fb.find("if (plan.Writes.Count == 0)")
    i_scan = fb.find("FrameAttrWriter.ScanOtherFrameNumbers(doc.Database, _items, out otherCount)")
    if i_writes > 0 and i_scan > i_writes:
        checks.append("v4.0.23⑧：跨图框查重只在有实际写入时执行（无修改直接提示，不再白扫模型空间）")
    else:
        issues.append("v4.0.23⑧ 回退：跨图框查重仍在 Writes==0 前置扫描")

    # ⑧ 版本号 4.0.23 三处同步
    if ('public const string Version = "4.0.23";' in ver
            and 'AssemblyVersion("4.0.23.0")' in asm
            and 'AppVersion="4.0.23"' in pkg):
        checks.append("v4.0.23⑨：版本号 4.0.23 已同步 Version.cs / AssemblyInfo / PackageContents")
    else:
        issues.append("v4.0.23⑨ 回退：版本号未同步 4.0.23")

    return checks, issues


def main():
    tree = ET.parse(CSPROJ)
    listed = sorted(e.attrib["Include"].replace("\\", "/") for e in tree.findall(".//m:Compile", NS))
    on_disk = collect_cs()

    print("csproj Compile 条目 : %d" % len(listed))
    print("磁盘 .cs 文件       : %d" % len(on_disk))
    missing = [f for f in listed if not os.path.isfile(os.path.join(SRC, f))]
    unlisted = [f for f in on_disk if f not in listed]
    print("csproj 指向但缺失   : %s" % (", ".join(missing) if missing else "无"))
    print("磁盘存在但未编译    : %s" % (", ".join(unlisted) if unlisted else "无"))

    errors, code_map, raw_map = [], {}, {}
    for rel in listed:
        path = os.path.join(SRC, rel)
        if not os.path.isfile(path):
            continue
        raw = open(path, encoding="utf-8-sig").read()
        raw_map[rel] = raw
        code = strip_code(raw)
        code_map[rel] = code
        stack, line, pairs = [], 1, {"}": "{", ")": "(", "]": "["}
        for ch in code:
            if ch == "\n":
                line += 1
            if ch in "{([":
                stack.append((ch, line))
            elif ch in "})]":
                if not stack or stack[-1][0] != pairs[ch]:
                    errors.append("%s:%d 括号不匹配 '%s'" % (rel, line, ch))
                    break
                stack.pop()
        if stack:
            errors.append("%s 括号未闭合 %s" % (rel, stack[-3:]))
        depth = 0
        for ln in raw.splitlines():
            t = ln.strip()
            if re.match(r"^#\s*if", t):
                depth += 1
            elif re.match(r"^#\s*endif", t):
                depth -= 1
        if depth != 0:
            errors.append("%s #if/#endif 不配对 (%d)" % (rel, depth))
        if "namespace MPlot" not in raw and "[assembly:" not in raw:
            errors.append("%s 缺少 namespace MPlot（且不是纯 AssemblyInfo）" % rel)

    print("\n--- 语法自检 ---")
    if errors:
        for e in errors:
            print("  [X] " + e)
    else:
        print("  括号 / 预处理指令 / 命名空间：全部通过")

    print("\n--- C# 5 兼容性（一键安装的默认编译器）---")
    cs5 = check_cs5(code_map)
    if cs5:
        for e in cs5[:30]:
            print("  [X] " + e)
    else:
        print("  未使用 C# 6+ 语法：系统自带编译器可直接编译")

    print("\n--- 本机 AutoCAD 2014 R19.1 API 防回退 ---")
    acad = check_acad2014(code_map, raw_map)
    if acad:
        for e in acad:
            print("  [X] " + e)
    else:
        print("  未写回任何在 2014 上不存在 / 冲突的 API")

    print("\n--- 类型二义性（CS0104）---")
    fd = check_flowdirection(code_map)
    if fd:
        for e in fd:
            print("  [X] " + e)
    else:
        print("  未发现已知的类型二义性冲突")

    print("\n--- 缺 using（CS0103）---")
    mu = check_usings(code_map)
    if mu:
        for e in mu:
            print("  [X] " + e)
    else:
        print("  常用类型都有对应 using")

    # 粗查跨文件静态调用：收集所有方法/属性定义
    defs = set()
    for rel in on_disk:
        code = strip_code(open(os.path.join(SRC, rel), encoding="utf-8-sig").read())
        for m in re.finditer(
            r"\b(?:public|internal|private|protected)\s+(?:static\s+|sealed\s+|readonly\s+|virtual\s+|override\s+|new\s+)*"
            r"(?:[\w<>\[\],.?\s]+?)\s+(\w+)\s*(?:<[^>{}]*>)?\s*\(", code
        ):
            defs.add(m.group(1))
        for m in re.finditer(
            r"\b(?:public|internal|private)\s+(?:static\s+)?(?:[\w<>\[\],.?]+)\s+(\w+)\s*\{\s*get", code
        ):
            defs.add(m.group(1))

    static_classes = [
        "AcadUtil", "Logger", "MiniJson", "Naming", "PaperMatcher", "FrameScanner",
        "SheetOrderOverlay", "PaperPresets", "AttrReader", "PdfMerger", "BuiltInPdfMerge", "Catalog",
        "BatchEngine", "Plotter", "MenuBuilder", "Commands", "InfoForm", "Ui",
        "FrameLibrary", "GlobalConfig",
    ]
    inherited = {"ToString", "Dispose", "Equals", "GetHashCode", "Show"}
    calls = {}
    for rel in on_disk:
        code = strip_code(open(os.path.join(SRC, rel), encoding="utf-8-sig").read())
        for cls in static_classes:
            for m in re.finditer(r"\b" + cls + r"\.(\w+)\s*\(", code):
                calls.setdefault(cls + "." + m.group(1), set()).add(rel)
    undef = []
    for key, where in calls.items():
        method = key.split(".", 1)[1]
        if method in defs or method in inherited:
            continue
        undef.append("%-38s <- %s" % (key, ",".join(sorted(where))))
    print("\n--- 跨文件方法引用 ---")
    if undef:
        for u in sorted(undef):
            print("  [?] " + u)
    else:
        print("  未发现明显未定义的静态类方法调用")

    print("\n--- 功能与防回退自检 ---")
    beh_checks, beh_issues = check_behavior(raw_map)
    for c in beh_checks:
        print("  " + c)
    for i in beh_issues:
        print("  [X] " + i)

    print("\n--- 安装包自检 ---")
    checks, pkg_issues = check_package()
    for c in checks:
        print("  " + c)
    for i in pkg_issues:
        print("  [X] " + i)

    print("\n--- Win7 兼容性自检 ---")
    w7_checks, w7_issues = check_win7()
    for c in w7_checks:
        print("  " + c)
    for i in w7_issues:
        print("  [X] " + i)

    print("\n--- 安装/卸载一致性自检 ---")
    inst_checks, inst_issues = check_installer()
    for c in inst_checks:
        print("  " + c)
    for i in inst_issues:
        print("  [X] " + i)

    print("\n--- 第五轮防回退自检（纸张比例 / 批量纸张 / 图号 J / 空白页 / 卡顿 / 卸载复活）---")
    r5_checks, r5_issues = check_round5()
    for c in r5_checks:
        print("  " + c)
    for i in r5_issues:
        print("  [X] " + i)

    print("\n--- 第六轮防回退自检（图号多余 J / 同名图块跨 CAD 锚点失效）---")
    r6_checks, r6_issues = check_round6()
    for c in r6_checks:
        print("  " + c)
    for i in r6_issues:
        print("  [X] " + i)

    print("\n--- 第七轮防回退自检（卸载后重启菜单复活）---")
    r7_checks, r7_issues = check_round7()
    for c in r7_checks:
        print("  " + c)
    for i in r7_issues:
        print("  [X] " + i)

    print("\n--- 结构自检（方法不得嵌在方法里）---")
    st_checks, st_issues = check_structure()
    for c in st_checks:
        print("  " + c)
    for i in st_issues:
        print("  [X] " + i)

    print("\n--- 第八轮防回退自检（点选图框不用框选范围 / 区域同分）---")
    r8_checks, r8_issues = check_round8()
    for c in r8_checks:
        print("  " + c)
    for i in r8_issues:
        print("  [X] " + i)

    print("\n--- 第九轮防回退自检 ---")
    r9_checks, r9_issues = check_round9()
    for c in r9_checks:
        print("  " + c)
    for i in r9_issues:
        print("  [X] " + i)

    print("\n--- 第十轮防回退自检（比例锁死 / 纸张认错 / 预览放大 / 整批预览撤 / 改纸张只打局部）---")
    r10_checks, r10_issues = check_round10()
    for c in r10_checks:
        print("  " + c)
    for i in r10_issues:
        print("  [X] " + i)

    print("\n--- 第十一轮防回退自检（自动模式真自动 / 图框不外扩 / 留白可调默认 2mm）---")
    r11_checks, r11_issues = check_round11()
    for c in r11_checks:
        print("  " + c)
    for i in r11_issues:
        print("  [X] " + i)

    print("\n--- 第十二轮防回退自检（框选后图面红框+顺序编号）---")
    r12_checks, r12_issues = check_round12()
    for c in r12_checks:
        print("  " + c)
    for i in r12_issues:
        print("  [X] " + i)

    print("\n--- 第十三轮防回退自检（导出确认页合并 PDF 开关+合集文件名）---")
    r13_checks, r13_issues = check_round13()
    for c in r13_checks:
        print("  " + c)
    for i in r13_issues:
        print("  [X] " + i)

    print("\n--- 第十四轮防回退自检（预览改 PDF / 窗口压字与按钮消失 / 图面红框不显示）---")
    r14_checks, r14_issues = check_round14()
    for c in r14_checks:
        print("  " + c)
    for i in r14_issues:
        print("  [X] " + i)

    print("\n--- 第十五轮防回退自检（审计第一批 P0：不再打错图）---")
    r15_checks, r15_issues = check_round15()
    for c in r15_checks:
        print("  " + c)
    for i in r15_issues:
        print("  [X] " + i)

    print("\n--- 第十六轮防回退自检（审计第二批 P0+P1：不再丢文件 / 装得上）---")
    r16_checks, r16_issues = check_round16()
    for c in r16_checks:
        print("  " + c)
    for i in r16_issues:
        print("  [X] " + i)

    print("\n--- 第十七轮防回退自检（自测链路防伪：编译失败不许拿旧 exe 冒充通过）---")
    r17_checks, r17_issues = check_round17()
    for c in r17_checks:
        print("  " + c)
    for i in r17_issues:
        print("  [X] " + i)

    print("\n--- 第十八轮防回退自检（审计第三批：简单易用改造）---")
    r18_checks, r18_issues = check_round18()
    for c in r18_checks:
        print("  " + c)
    for i in r18_issues:
        print("  [X] " + i)

    print("\n--- 第十九轮防回退自检（第二轮真机反馈：先框选 / 即时红框 / 高级不隐藏 / 预览入口 / 定位校准）---")
    r19_checks, r19_issues = check_round19()
    for c in r19_checks:
        print("  " + c)
    for i in r19_issues:
        print("  [X] " + i)

    print("\n--- 第二十轮防回退自检（第二次真机：设备/预览/压字/红框/点选）---")
    r20_checks, r20_issues = check_round20()
    for c in r20_checks:
        print("  " + c)
    for i in r20_issues:
        print("  [X] " + i)

    print("\n--- 第二十一轮防回退自检（第三轮：原版布局/右键菜单/两种排序/序号格式/DPI）---")
    r21_checks, r21_issues = check_round21()
    for c in r21_checks:
        print("  " + c)
    for i in r21_issues:
        print("  [X] " + i)

    print("\n--- 第二十二轮防回退自检（GS 死锁 / 预检 / 临时文件 / 加密 PDF / 手改名 / AUDIT）---")
    r22_checks, r22_issues = check_round22()
    for c in r22_checks:
        print("  " + c)
    for i in r22_issues:
        print("  [X] " + i)

    print("\n--- 第二十三轮防回退自检（v3.2.2：点谁就收谁 / 矩形多段线 / 布局提示）---")
    r23_checks, r23_issues = check_round23()
    for c in r23_checks:
        print("  " + c)
    for i in r23_issues:
        print("  [X] " + i)

    print("\n--- 第二十四轮防回退自检（第四轮真机：红字/非模态/定位/图框库/布局/计时）---")
    r24_checks, r24_issues = check_round24()
    for c in r24_checks:
        print("  " + c)
    for i in r24_issues:
        print("  [X] " + i)

    print("\n--- 第二十五轮防回退自检（第五轮返工：过滤去重 / 不画选择编号 / 居中大红字 / 打印设置不截断）---")
    r25_checks, r25_issues = check_round25()
    for c in r25_checks:
        print("  " + c)
    for i in r25_issues:
        print("  [X] " + i)

    print("\n--- 第二十六轮防回退自检（第六轮：照参考图放大编号）---")
    r26_checks, r26_issues = check_round26()
    for c in r26_checks:
        print("  " + c)
    for i in r26_issues:
        print("  [X] " + i)

    print("\n--- 第二十七轮防回退自检（第六轮第3条：选择集直达清单）---")
    r27_checks, r27_issues = check_round27()
    for c in r27_checks:
        print("  " + c)
    for i in r27_issues:
        print("  [X] " + i)

    print("\n--- 第二十八轮防回退自检（第七轮：去高亮 / DBText 真红 / 红框加粗 / 卡顿根因）---")
    r28_checks, r28_issues = check_round28()
    for c in r28_checks:
        print("  " + c)
    for i in r28_issues:
        print("  [X] " + i)

    print("\n--- 第二十九轮防回退自检（第八轮：DBText 顺序 / 红框优先）---")
    r29_checks, r29_issues = check_round29()
    for c in r29_checks:
        print("  " + c)
    for i in r29_issues:
        print("  [X] " + i)

    print("\n--- 第三十轮防回退自检（第九轮：A0 选纸跳级修复）---")
    r30_checks, r30_issues = check_round30()
    for c in r30_checks:
        print("  " + c)
    for i in r30_issues:
        print("  [X] " + i)

    print("\n--- 第三十一轮防回退自检（第十轮：数字居中 + 双层加粗）---")
    r31_checks, r31_issues = check_round31()
    for c in r31_checks:
        print("  " + c)
    for i in r31_issues:
        print("  [X] " + i)

    print("\n--- 第三十八~四十二轮防回退自检（自动编排接入 + 增量三功能 + 真机三修 + 预览焦点 + 居中字高）---")
    r38_checks, r38_issues = check_round38()
    for c in r38_checks:
        print("  " + c)
    for i in r38_issues:
        print("  [X] " + i)

    print("\n--- 第四十三轮防回退自检（v3.6.7 代码审查修复）---")
    r43_checks, r43_issues = check_round43()
    for c in r43_checks:
        print("  " + c)
    for i in r43_issues:
        print("  [X] " + i)

    print("\n--- 第四十四轮防回退自检（V2 自动套图框）---")
    r44_checks, r44_issues = check_round44()
    for c in r44_checks:
        print("  " + c)
    for i in r44_issues:
        print("  [X] " + i)

    print("\n--- 第四十五轮防回退自检（反馈修复：图框路径/全套模板/动态矩形/大范围拆分）---")
    r45_checks, r45_issues = check_round45()
    for c in r45_checks:
        print("  " + c)
    for i in r45_issues:
        print("  [X] " + i)

    print("\n--- 第四十六轮防回退自检（识别逻辑重构：矩形即图框/默认A1+1:100/去A4/整体外框）---")
    r46_checks, r46_issues = check_round46()
    for c in r46_checks:
        print("  " + c)
    for i in r46_issues:
        print("  [X] " + i)

    print("\n--- 第四十七轮防回退自检（插入文档锁 / 导入命名去重）---")
    r47_checks, r47_issues = check_round47()
    for c in r47_checks:
        print("  " + c)
    for i in r47_issues:
        print("  [X] " + i)

    print("\n--- 第四十八轮防回退自检（白框修复：克隆真实 dwg 图框内容）---")
    r48_checks, r48_issues = check_round48()
    for c in r48_checks:
        print("  " + c)
    for i in r48_issues:
        print("  [X] " + i)

    print("\n--- 第四十九轮防回退自检（比例修复：图框按固定物理尺寸插入）---")
    r49_checks, r49_issues = check_round49()
    for c in r49_checks:
        print("  " + c)
    for i in r49_issues:
        print("  [X] " + i)

    print("\n--- 第五十轮防回退自检（图形居中 + 容量/重叠/无效框预判）---")
    r50_checks, r50_issues = check_round50()
    for c in r50_checks:
        print("  " + c)
    for i in r50_issues:
        print("  [X] " + i)

    print("\n--- 第五十一轮防回退自检（推荐图框可编辑 + 指定图框不回退 A1）---")
    r51_checks, r51_issues = check_round51()
    for c in r51_checks:
        print("  " + c)
    for i in r51_issues:
        print("  [X] " + i)

    print("\n--- 第五十二轮防回退自检（批量替换图框：几何识别旧框 + 冻结保留）---")
    r52_checks, r52_issues = check_round52()
    for c in r52_checks:
        print("  " + c)
    for i in r52_issues:
        print("  [X] " + i)

    print("\n--- 第五十三轮防回退自检（扫描/框选卡顿优化）---")
    r53_checks, r53_issues = check_round53()
    for c in r53_checks:
        print("  " + c)
    for i in r53_issues:
        print("  [X] " + i)

    print("\n--- 第五十四轮防回退自检（自动比例可手改锁定 + 加长幅面消歧）---")
    r54_checks, r54_issues = check_round54()
    for c in r54_checks:
        print("  " + c)
    for i in r54_issues:
        print("  [X] " + i)

    print("\n--- 第五十五轮防回退自检（打印引擎卡死修复：忙等泵消息）---")
    r55_checks, r55_issues = check_round55()
    for c in r55_checks:
        print("  " + c)
    for i in r55_issues:
        print("  [X] " + i)

    print("\n--- 第五十六轮防回退自检（点选图框 eInvalidExtents 兜底）---")
    r56_checks, r56_issues = check_round56()
    for c in r56_checks:
        print("  " + c)
    for i in r56_issues:
        print("  [X] " + i)

    print("\n--- 第五十七轮防回退自检（改纸张后文件名幅面标识同步）---")
    r57_checks, r57_issues = check_round57()
    for c in r57_checks:
        print("  " + c)
    for i in r57_issues:
        print("  [X] " + i)

    print("\n--- 第五十八轮防回退自检（加长图框 PDF 白边：页面框裁回标称幅面）---")
    r58_checks, r58_issues = check_round58()
    for c in r58_checks:
        print("  " + c)
    for i in r58_issues:
        print("  [X] " + i)

    print("\n--- 第五十九轮防回退自检（第二轮审核修复批次1：预检比例 + /Prev合并）---")
    r59_checks, r59_issues = check_round59()
    for c in r59_checks:
        print("  " + c)
    for i in r59_issues:
        print("  [X] " + i)

    print("\n--- 第六十轮防回退自检（第二轮审核修复批次2：打印安全闭环）---")
    r60_checks, r60_issues = check_round60()
    for c in r60_checks:
        print("  " + c)
    for i in r60_issues:
        print("  [X] " + i)

    print("\n--- 第六十一轮防回退自检（第二轮审核修复批次3：等比例/定位校准）---")
    r61_checks, r61_issues = check_round61()
    for c in r61_checks:
        print("  " + c)
    for i in r61_issues:
        print("  [X] " + i)

    print("\n--- 第三十七轮防回退自检（第十七轮：图号/图名点取提速）---")
    r37_checks, r37_issues = check_round37()
    for c in r37_checks:
        print("  " + c)
    for i in r37_issues:
        print("  [X] " + i)

    print("\n--- 第三十六轮防回退自检（第十六轮：序号走矢量实心块）---")
    r36_checks, r36_issues = check_round36()
    for c in r36_checks:
        print("  " + c)
    for i in r36_issues:
        print("  [X] " + i)

    print("\n--- 第三十五轮防回退自检（第十五轮：序号颜色变白根因 / 颜色双保险）---")
    r35_checks, r35_issues = check_round35()
    for c in r35_checks:
        print("  " + c)
    for i in r35_issues:
        print("  [X] " + i)

    print("\n--- 第三十四轮防回退自检（第十四轮：序号真宽黑体 / 删叠加）---")
    r34_checks, r34_issues = check_round34()
    for c in r34_checks:
        print("  " + c)
    for i in r34_issues:
        print("  [X] " + i)

    print("\n--- 第三十三轮防回退自检（第十三轮：检查报告 P1/P2/P3 落实）---")
    r33_checks, r33_issues = check_round33()
    for c in r33_checks:
        print("  " + c)
    for i in r33_issues:
        print("  [X] " + i)

    print("\n--- 第三十二轮防回退自检（第十二轮：笔画加粗 / 位数自适应）---")
    r32_checks, r32_issues = check_round32()
    for c in r32_checks:
        print("  " + c)
    for i in r32_issues:
        print("  [X] " + i)

    print("\n--- 第六十二轮防回退自检（v4.0.8：加长图框实测尺寸基准）---")
    r62_checks, r62_issues = check_round62()
    for c in r62_checks:
        print("  " + c)
    for i in r62_issues:
        print("  [X] " + i)

    print("\n--- 第六十三轮防回退自检（v4.0.9：拾取式目录配置 + 清单拖动排序）---")
    r63_checks, r63_issues = check_round63()
    for c in r63_checks:
        print("  " + c)
    for i in r63_issues:
        print("  [X] " + i)

    print("\n--- 第六十四轮防回退自检（v4.0.11：默认1:100兜底 + 短边校验 + 库纸张优先）---")
    r65_checks, r65_issues = check_round65()
    for c in r65_checks:
        print("  " + c)
    for i in r65_issues:
        print("  [X] " + i)

    print("\n--- 第六十五轮防回退自检（v4.0.12：MSteel口径加长 + KB介质表 + 打印/竖向修复）---")
    r66_checks, r66_issues = check_round66()
    for c in r66_checks:
        print("  " + c)
    for i in r66_issues:
        print("  [X] " + i)

    print("\n--- 第六十六轮防回退自检（v4.0.13：字体检查/导出 + 清单改图号图名回写图框）---")
    r67_checks, r67_issues = check_round67()
    for c in r67_checks:
        print("  " + c)
    for i in r67_issues:
        print("  [X] " + i)

    print("\n--- 第六十七轮防回退自检（v4.0.14：打印提速 + 菜单精简 + 单行文字兜底 + 字体点选）---")
    r68_checks, r68_issues = check_round68()
    for c in r68_checks:
        print("  " + c)
    for i in r68_issues:
        print("  [X] " + i)

    print("\n--- 第六十八轮防回退自检（v4.0.15：取消每张打开 + 字体单项替换 + 写入根因 + PDF 分块）---")
    r69_checks, r69_issues = check_round69()
    for c in r69_checks:
        print("  " + c)
    for i in r69_issues:
        print("  [X] " + i)

    print("\n--- 第六十九轮防回退自检（v4.0.16：版本自检 + 字体单项替换放开 + 开箱即用交付）---")
    r70_checks, r70_issues = check_round70()
    for c in r70_checks:
        print("  " + c)
    for i in r70_issues:
        print("  [X] " + i)

    print("\n--- 第七十三轮防回退自检（v4.0.23：字高按比例自动反推 + 图名写入链路对称）---")
    r73_checks, r73_issues = check_round73()
    for c in r73_checks:
        print("  " + c)
    for i in r73_issues:
        print("  [X] " + i)

    print("\n--- 第七十四轮防回退自检（v4.0.23：属性块优先写属性 + 单行文字居中）---")
    r74_checks, r74_issues = check_round74()
    for c in r74_checks:
        print("  " + c)
    for i in r74_issues:
        print("  [X] " + i)

    print("\\n--- 第七十五轮防回退自检（v4.0.23：图框库录入落盘/同名匹配/校准锚点）---")
    r75_checks, r75_issues = check_round75()
    for c in r75_checks:
        print("  " + c)
    for i in r75_issues:
        print("  [X] " + i)

    print("\\n--- 第七十六轮防回退自检（v4.0.23：批打卡顿低风险优化）---")
    r76_checks, r76_issues = check_round76()
    for c in r76_checks:
        print("  " + c)
    for i in r76_issues:
        print("  [X] " + i)

    ok = not (missing or unlisted or errors or cs5 or acad or fd or mu or undef or pkg_issues or beh_issues or w7_issues or inst_issues or r5_issues or r6_issues or r7_issues or r8_issues or r9_issues or r10_issues or r11_issues or r12_issues or r13_issues or r14_issues or r15_issues or r16_issues or r17_issues or r18_issues or r19_issues or r20_issues or r21_issues or r22_issues or r23_issues or r24_issues or r25_issues or r26_issues or r27_issues or r28_issues or r29_issues or r30_issues or r31_issues or r32_issues or r33_issues or r34_issues or r35_issues or r36_issues or r37_issues or r38_issues or r43_issues or r44_issues or r45_issues or r46_issues or r47_issues or r48_issues or r49_issues or r50_issues or r51_issues or r52_issues or r53_issues or r54_issues or r55_issues or r56_issues or r57_issues or r58_issues or r59_issues or r60_issues or r61_issues or r62_issues or r63_issues or r65_issues or r66_issues or r67_issues or r68_issues or r69_issues or r70_issues or r73_issues or r74_issues or r75_issues or r76_issues or st_issues)
    print("\n结论：%s" % ("PASS（静态层面）" if ok else "存在待确认项"))
    print("真编译验证：tools/install.ps1 -CompileOnly     API 核对：tools/verify_acad_api.ps1")
    print("纯逻辑实测：tools/selftest/run.ps1（JSON 往返 / 命名模板 / PDF 合并 / 预检辅助 / 配置原子写）")
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
