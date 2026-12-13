using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using MPlot.AutoFrame.Core;
using Exception = System.Exception;
using Extents2d = Autodesk.AutoCAD.DatabaseServices.Extents2d;
using AcCore = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace MPlot.AutoFrame
{
    internal sealed partial class AutoFrameForm
    {
        private void LoadConfigToUi()
        {
            _unit.Text = string.IsNullOrEmpty(_cfg.ModelUnit) ? "mm" : _cfg.ModelUnit;
            _autoUnit.Checked = _cfg.DetectUnitFromInsunits;
            _includeXref.Checked = _cfg.Region.IncludeXref;
            _includeNested.Checked = _cfg.Region.IncludeNested;
            _center.Checked = _cfg.Placement.Center;
            _allowRotate.Checked = _cfg.Scale.AllowRotate;
            _minArea.Value = (decimal)Math.Min((double)_minArea.Maximum, _cfg.Region.MinArea / 1000000.0);
            _gap.Value = (decimal)Math.Min((double)_gap.Maximum, _cfg.Region.GapTolerance);
            _margin.Value = (decimal)Math.Min((double)_margin.Maximum, _cfg.Scale.MarginMm);
            _frameGap.Value = (decimal)Math.Min((double)_frameGap.Maximum, _cfg.Placement.MinFrameGap);
            // ★ 矩形即图框：不再按实体范围修正，实体范围选项默认关闭
            _entityBounds.Checked = false;

            // 回填固定图框：默认 A1-H。固定模式下选「指定 A1-H」并锁定比例模式为「固定比例」。
            _frameType.SelectedIndex = 0;
            string fixedName = string.IsNullOrEmpty(_cfg.Scale.FixedFrame) ? "A1-H" : _cfg.Scale.FixedFrame;
            bool fixedMode = _cfg.Scale.Priority == 2;
            if (fixedMode)
            {
                for (int i = 0; i < _frameType.Items.Count; i++)
                    if (string.Equals(_frameType.Items[i].ToString(), "指定 " + fixedName, StringComparison.OrdinalIgnoreCase))
                    { _frameType.SelectedIndex = i; break; }
            }
            // 回填比例模式与比例值
            if (fixedMode) _scaleMode.SelectedIndex = 2;       // 固定比例（不自动改）
            else if (_cfg.Scale.Priority == 3) _scaleMode.SelectedIndex = 2;
            else _scaleMode.SelectedIndex = 0;
            double den = _cfg.Scale.FixedDenominator > 0 ? _cfg.Scale.FixedDenominator : 100;
            for (int i = 0; i < _scale.Items.Count; i++)
            {
                double d;
                string[] pp = _scale.Items[i].ToString().Replace("：", ":").Split(':');
                if (pp.Length == 2 && double.TryParse(pp[1], out d) && Math.Abs(d - den) < 1e-9)
                { _scale.SelectedIndex = i; break; }
            }
        }

        private void SaveUiToConfig()
        {
            _cfg.ModelUnit = (_unit.Text ?? "mm").Trim().ToLowerInvariant();
            _cfg.DetectUnitFromInsunits = _autoUnit.Checked;
            _cfg.Region.IncludeXref = _includeXref.Checked;
            _cfg.Region.IncludeNested = _includeNested.Checked;
            _cfg.Region.MinArea = (double)_minArea.Value * 1000000.0;
            _cfg.Region.GapTolerance = (double)_gap.Value;
            _cfg.Placement.Center = _center.Checked;
            _cfg.Placement.MinFrameGap = (double)_frameGap.Value;
            _cfg.Scale.MarginMm = (double)_margin.Value;
            _cfg.Scale.AllowRotate = _allowRotate.Checked;
            ApplyFrameType();
            ApplyScaleMode();
            _cfg.Save();
        }

        private void ApplyFrameType()
        {
            int i = _frameType.SelectedIndex;
            if (i <= 0)
            {
                // 自动匹配全部图框：清掉固定图框约束，由出图比例模式决定 Priority
                _cfg.Scale.FixedFrame = "";
                if (_cfg.Scale.Priority == 2) _cfg.Scale.Priority = 4;
                return;
            }
            // i>=1 对应 _frameType.Items[i]，动态模板名（A0-H / A3-V / 用户导入模板…）
            string item = _frameType.Items[i] as string;
            string name = item != null && item.StartsWith("指定 ") ? item.Substring(3) : "";
            if (string.IsNullOrEmpty(name)) return;
            // 确认这个名字确实存在于当前模板列表，避免配置残留指向已删模板
            bool found = false;
            if (_cfg.Frames != null)
                for (int k = 0; k < _cfg.Frames.Count; k++)
                    if (_cfg.Frames[k] != null && string.Equals(_cfg.Frames[k].Name, name, StringComparison.OrdinalIgnoreCase))
                    { found = true; break; }
            if (!found) return;
            _cfg.Scale.FixedFrame = name;
            _cfg.Scale.Priority = 2; // 固定图框
        }

        private void ApplyScaleMode()
        {
            // ★ 固定图框模式（矩形即图框）优先：图框类型选了“指定 XXX”时，
            //   比例模式只负责记录比例值，不把 Priority 从 2(固定图框)改成 3(固定比例)。
            bool fixedFrame = _frameType.SelectedIndex > 0;
            ApplySelectedScale(); // 无论哪种模式都记录当前选中的比例分母
            if (fixedFrame) { _cfg.Scale.Priority = 2; return; }
            int i = _scaleMode.SelectedIndex;
            if (i == 0) { _cfg.Scale.Priority = 4; }
            else if (i == 1) { _cfg.Scale.Priority = 4; }
            else if (i == 2) { _cfg.Scale.Priority = 3; }
        }

        private void ApplySelectedScale()
        {
            double den = ParseScale(_scale.Text);
            if (den <= 0) return;
            List<double> list = new List<double>();
            list.Add(den);
            if (_cfg.Scale.Denominators != null)
                for (int i = 0; i < _cfg.Scale.Denominators.Length; i++)
                    if (Math.Abs(_cfg.Scale.Denominators[i] - den) > 1e-9)
                        list.Add(_cfg.Scale.Denominators[i]);
            _cfg.Scale.Denominators = list.ToArray();
            _cfg.Scale.FixedDenominator = den;
        }

        private static double ParseScale(string text)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            string[] p = text.Replace("：", ":").Split(':');
            if (p.Length != 2) return 0;
            double d;
            return double.TryParse(p[1].Trim(), out d) ? d : 0;
        }

        private void OnScan(object sender, EventArgs e)
        {
            if (!EnsureOwner()) return;
            Cursor prevCursor = BeginBusy("正在扫描图纸，请稍候…");
            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                SaveUiToConfig();
                var engOpt = new AutoFrameEngine.EngineOptions {
                    IncludeXref = _includeXref.Checked, IncludeNested = _includeNested.Checked };
                _plan = AutoFrameEngine.BuildPlan(_owner, _cfg, engOpt);
                // 并入之前手动框选区域（手动优先）
                if (_manualRegions.Count > 0)
                    AutoFrameEngine.MergeManualRegions(_plan, _manualRegions, MatchPool(), _cfg);
                RefreshGrid();
                sw.Stop();
                string timing = "，耗时 " + (sw.ElapsedMilliseconds / 1000.0).ToString("0.0") + " 秒";
                _status.Text = _plan.Message + timing;
                AutoFrameLog.Info("扫描完成：" + _plan.Message + timing);
            }
            catch (Exception ex)
            {
                AutoFrameLog.Error("扫描失败", ex);
                MessageBox.Show(this, "扫描失败：" + ex.Message, "自动套图框", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally { EndBusy(prevCursor); }
        }

        /// <summary>
        /// ★ 批量替换图框：扫描全图已有图框（大块参照 + 闭合矩形，不依赖中文块名），
        ///   当作替换区域并入任务列表。执行时先把这些旧框冻结到 K-OLD-FRAME，再插本院新框。
        ///   手动框选补充的区域（_manualRegions）同样并入——自动识别 + 手动补充覆盖全场景。
        /// </summary>
        private void OnScanOldFrames(object sender, EventArgs e)
        {
            if (!EnsureOwner()) return;
            Cursor prevCursor = BeginBusy("正在扫描旧图框，请稍候…");
            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                _replaceMode.Checked = true; // 点「扫描旧图框」即进入替换模式，避免用户忘记勾选
                SaveUiToConfig();
                var scanEntities = GetCachedEntities();
                // 几何判定旧框：幅面宽高比≈√2 + 短边足够大，排除设备块/本院图框/外参照
                List<AFRegion> oldRegions = OldFrameDetector.Detect(scanEntities,
                    OldFrameDetector.DefaultMinShortSide, OldFrameDetector.DefaultAspectTol);
                oldRegions = OldFrameDetector.Dedup(oldRegions, 50);

                _plan = new AutoFrameEngine.Plan();
                // 旧框区域 + 手动补充区域 一起作为替换目标（统一走 MergeManualRegions 的固定比例排版）
                List<AFRegion> targets = new List<AFRegion>();
                for (int i = 0; i < oldRegions.Count; i++) targets.Add(oldRegions[i]);
                for (int i = 0; i < _manualRegions.Count; i++) targets.Add(_manualRegions[i]);
                AutoFrameEngine.MergeManualRegions(_plan, targets, MatchPool(), _cfg);

                // 把旧框区域 Box 记下来供执行时冻结；手动区域也纳入（框内的旧框一起冻结）。
                _replaceBoxes.Clear();
                for (int i = 0; i < targets.Count; i++)
                    if (targets[i] != null && targets[i].Box != null) _replaceBoxes.Add(targets[i].Box.Clone());

                RefreshGrid();
                sw.Stop();
                _status.Text = "识别旧图框 " + oldRegions.Count + " 个 + 手动补充 " + _manualRegions.Count
                             + " 个，耗时 " + (sw.ElapsedMilliseconds / 1000.0).ToString("0.0")
                             + " 秒。请核对任务列表（图框/比例可逐行改），再点「执行替换」。";
                AutoFrameLog.Info("扫描旧图框：" + _status.Text);
                if (oldRegions.Count == 0 && _manualRegions.Count == 0)
                    MessageBox.Show(this, "没有识别到旧图框。请勾选「替换旧图框模式」后用手动框选补充，"
                        + "或确认旧框是块参照/闭合矩形且尺寸接近 A0-A3 幅面。", "自动套图框",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                AutoFrameLog.Error("扫描旧图框失败", ex);
                MessageBox.Show(this, "扫描旧图框失败：" + ex.Message, "自动套图框",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally { EndBusy(prevCursor); }
        }

        /// <summary>耗时操作前先让界面重绘出「请稍候」，避免用户以为程序死掉。</summary>
        private Cursor BeginBusy(string text)
        {
            Cursor prev = this.Cursor;
            _status.Text = text;
            _status.Refresh();
            this.Cursor = Cursors.WaitCursor;
            System.Windows.Forms.Application.DoEvents();
            return prev;
        }

        private void EndBusy(Cursor prev)
        {
            this.Cursor = prev;
        }

        private void OnManualPick(object sender, EventArgs e) { DoPick(false); }
        private void OnContinuousPick(object sender, EventArgs e) { DoPick(true); }

        private void DoPick(bool continuous)
        {
            if (!EnsureOwner()) return;
            SaveUiToConfig();
            var pickOpt = new ManualRegionPicker.PickOptions {
                Continuous = continuous,
                UseEntityBounds = _entityBounds.Checked,
                MmPerUnit = PlacementEngine.UnitToMm(_cfg.ModelUnit),
                // ★ 不在这里扫描：否则首次框选要先卡几秒等全图扫描完才能拖鼠标。
                //   Pick 内部在矩形完成后才懒加载缓存，连续框选也只扫描一次。
                EntityProvider = GetCachedEntities
            };
            try
            {
                using (Ui.StartInteraction(this))
                {
                    var outcome = ManualRegionPicker.Pick(_owner, null, pickOpt, _cfg.Region);
                    for (int i = 0; i < outcome.Regions.Count; i++)
                        _manualRegions.Add(outcome.Regions[i]);
                    _status.Text = outcome.Message;
                }
                // ★ 直接把全部手动区域重建进任务列表（RebuildGridFromManual 内部会 MergeManualRegions）。
                //   删掉旧的 GetRange(0,0) 死代码：它传空列表立刻又被重建覆盖，纯误导。
                RebuildGridFromManual();
            }
            catch (Exception ex)
            {
                AutoFrameLog.Error("框选失败", ex);
                MessageBox.Show(this, "框选失败：" + ex.Message, "自动套图框", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void OnDeleteSelected(object sender, EventArgs e)
        {
            if (_grid.SelectedRows.Count == 0) { _status.Text = "请先选中要删除的区域行。"; return; }
            // 从后往前删，避免索引错位
            List<int> idx = new List<int>();
            foreach (DataGridViewRow row in _grid.SelectedRows) idx.Add(row.Index);
            idx.Sort(); idx.Reverse();
            for (int k = 0; k < idx.Count; k++)
            {
                int i = idx[k];
                if (_plan != null && i >= 0 && i < _plan.Tasks.Count) _plan.Tasks.RemoveAt(i);
                if (i >= 0 && i < _manualRegions.Count) _manualRegions.RemoveAt(i);
            }
            RefreshGrid();
            _status.Text = "已删除 " + idx.Count + " 个区域。";
        }

        private void OnClearRegions(object sender, EventArgs e)
        {
            _manualRegions.Clear();
            if (_plan != null) _plan.Tasks.Clear();
            FramePreview.Clear();
            _grid.Rows.Clear();
            _status.Text = "已清空区域与预览。";
        }

        private void OnPreview(object sender, EventArgs e)
        {
            if (!EnsureOwner()) return;
            if (_plan == null || _plan.Tasks.Count == 0)
            {
                _status.Text = "没有可预览的任务，请先扫描或框选。";
                return;
            }
            try
            {
                using (Ui.StartInteraction(this))
                {
                    FramePreview.Render(AutoFrameEngine.BuildPreview(_plan));
                    if (_plan.Tasks.Count > 0 && _plan.Tasks[0].Region != null && _plan.Tasks[0].Region.Box != null)
                    {
                        AFRect b = _plan.Tasks[0].Region.Box;
                        AcadUtil.ZoomToRect(new Extents2d(
                            new Point2d(b.MinX, b.MinY), new Point2d(b.MaxX, b.MaxY)));
                    }
                }
                _status.Text = "已显示预览：蓝=平面图区域，绿=推荐图框，黄=风险，红=无法匹配。";
            }
            catch (Exception ex)
            {
                AutoFrameLog.Error("预览失败", ex);
                _status.Text = "预览失败：" + ex.Message;
            }
        }

        private void OnExecute(object sender, EventArgs e)
        {
            if (!EnsureOwner()) return;
            if (_plan == null || _plan.Tasks.Count == 0)
            {
                _status.Text = "没有可执行的任务。";
                return;
            }
            // 最终检查：未确认单位 / 无可用模板 / 无法匹配
            // ★ 固定模式用 MatchPool()（含用户指定的未校准导入模板），自动模式用 UsableFrames()。
            string block = "";
            if (MatchPool().Count == 0) block += "没有可用的图框模板；";
            for (int i = 0; i < _plan.Tasks.Count; i++)
                if (_plan.Tasks[i].Include && _plan.Tasks[i].Status == "无法匹配")
                    block += "区域" + _plan.Tasks[i].Seq + "无法匹配；";
            if (!string.IsNullOrEmpty(block))
            {
                MessageBox.Show(this, "执行前检查未通过：" + block + "\n请调整后重试。", "自动套图框",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            int will = 0;
            for (int i = 0; i < _plan.Tasks.Count; i++) if (_plan.Tasks[i].Include) will++;
            if (will == 0) { _status.Text = "没有勾选执行的区域。"; return; }

            // ★ 执行前风险汇总（2026-12-13 全面排查）：装不下 / 图框重叠，必须在点确认前让用户看到。
            string risk = "";
            int over = 0, overlap = 0;
            for (int i = 0; i < _plan.Tasks.Count; i++)
            {
                FrameTask t = _plan.Tasks[i];
                if (!t.Include || t.Placement == null) continue;
                if (!t.Placement.Fits) over++;
                if (t.Placement.RiskOverlap) overlap++;
            }
            if (over > 0) risk += "\n· " + over + " 个图形在当前比例下装不进图框绘图区（图框会套不住图）；";
            if (overlap > 0) risk += "\n· " + overlap + " 个图框相互重叠（居中优先未自动错开）；";
            string confirm = _replaceMode.Checked
                ? "确认替换 " + will + " 个图框？\n旧图框将移到 " + OldFrameReplacer.OldLayer
                  + " 图层（关闭+冻结+禁打印，不删除，可随时恢复），再插本院新框。"
                  + "\n冻结与插入各为一步，共两次 UNDO 可全部撤销。原始平面图不会被移动或缩放。"
                : "确认插入 " + will + " 个图框？原始平面图不会被移动或缩放，一次 UNDO 可整批撤销。";
            if (!string.IsNullOrEmpty(risk))
                confirm += "\n\n⚠ 请核对（预览中标红/黄）：" + risk
                         + "\n建议调整框选或比例后再执行。";
            if (MessageBox.Show(this, confirm, "自动套图框", MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question) != DialogResult.Yes) return;

            try
            {
                // ★ 替换模式：先冻结旧图框（移到 K-OLD-FRAME，关闭+冻结+禁打印，不删除），
                //   再插本院新框。冻结失败不阻断插新框，但明确警告。
                string freezeInfo = "";
                if (_replaceMode.Checked && _replaceBoxes.Count > 0)
                {
                    var fr = OldFrameReplacer.Freeze(_owner, _replaceBoxes,
                        OldFrameDetector.DefaultMinShortSide);
                    freezeInfo = fr.Message;
                    AutoFrameLog.Info("替换模式-" + freezeInfo);
                    for (int i = 0; i < fr.Warnings.Count; i++)
                        AutoFrameLog.Warn(fr.Warnings[i]);
                }

                List<AFPlacement> placements = new List<AFPlacement>();
                for (int i = 0; i < _plan.Tasks.Count; i++)
                    if (_plan.Tasks[i].Include && _plan.Tasks[i].Placement != null)
                        placements.Add(_plan.Tasks[i].Placement);
                var blocks = FrameBlockInserter.CollectExistingBlocks(_owner, _cfg.Frames);
                var res = FrameBlockInserter.Insert(_owner, placements, _cfg.Frames, blocks,
                    new FrameBlockInserter.InsertOptions {
                        Layer = _cfg.FrameLayer, WriteScaleAttr = _cfg.WriteScaleAttr,
                        TemplateFolder = _cfg.TemplateFolder });
                FramePreview.Clear();
                _status.Text = (string.IsNullOrEmpty(freezeInfo) ? "" : freezeInfo + " ") + res.Message;
                if (res.Warnings.Count > 0)
                    MessageBox.Show(this, string.Join("\n", res.Warnings.ToArray()), "执行提示",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                AutoFrameLog.Info("执行" + (_replaceMode.Checked ? "替换" : "套框") + "：" + res.Message);
            }
            catch (Exception ex)
            {
                AutoFrameLog.Error("执行套框失败", ex);
                MessageBox.Show(this, "执行失败：" + ex.Message, "自动套图框", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void OpenTemplateManager(object sender, EventArgs e)
        {
            try
            {
                using (TemplateManagerForm f = new TemplateManagerForm(_owner, _cfg))
                    if (f.ShowDialog(this) == DialogResult.OK) { _cfg.Save(); _status.Text = "模板配置已保存。"; }
            }
            catch (Exception ex)
            {
                AutoFrameLog.Error("模板管理失败", ex);
                _status.Text = "模板管理失败：" + ex.Message;
            }
        }

        private void OnRestoreDefaults(object sender, EventArgs e)
        {
            if (MessageBox.Show(this, "恢复默认设置？自定义模板校准不会被删除。", "自动套图框",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            var frames = _cfg.Frames;
            _cfg = AutoFrameConfig.Default();
            _cfg.Frames = frames;
            LoadConfigToUi();
            _status.Text = "已恢复默认设置。";
        }

        private void OnClose(object sender, EventArgs e)
        {
            FramePreview.Clear();
            Close();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            FramePreview.Clear();
            base.OnFormClosing(e);
        }

        private void GridCellDoubleClick(object sender, DataGridViewCellEventArgs e)
        {
            if (e.RowIndex < 0 || _plan == null || e.RowIndex >= _plan.Tasks.Count) return;
            // ★ 编辑列（图框/比例/执行）不抢双击，否则下拉点不开、单元格进不了编辑态。
            //   缩放视图只保留在「平面图名称」「序号」等非编辑列。
            if (e.ColumnIndex >= 0 && _grid.Columns[e.ColumnIndex].Name == "Frame") return;
            if (e.ColumnIndex >= 0 && _grid.Columns[e.ColumnIndex].Name == "Scale") return;
            if (e.ColumnIndex >= 0 && _grid.Columns[e.ColumnIndex].Name == "Include") return;
            AFRegion r = _plan.Tasks[e.RowIndex].Region;
            if (r == null || r.Box == null) return;
            try
            {
                using (Ui.StartInteraction(this))
                    AcadUtil.ZoomToRect(new Extents2d(
                        new Point2d(r.Box.MinX, r.Box.MinY), new Point2d(r.Box.MaxX, r.Box.MaxY)));
            }
            catch { }
        }

        /// <summary>
        /// ★ 行内编辑核心：用户改了某行的「推荐图框」或「推荐比例」，立即重算该行的匹配+排版+预警，
        ///   不用回 B/C 区改全局再重扫。这样「A1 装不下就地改 A0 / 改 1:150」闭环。
        ///   居中、容量溢出、重叠等预判沿用同一套 Core 逻辑，与扫描时完全一致。
        /// </summary>
        private void GridCellValueChanged(object sender, DataGridViewCellEventArgs e)
        {
            if (_suppressGridEvents || e.RowIndex < 0 || e.ColumnIndex < 0
                || _plan == null || e.RowIndex >= _plan.Tasks.Count) return;
            string col = _grid.Columns[e.ColumnIndex].Name;
            if (col != "Frame" && col != "Scale" && col != "Include") return;
            DataGridViewRow row = _grid.Rows[e.RowIndex];
            FrameTask t = _plan.Tasks[e.RowIndex];

            if (col == "Include")
            {
                bool inc = string.Equals(row.Cells["Include"].Value as string, "是");
                t.Include = inc;
                return;
            }

            // 取当前行的图框名与比例（可能只改了其中一个，另一个从单元格读现值）
            string frameName = row.Cells["Frame"].Value as string ?? "";
            string scaleText = row.Cells["Scale"].Value as string ?? "";
            double den = ParseScale(scaleText);
            if (den <= 0) den = _cfg.Scale.FixedDenominator > 0 ? _cfg.Scale.FixedDenominator : 100;

            // 用该行自己的图框+比例重建匹配，不污染全局 _cfg.Scale（逐行独立）。
            AFScaleOptions opt = _cfg.Scale.Clone();
            opt.Priority = 2;                 // 逐行指定 = 固定图框模式
            opt.FixedFrame = frameName;
            opt.FixedDenominator = den;
            t.Match = ScaleMatcher.Fixed(MatchPool(), opt);
            double mmPerUnit = PlacementEngine.UnitToMm(
                _cfg.DetectUnitFromInsunits ? FrameTemplateManager.DetectUnit(_owner.Database) : _cfg.ModelUnit);
            bool ok = t.Match != null && t.Match.Feasible;
            t.Placement = ok ? PlacementEngine.Direct(t.Region, t.Match, mmPerUnit)
                             : new AFPlacement { RegionId = t.Region.Id };
            t.Status = ok ? "已匹配" : "无法匹配";

            // 重算说明：回退/溢出/居中基准/重叠，全部汇总到 Note 供表格显示。
            string note = ok ? t.Match.Note : (t.Match == null ? "无匹配方案" : t.Match.Note);
            if (ok)
            {
                if (!t.Placement.Fits)
                    note += "（⚠图形超出绘图区，" + den.ToString("0") + " 比例装不下，建议换大图框或改小比例分母）";
                note += "（居中于" + (t.Placement.CenterBasis == "graphics" ? "图形" : "框选区") + "）";
            }
            t.Note = note;

            RecalcOverlapWarnings();
            // 只刷新文本/颜色，不重建整表（重建会丢当前编辑焦点、触发连锁）。
            _suppressGridEvents = true;
            try
            {
                row.Cells["Status"].Value = t.Status;
                row.Cells["Note"].Value = t.Note;
                row.Cells["Rot"].Value = t.Placement != null && t.Placement.Rotated ? "横(转90)" : "横";
                row.DefaultCellStyle.BackColor = (!ok || !t.Placement.Fits)
                    ? Color.FromArgb(255, 224, 224)
                    : (t.Placement.RiskOverlap ? Color.FromArgb(255, 246, 214) : Color.White);
            }
            finally { _suppressGridEvents = false; }

            // 预览同步刷新（不缩放视图）
            try { FramePreview.Render(AutoFrameEngine.BuildPreview(_plan)); }
            catch { }
            _status.Text = "已按本行设置重算：" + (t.Match != null ? t.Match.FrameName + " 1:" + den.ToString("0") : "无匹配");
        }

        /// <summary>改行后重跑重叠检测，把 ⚠重叠 写回 Note（居中优先，不平移）。</summary>
        private void RecalcOverlapWarnings()
        {
            if (_plan == null) return;
            // 先清掉旧的重叠标记，避免反复叠加
            for (int i = 0; i < _plan.Tasks.Count; i++)
                if (_plan.Tasks[i].Placement != null)
                {
                    _plan.Tasks[i].Placement.RiskOverlap = false;
                    string n = _plan.Tasks[i].Note;
                    const string tag = "（⚠图框重叠，居中优先未平移）";
                    if (n.EndsWith(tag)) _plan.Tasks[i].Note = n.Substring(0, n.Length - tag.Length);
                }
            List<AFPlacement> mp = new List<AFPlacement>();
            for (int i = 0; i < _plan.Tasks.Count; i++)
                if (_plan.Tasks[i].Include && _plan.Tasks[i].Placement != null
                    && _plan.Tasks[i].Placement.FrameBox != null
                    && !string.IsNullOrEmpty(_plan.Tasks[i].Placement.CenterBasis))
                    mp.Add(_plan.Tasks[i].Placement);
            if (mp.Count < 2) return;
            int overlaps = PlacementEngine.MarkOverlaps(mp, _cfg.Placement.MinFrameGap);
            if (overlaps <= 0) return;
            for (int i = 0; i < _plan.Tasks.Count; i++)
                if (_plan.Tasks[i].Placement != null && _plan.Tasks[i].Placement.RiskOverlap)
                    _plan.Tasks[i].Note += "（⚠图框重叠，居中优先未平移）";
        }

        /// <summary>下拉列不允许空图框名落库（空值退回旧值），避免无效匹配。</summary>
        private void GridCellValidating(object sender, DataGridViewCellValidatingEventArgs e)
        {
            if (_suppressGridEvents || e.RowIndex < 0 || e.ColumnIndex < 0
                || _grid.Columns[e.ColumnIndex].Name != "Scale") return;
            string v = e.FormattedValue as string ?? "";
            if (ParseScale(v) <= 0)
            {
                _status.Text = "比例格式应为 1:100 这种形式，已忽略无效输入。";
                e.Cancel = true;
            }
        }

        private bool EnsureOwner()
        {
            try
            {
                foreach (Document d in AcCore.DocumentManager)
                    if (d == _owner) return true;
            }
            catch { }
            MessageBox.Show(this, "采集图框所在的 DWG 已关闭；请重新打开后再次打开本窗口。",
                "自动套图框", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return false;
        }

        private List<AFFrameSpec> UsableFrames()
        {
            List<AFFrameSpec> res = new List<AFFrameSpec>();
            if (_cfg.Frames == null) return res;
            for (int i = 0; i < _cfg.Frames.Count; i++)
                if (_cfg.Frames[i] != null && _cfg.Frames[i].Calibrated) res.Add(_cfg.Frames[i]);
            return res;
        }

        /// <summary>
        /// 固定图框模式的匹配模板池：返回全部模板（含未校准的导入真 dwg 模板）。
        /// ★ 用户显式指定了图框名就尊重选择——导入模板自带实测外框、绑定真实图框 dwg，
        ///   不该被“未校准”闸门挡掉导致静默回退 A1-H（真机截图“指定 A0 却显示 A1”实锤）。
        ///   自动匹配模式仍用 UsableFrames()（只放行已校准，防止拿纸张名义尺寸套错）。
        /// </summary>
        private List<AFFrameSpec> MatchPool()
        {
            if (_cfg.Scale != null && _cfg.Scale.Priority == 2)
                return _cfg.Frames == null ? new List<AFFrameSpec>() : _cfg.Frames;
            return UsableFrames();
        }

        private List<AFEntity> _entityCache;
        private List<AFEntity> GetCachedEntities()
        {
            if (_entityCache != null) return _entityCache;
            FrameLibrary lib = null;
            try { lib = FrameLibrary.Load(); } catch { }
            var scan = DrawingScanner.Scan(_owner, lib, _includeXref.Checked, _includeNested.Checked);
            _entityCache = scan.Entities;
            return _entityCache;
        }

        private void RefreshGrid()
        {
            _suppressGridEvents = true;
            try
            {
                _grid.Rows.Clear();
                _grid.Columns.Clear();
                _grid.Columns.Add("Seq", "序号");
                _grid.Columns.Add("Src", "来源");
                _grid.Columns.Add("Name", "平面图名称");
                _grid.Columns.Add("W", "宽(mm)");
                _grid.Columns.Add("H", "高(mm)");

                // ★ 行内可编辑：图框列列出全部模板（含导入的未校准真 dwg 模板），比例列列出 11 档。
                //   用户框选范围 A1 装不下时，可直接在本行改选 A0 / 改比例，无需回 B 区重扫。
                DataGridViewComboBoxColumn colFrame = new DataGridViewComboBoxColumn();
                colFrame.Name = "Frame"; colFrame.HeaderText = "推荐图框(可改)";
                colFrame.Items.Add("");
                if (_cfg.Frames != null)
                    for (int f = 0; f < _cfg.Frames.Count; f++)
                        if (_cfg.Frames[f] != null && !string.IsNullOrEmpty(_cfg.Frames[f].Name))
                            if (!colFrame.Items.Contains(_cfg.Frames[f].Name)) colFrame.Items.Add(_cfg.Frames[f].Name);
                colFrame.DisplayStyle = DataGridViewComboBoxDisplayStyle.ComboBox;
                colFrame.FlatStyle = FlatStyle.Flat;
                _grid.Columns.Add(colFrame);

                DataGridViewComboBoxColumn colScale = new DataGridViewComboBoxColumn();
                colScale.Name = "Scale"; colScale.HeaderText = "推荐比例(可改)";
                for (int s = 0; s < ScaleList.Length; s++) colScale.Items.Add(ScaleList[s]);
                colScale.DisplayStyle = DataGridViewComboBoxDisplayStyle.ComboBox;
                colScale.FlatStyle = FlatStyle.Flat;
                _grid.Columns.Add(colScale);

                _grid.Columns.Add("Rot", "方向");
                _grid.Columns.Add("Status", "状态");
                _grid.Columns.Add("Note", "说明/预警");
                _grid.Columns.Add("Include", "执行");

                if (_plan == null) return;
                for (int i = 0; i < _plan.Tasks.Count; i++)
                {
                    FrameTask t = _plan.Tasks[i];
                    string frameName = t.Match != null ? t.Match.FrameName : "";
                    string scaleText = t.Match != null ? "1:" + t.Match.Denominator.ToString("0") : "";
                    // 若当前值不在下拉项里（如历史匹配名），补进去，避免 DataGridView 校验报错。
                    if (!string.IsNullOrEmpty(frameName) && !colFrame.Items.Contains(frameName)) colFrame.Items.Add(frameName);
                    if (!string.IsNullOrEmpty(scaleText) && !colScale.Items.Contains(scaleText)) colScale.Items.Add(scaleText);
                    int row = _grid.Rows.Add(
                        t.Seq.ToString(),
                        t.Region.Source == "manual" ? "手动框选" : "自动识别",
                        t.Region.Name,
                        t.Region.Width.ToString("0"),
                        t.Region.Height.ToString("0"),
                        frameName,
                        scaleText,
                        t.Placement != null && t.Placement.Rotated ? "横(转90)" : "横",
                        t.Status,
                        t.Note,
                        t.Include ? "是" : "否");
                    _grid.Rows[row].Tag = i;
                    // 风险行标色：装不下=浅红，重叠=浅黄，让预览之外的表格也能一眼看到。
                    if (t.Placement != null && !t.Placement.Fits)
                        _grid.Rows[row].DefaultCellStyle.BackColor = Color.FromArgb(255, 224, 224);
                    else if (t.Placement != null && t.Placement.RiskOverlap)
                        _grid.Rows[row].DefaultCellStyle.BackColor = Color.FromArgb(255, 246, 214);
                }
            }
            finally { _suppressGridEvents = false; }
        }

        private void RebuildGridFromManual()
        {
            if (_plan == null)
            {
                _plan = new AutoFrameEngine.Plan();
                _plan.Message = "手动框选区域";
            }
            _plan.Tasks.Clear();
            AutoFrameEngine.MergeManualRegions(_plan, _manualRegions, MatchPool(), _cfg);
            RefreshGrid();
        }
    }
}
