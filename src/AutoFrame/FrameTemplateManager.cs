using System;
using System.Collections.Generic;
using System.IO;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using MPlot.AutoFrame.Core;
using Exception = System.Exception;

namespace MPlot.AutoFrame
{
    /// <summary>
    /// FrameTemplateManager：图框模板读取、单位检测、有效绘图区校准、模板配置持久化。
    /// ★ 模板单位无法确认（INSUNITS=Unitless 且用户未指定）时，Calibrated=false，禁止插入。
    /// ★ 有效绘图区只能从模板实测或用户手动指定，绝不拿标准纸张尺寸代替。
    /// ★ 支持从当前 DWG 已有的图框块参照实测外框尺寸作为模板来源。
    /// </summary>
    internal static class FrameTemplateManager
    {
        /// <summary>从当前图里选中的图框块参照实测，生成/更新一个模板规格。</summary>
        internal static AFFrameSpec FromBlockReference(Document doc, BlockReference br,
                                                       Transaction tr, string unit, double mmPerUnit)
        {
            AFFrameSpec f = new AFFrameSpec();
            if (br == null) return f;
            try
            {
                string bname = "";
                BlockTableRecord btr = tr.GetObject(br.BlockTableRecord, OpenMode.ForRead) as BlockTableRecord;
                if (btr != null) bname = btr.Name;
                f.BlockName = bname;
                f.Name = GuessPaperName(bname);
                f.Unit = string.IsNullOrEmpty(unit) ? "mm" : unit;

                var ex = AcadUtil.FrameExtents(br, tr);
                if (ex.HasValue)
                {
                    double w = (ex.Value.MaxPoint.X - ex.Value.MinPoint.X) * mmPerUnit;
                    double h = (ex.Value.MaxPoint.Y - ex.Value.MinPoint.Y) * mmPerUnit;
                    f.OuterW = Math.Abs(w); f.OuterH = Math.Abs(h);
                    // 有效绘图区：默认沿用外框减常见装订边，Calibrated=false 要求用户校准
                    f.ContentW = Math.Max(1, f.OuterW - 60);
                    f.ContentH = Math.Max(1, f.OuterH - 40);
                    f.ContentOffsetX = 40; f.ContentOffsetY = 30;
                    f.Calibrated = false; // 必须由用户在模板界面确认有效绘图区后才可插入
                }
                f.AllowRotate = true;
            }
            catch (Exception ex)
            {
                AutoFrameLog.Warn("读取图框块失败：" + ex.Message);
            }
            return f;
        }

        /// <summary>从数据库 INSUNITS 推断单位字符串；Unitless 返回 none（需用户确认）。</summary>
        internal static string DetectUnit(Database db)
        {
            try
            {
                switch (db.Insunits)
                {
                    case UnitsValue.Millimeters: return "mm";
                    case UnitsValue.Centimeters: return "cm";
                    case UnitsValue.Meters: return "m";
                    default: return "none"; // Unitless / 英寸等：要求用户手动确认
                }
            }
            catch { return "none"; }
        }

        private static string GuessPaperName(string blockName)
        {
            if (string.IsNullOrEmpty(blockName)) return "自定义";
            string b = blockName.ToUpperInvariant();
            if (b.Contains("A0")) return "A0";
            if (b.Contains("A1")) return "A1";
            if (b.Contains("A2")) return "A2";
            if (b.Contains("A3")) return "A3";
            if (b.Contains("A4")) return "A4";
            return "自定义";
        }

        /// <summary>列出模板文件夹下的 .dwg/.dxf（供模板管理界面选择）。</summary>
        internal static List<string> ListTemplateFiles(string folder)
        {
            List<string> res = new List<string>();
            try
            {
                if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return res;
                string[] files = Directory.GetFiles(folder, "*.dwg");
                for (int i = 0; i < files.Length; i++) res.Add(files[i]);
                files = Directory.GetFiles(folder, "*.dxf");
                for (int i = 0; i < files.Length; i++) res.Add(files[i]);
            }
            catch { }
            return res;
        }

        /// <summary>
        /// 扫描图框文件夹，每个 .dwg/.dxf 当「一个图框」：用该文件模型空间全部实体的整体外框作为一个模板。
        /// ★ 用户定案 2026-12-13：不再按块名/国标尺寸挑候选（真机上设计院图框块名是中文、尺寸按比例放大，
        ///   旧判定全部漏掉）。用户放进去的文件本身就是图框，整体外框就是图框外框。
        /// ★ 只读边车数据库（Database(false,true)+ReadDwgFile），绝不打开/修改当前图纸或源文件。
        /// </summary>
        internal static List<AFFrameSpec> ImportFromFolder(string folder, string unit)
        {
            List<AFFrameSpec> res = new List<AFFrameSpec>();
            List<string> files = ListTemplateFiles(folder);
            for (int f = 0; f < files.Count; f++)
                ImportOne(files[f], unit, res);
            return res;
        }

        private static void ImportOne(string path, string unit, List<AFFrameSpec> res)
        {
            Database side = null;
            string fname = Path.GetFileName(path);
            try
            {
                side = new Database(false, true); // noDocument=true：独立边车库，不进当前文档
                side.ReadDwgFile(path, FileOpenMode.OpenForReadAndAllShare, false, "");
                double mmPerUnit = UnitToMm(side, unit);
                int entityCount = 0;
                using (Transaction tr = side.TransactionManager.StartTransaction())
                {
                    BlockTable bt = tr.GetObject(side.BlockTableId, OpenMode.ForRead) as BlockTable;
                    if (bt == null) { AutoFrameLog.Warn("导入图框 " + fname + "：块表不可用"); tr.Commit(); return; }
                    BlockTableRecord ms = tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead) as BlockTableRecord;
                    if (ms == null) { AutoFrameLog.Warn("导入图框 " + fname + "：模型空间不可用"); tr.Commit(); return; }

                    AFRect outer = ModelSpaceOutline(ms, tr, out entityCount);
                    if (outer == null || !outer.IsValid)
                    {
                        AutoFrameLog.Warn("导入图框 " + fname + "：模型空间外框为空（实体 " + entityCount + " 个），跳过");
                        tr.Commit(); return;
                    }
                    double w = outer.Width * mmPerUnit, h = outer.Height * mmPerUnit;
                    if (w < 10 || h < 10) // 只有极小尺寸才判为无效图框
                    {
                        AutoFrameLog.Warn("导入图框 " + fname + "：外框尺寸过小 " + w.ToString("0.#") + "×" + h.ToString("0.#") + "mm，跳过");
                        tr.Commit(); return;
                    }

                    AFFrameSpec spec = new AFFrameSpec();
                    spec.TemplatePath = path;
                    spec.BlockName = ""; // 整体外框模式：不绑定块名，插入时按矩形画外框或复用同名块
                    string baseName = GuessPaperFromSizeEx(w, h); // A0/A1/A2/A3/自定义
                    // 文件名本身常已含幅面号（A0.dwg / A2目录.dwg），再拼 baseName 会出现 A0-A0 / A2-A2目录 重复前缀。
                    // 若文件名已以 baseName 开头，直接用文件名；否则才补前缀。
                    string fileStem = Path.GetFileNameWithoutExtension(path) ?? "";
                    string label = fileStem.StartsWith(baseName, StringComparison.OrdinalIgnoreCase)
                        ? fileStem : (baseName + "-" + fileStem);
                    spec.Name = BuildUniqueName(label, res);
                    spec.Unit = string.IsNullOrEmpty(unit) ? "mm" : unit;
                    spec.OuterW = w; spec.OuterH = h;
                    // 有效绘图区：按常见装订边推算占位，Calibrated=false 强制用户在模板管理确认
                    double left = 25, other = 10;
                    spec.ContentW = Math.Max(1, w - left - other - (w >= h ? 60 : 0));
                    spec.ContentH = Math.Max(1, h - other * 2 - (h > w ? 60 : 0));
                    spec.ContentOffsetX = left; spec.ContentOffsetY = other;
                    spec.TitleBlockSide = w >= h ? "right" : "bottom";
                    spec.HasTitleBlock = true;
                    spec.AllowRotate = false;
                    spec.Calibrated = false;  // ★ 外部导入必须用户确认单位与有效绘图区
                    res.Add(spec);
                    AutoFrameLog.Info("导入图框 " + fname + "：外框 " + w.ToString("0.#") + "×" + h.ToString("0.#")
                        + "mm（" + entityCount + " 实体）→ " + spec.Name);
                    tr.Commit();
                }
            }
            catch (Exception ex)
            {
                AutoFrameLog.Warn("读取图框文件失败 " + fname + "：" + ex.Message);
            }
            finally
            {
                // ★ AutoCAD 2014 的 CloseInput() 需参数（2015+ 才是无参）；边车库用 Dispose 释放即可。
                if (side != null) { try { side.Dispose(); } catch { } }
            }
        }

        /// <summary>
        /// 模型空间全部实体的整体外框。边车库里 GeometricExtents 可能失效，
        /// 逐个实体取，取不到的实体跳过并计数，避免一个坏实体毁掉整张图。
        /// 对块参照用其几何范围（含缩放/旋转），对文字/标注同样取 GeometricExtents。
        /// </summary>
        private static AFRect ModelSpaceOutline(BlockTableRecord ms, Transaction tr, out int entityCount)
        {
            entityCount = 0;
            AFRect box = null;
            foreach (ObjectId eid in ms)
            {
                Entity e = null;
                try { e = tr.GetObject(eid, OpenMode.ForRead) as Entity; } catch { continue; }
                if (e == null || e.IsErased) continue;
                entityCount++;
                Autodesk.AutoCAD.DatabaseServices.Extents3d? ex = null;
                try { ex = e.GeometricExtents; } catch { continue; }
                if (!ex.HasValue) continue;
                Autodesk.AutoCAD.Geometry.Point3d emin = ex.Value.MinPoint, emax = ex.Value.MaxPoint;
                if (Math.Abs(emax.X - emin.X) < 1e-9 && Math.Abs(emax.Y - emin.Y) < 1e-9) continue;
                AFRect one = new AFRect(
                    ex.Value.MinPoint.X, ex.Value.MinPoint.Y,
                    ex.Value.MaxPoint.X, ex.Value.MaxPoint.Y);
                if (!one.IsValid) continue;
                if (box == null) box = one; else box.Union(one);
            }
            return box;
        }

        /// <summary>按外框长边推断幅面名（A0-A3，去掉 A4）：>1000=A0 / >700=A1 / >500=A2 / >350=A3 / 否则自定义。</summary>
        private static string GuessPaperFromSizeEx(double w, double h)
        {
            double a = Math.Max(w, h);
            if (a > 1000) return "A0";
            if (a > 700) return "A1";
            if (a > 500) return "A2";
            if (a > 350) return "A3";
            return "图框";
        }

        /// <summary>块定义内所有实体的外包矩形（WCS，未换算单位）。</summary>
        private static AFRect BlockOutline(BlockTableRecord btr, Transaction tr)
        {
            AFRect box = null;
            foreach (ObjectId eid in btr)
            {
                Entity e = null;
                try { e = tr.GetObject(eid, OpenMode.ForRead) as Entity; } catch { continue; }
                if (e == null || e.IsErased) continue;
                Extents3d? ex = null;
                try { ex = e.GeometricExtents; } catch { }
                if (!ex.HasValue) continue;
                AFRect one = new AFRect(
                    ex.Value.MinPoint.X, ex.Value.MinPoint.Y,
                    ex.Value.MaxPoint.X, ex.Value.MaxPoint.Y);
                if (!one.IsValid) continue;
                if (box == null) box = one; else box.Union(one);
            }
            return box;
        }

        /// <summary>按 INSUNITS 或用户指定单位换算成 mm/单位。</summary>
        private static double UnitToMm(Database db, string unit)
        {
            string u = string.IsNullOrEmpty(unit) ? DetectUnit(db) : unit;
            if (u == "cm") return 10.0;
            if (u == "m") return 1000.0;
            if (u == "none") return DetectUnit(db) == "cm" ? 10.0 : (DetectUnit(db) == "m" ? 1000.0 : 1.0);
            return 1.0; // mm
        }

        private static bool IsNearStandard(double w, double h)
        {
            double[] std = { 1189, 841, 594, 420, 297, 210 };
            double a = Math.Max(w, h), b = Math.Min(w, h);
            for (int i = 0; i < std.Length - 1; i++)
                if (Math.Abs(a - std[i]) / std[i] <= 0.08 && Math.Abs(b - std[i + 1]) / std[i + 1] <= 0.08)
                    return true;
            return false;
        }

        private static string GuessPaperFromSize(double w, double h)
        {
            double a = Math.Max(w, h);
            if (a > 1000) return "A0";
            if (a > 700) return "A1";
            if (a > 500) return "A2";
            if (a > 350) return "A3";
            return "A4";
        }

        private static string BuildUniqueName(string baseName, List<AFFrameSpec> existing)
        {
            string name = baseName;
            int k = 2;
            bool dup;
            do
            {
                dup = false;
                for (int i = 0; i < existing.Count; i++)
                    if (string.Equals(existing[i].Name, name, StringComparison.OrdinalIgnoreCase)) { dup = true; break; }
                if (dup) name = baseName + "-" + k++;
            } while (dup);
            return name;
        }
    }
}
