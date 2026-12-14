using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using LiteMonitor.Diagnostics;
using LiteMonitor.src.Core;
using LiteMonitor.src.UI.Controls;

namespace LiteMonitor.src.UI.SettingsPage
{
    /// <summary>
    /// 诊断中心页面：模块快照、事件时间线、详情、导出四个区域。
    /// 只读；1 Hz 刷新，不触发额外采样。
    /// </summary>
    public sealed class DiagnosticPage : SettingsPageBase, IThemeRefreshable
    {
        private readonly System.Windows.Forms.Timer _refreshTimer;
        private readonly System.Windows.Forms.Timer _filterDebounceTimer;
        private string? _lastModulesSignature;
        private string? _lastEventsSignature;
        private int _lastFilteredModuleCount;
        private int _lastFilteredEventCount;
        private readonly Panel _header;
        private readonly Label _titleLabel;
        private readonly Label _subtitleLabel;
        private readonly FlowLayoutPanel _toolbar;
        private readonly LiteButton _btnRefresh;
        private readonly LiteButton _btnRescan;
        private readonly LiteButton _btnExport;
        private readonly Panel _filterBar;
        private readonly Label _filterLabel;
        private readonly TextBox _filter;
        private readonly SplitContainer _mainSplit;
        private readonly SplitContainer _upperSplit;
        private readonly ListView _modules;
        private readonly ListView _events;
        private readonly TextBox _details;
        private readonly Label _status;
        private readonly DiagnosticPackageService _packageService = new();
        private bool _refreshing;
        private bool _statusIsError;
        private bool _adjustingSplitters;
        private bool _userMovedMain;
        private bool _userMovedUpper;

        public DiagnosticPage()
        {
            BackColor = UIColors.MainBg;
            ForeColor = UIColors.TextMain;
            Padding = UIUtils.S(new Padding(20, 14, 20, 14));

            _header = new Panel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = UIColors.MainBg,
                Padding = UIUtils.S(new Padding(0, 0, 0, 8)),
            };
            _subtitleLabel = new Label
            {
                Text = LanguageManager.T("Menu.DiagSubtitle"),
                Dock = DockStyle.Top,
                AutoSize = true,
                Font = UIFonts.Regular(8.5F),
                ForeColor = UIColors.TextSub,
                BackColor = Color.Transparent,
                Padding = UIUtils.S(new Padding(0, 4, 0, 0)),
            };
            _titleLabel = new Label
            {
                Text = LanguageManager.T("Menu.DiagTitle"),
                Dock = DockStyle.Top,
                AutoSize = true,
                Font = UIFonts.Bold(10.5F),
                ForeColor = UIColors.TextMain,
                BackColor = Color.Transparent,
            };
            _header.Controls.Add(_subtitleLabel);
            _header.Controls.Add(_titleLabel);

            _toolbar = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true,
                BackColor = UIColors.MainBg,
                Margin = new Padding(0),
                Padding = UIUtils.S(new Padding(0, 0, 0, 8)),
            };
            _btnRefresh = MakeButton("Menu.DiagRefresh");
            _btnRescan = MakeButton("Menu.DiagRescan");
            _btnExport = MakeButton("Menu.DiagExport");
            _btnRefresh.Click += (_, _) => RefreshView(force: true);
            _btnRescan.Click += async (_, _) => await RescanHardwareAsync();
            _btnExport.Click += (_, _) => ExportPackage();
            _toolbar.Controls.AddRange(new Control[] { _btnRefresh, _btnRescan, _btnExport });

            _filterBar = new Panel
            {
                Dock = DockStyle.Top,
                Height = UIUtils.S(34),
                BackColor = UIColors.MainBg,
                Padding = UIUtils.S(new Padding(0, 2, 0, 6)),
            };
            _filterLabel = new Label
            {
                Text = LanguageManager.T("Menu.DiagFilter"),
                Dock = DockStyle.Left,
                Width = UIUtils.S(64),
                TextAlign = ContentAlignment.MiddleLeft,
                Font = UIFonts.Regular(9F),
                ForeColor = UIColors.TextSub,
                BackColor = Color.Transparent,
            };
            _filter = new TextBox
            {
                Dock = DockStyle.Fill,
                BorderStyle = BorderStyle.FixedSingle,
                Font = UIFonts.Regular(9F),
                BackColor = UIColors.InputBg,
                ForeColor = UIColors.InputText,
                PlaceholderText = LanguageManager.T("Menu.DiagFilterPlaceholder"),
            };
            _filterDebounceTimer = new System.Windows.Forms.Timer { Interval = 150 };
            _filterDebounceTimer.Tick += (_, _) =>
            {
                _filterDebounceTimer.Stop();
                if (!IsDisposed) RefreshView();
            };
            _filter.TextChanged += (_, _) =>
            {
                _filterDebounceTimer.Stop();
                _filterDebounceTimer.Start();
            };
            _filter.KeyDown += (_, e) =>
            {
                if (e.KeyCode != Keys.Escape) return;
                _filterDebounceTimer.Stop();
                _filter.Clear();
                RefreshView();
                e.SuppressKeyPress = true;
            };
            _filterBar.Controls.Add(_filter);
            _filterBar.Controls.Add(_filterLabel);

            _mainSplit = new SplitContainer
            {
                Dock = DockStyle.Fill,
                Orientation = Orientation.Horizontal,
                Panel1MinSize = 40,
                Panel2MinSize = 40,
                SplitterWidth = Math.Max(4, UIUtils.S(5)),
                BackColor = UIColors.Border,
            };
            _mainSplit.Panel1.BackColor = UIColors.MainBg;
            _mainSplit.Panel2.BackColor = UIColors.MainBg;

            _upperSplit = new SplitContainer
            {
                Dock = DockStyle.Fill,
                Orientation = Orientation.Vertical,
                Panel1MinSize = 40,
                Panel2MinSize = 40,
                SplitterWidth = Math.Max(4, UIUtils.S(5)),
                BackColor = UIColors.Border,
            };
            _upperSplit.Panel1.BackColor = UIColors.MainBg;
            _upperSplit.Panel2.BackColor = UIColors.MainBg;

            _mainSplit.SplitterMoved += (_, _) => { if (!_adjustingSplitters) _userMovedMain = true; };
            _upperSplit.SplitterMoved += (_, _) => { if (!_adjustingSplitters) _userMovedUpper = true; };
            _mainSplit.SizeChanged += (_, _) => AdjustSplitters();
            _upperSplit.SizeChanged += (_, _) => AdjustSplitters();

            _modules = CreateList(new[] { "Menu.DiagColModule", "Menu.DiagColState", "Menu.DiagColReason", "Menu.DiagColSummary" });
            _modules.SelectedIndexChanged += (_, _) => ShowSelectedModule();
            _details = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Both,
                WordWrap = false,
                BorderStyle = BorderStyle.FixedSingle,
                Font = UIFonts.Regular(8.5F),
                BackColor = UIColors.CardBg,
                ForeColor = UIColors.TextMain,
            };
            _upperSplit.Panel1.Controls.Add(_modules);
            _upperSplit.Panel2.Controls.Add(_details);

            _events = CreateList(new[] { "Menu.DiagColTime", "Menu.DiagColSeverity", "Menu.DiagColModule", "Menu.DiagColReason", "Menu.DiagColCount" });
            _mainSplit.Panel1.Controls.Add(_upperSplit);
            _mainSplit.Panel2.Controls.Add(_events);

            _status = new Label
            {
                Dock = DockStyle.Bottom,
                Height = UIUtils.S(24),
                TextAlign = ContentAlignment.MiddleLeft,
                Font = UIFonts.Regular(8.5F),
                ForeColor = UIColors.TextSub,
                BackColor = UIColors.MainBg,
            };

            Controls.Add(_mainSplit);
            Controls.Add(_status);
            Controls.Add(_filterBar);
            Controls.Add(_toolbar);
            Controls.Add(_header);
            _mainSplit.BringToFront();

            _refreshTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            _refreshTimer.Tick += (_, _) => RefreshView();
        }

        private void AdjustSplitters()
        {
            if (_adjustingSplitters || IsDisposed) return;
            _adjustingSplitters = true;
            try
            {
                if (!_userMovedMain &&
                    _mainSplit.Height > _mainSplit.Panel1MinSize + _mainSplit.Panel2MinSize + _mainSplit.SplitterWidth)
                {
                    int min = _mainSplit.Panel1MinSize;
                    int max = _mainSplit.Height - _mainSplit.Panel2MinSize - _mainSplit.SplitterWidth;
                    if (max >= min)
                    {
                        _mainSplit.SplitterDistance = Math.Clamp((int)(_mainSplit.Height * 0.58), min, max);
                    }
                }

                if (!_userMovedUpper &&
                    _upperSplit.Width > _upperSplit.Panel1MinSize + _upperSplit.Panel2MinSize + _upperSplit.SplitterWidth)
                {
                    int min = _upperSplit.Panel1MinSize;
                    int max = _upperSplit.Width - _upperSplit.Panel2MinSize - _upperSplit.SplitterWidth;
                    if (max >= min)
                    {
                        _upperSplit.SplitterDistance = Math.Clamp((int)(_upperSplit.Width * 0.56), min, max);
                    }
                }
            }
            finally
            {
                _adjustingSplitters = false;
            }
        }

        private static LiteButton MakeButton(string textKey)
        {
            string text = LanguageManager.T(textKey);
            var btn = new LiteButton(text, false);
            UpdateButtonWidth(btn);
            btn.Margin = UIUtils.S(new Padding(0, 0, 6, 4));
            return btn;
        }

        private static void UpdateButtonWidth(LiteButton btn)
        {
            int w = TextRenderer.MeasureText(btn.Text, btn.Font).Width + UIUtils.S(22);
            btn.Size = new Size(Math.Max(UIUtils.S(76), w), UIUtils.S(28));
        }

        public void ApplyTheme()
        {
            BackColor = UIColors.MainBg;
            ForeColor = UIColors.TextMain;
            _header.BackColor = UIColors.MainBg;
            _titleLabel.ForeColor = UIColors.TextMain;
            _subtitleLabel.ForeColor = UIColors.TextSub;
            _toolbar.BackColor = UIColors.MainBg;
            _filterBar.BackColor = UIColors.MainBg;
            _filterLabel.ForeColor = UIColors.TextSub;
            _filter.BackColor = UIColors.InputBg;
            _filter.ForeColor = UIColors.InputText;
            _mainSplit.BackColor = UIColors.Border;
            _mainSplit.Panel1.BackColor = UIColors.MainBg;
            _mainSplit.Panel2.BackColor = UIColors.MainBg;
            _upperSplit.BackColor = UIColors.Border;
            _upperSplit.Panel1.BackColor = UIColors.MainBg;
            _upperSplit.Panel2.BackColor = UIColors.MainBg;
            _modules.BackColor = UIColors.CardBg;
            _modules.ForeColor = UIColors.TextMain;
            _details.BackColor = UIColors.CardBg;
            _details.ForeColor = UIColors.TextMain;
            _events.BackColor = UIColors.CardBg;
            _events.ForeColor = UIColors.TextMain;
            _status.BackColor = UIColors.MainBg;
            _status.ForeColor = _statusIsError ? UIColors.TextCrit : UIColors.TextSub;
            Invalidate(true);
        }

        private void SyncLocalizedTexts()
        {
            _titleLabel.Text = LanguageManager.T("Menu.DiagTitle");
            _subtitleLabel.Text = LanguageManager.T("Menu.DiagSubtitle");
            _btnRefresh.Text = LanguageManager.T("Menu.DiagRefresh");
            _btnRescan.Text = LanguageManager.T("Menu.DiagRescan");
            _btnExport.Text = LanguageManager.T("Menu.DiagExport");
            foreach (var btn in new[] { _btnRefresh, _btnRescan, _btnExport })
                UpdateButtonWidth(btn);

            _filterLabel.Text = LanguageManager.T("Menu.DiagFilter");
            _filter.PlaceholderText = LanguageManager.T("Menu.DiagFilterPlaceholder");

            if (_modules.Columns.Count >= 4)
            {
                _modules.Columns[0].Text = LanguageManager.T("Menu.DiagColModule");
                _modules.Columns[1].Text = LanguageManager.T("Menu.DiagColState");
                _modules.Columns[2].Text = LanguageManager.T("Menu.DiagColReason");
                _modules.Columns[3].Text = LanguageManager.T("Menu.DiagColSummary");
            }
            if (_events.Columns.Count >= 5)
            {
                _events.Columns[0].Text = LanguageManager.T("Menu.DiagColTime");
                _events.Columns[1].Text = LanguageManager.T("Menu.DiagColSeverity");
                _events.Columns[2].Text = LanguageManager.T("Menu.DiagColModule");
                _events.Columns[3].Text = LanguageManager.T("Menu.DiagColReason");
                _events.Columns[4].Text = LanguageManager.T("Menu.DiagColCount");
            }
        }

        public override void OnShow()
        {
            base.OnShow();
            SyncLocalizedTexts();
            AdjustSplitters();
            RefreshView();
            _refreshTimer.Start();
        }

        public override void OnHide()
        {
            _refreshTimer.Stop();
        }

        internal bool IsRefreshTimerRunning => _refreshTimer.Enabled;

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (IsDisposed) return;

            if (Visible)
            {
                RefreshView();
                _refreshTimer.Start();
            }
            else
            {
                _refreshTimer.Stop();
            }
        }

        protected override void OnParentChanged(EventArgs e)
        {
            base.OnParentChanged(e);
            // 真实设置页导航用 Controls.Clear 摘下页面，Parent 变 null
            // 而 Visible 可能仍为 true；Parent 为空即停止轮询。
            if (Parent is null && !IsDisposed)
            {
                _refreshTimer.Stop();
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _filterDebounceTimer.Stop();
                _filterDebounceTimer.Dispose();
                _refreshTimer.Stop();
                _refreshTimer.Dispose();
            }
            base.Dispose(disposing);
        }

        private static ListView CreateList(string[] columnKeys)
        {
            var list = new ListView
            {
                Dock = DockStyle.Fill,
                View = View.Details,
                FullRowSelect = true,
                GridLines = true,
                HideSelection = false,
                MultiSelect = false,
                BorderStyle = BorderStyle.FixedSingle,
                BackColor = UIColors.CardBg,
                ForeColor = UIColors.TextMain,
                Font = UIFonts.Regular(9F),
            };
            foreach (string key in columnKeys) list.Columns.Add(LanguageManager.T(key), UIUtils.S(115));
            return list;
        }

        private void RefreshView(bool force = false)
        {
            if (_refreshing || IsDisposed) return;
            _refreshing = true;
            try
            {
                DiagnosticSnapshot snapshot;
                try
                {
                    snapshot = DiagnosticHub.Current.SnapshotProvider();
                }
                catch (Exception ex)
                {
                    _statusIsError = true;
                    _status.Text = string.Format(LanguageManager.T("Menu.DiagSnapshotFailed"), ex.GetType().Name);
                    _status.ForeColor = UIColors.TextCrit;
                    return;
                }

                string filter = _filter.Text.Trim();
                string moduleSig = BuildModulesSignature(snapshot.Modules, filter);
                int moduleCount = _lastFilteredModuleCount;
                if (force || !string.Equals(moduleSig, _lastModulesSignature, StringComparison.Ordinal))
                {
                    string? selectedModule = _modules.SelectedItems.Count > 0
                        ? _modules.SelectedItems[0].Text
                        : null;
                    moduleCount = 0;
                    _modules.BeginUpdate();
                    _modules.Items.Clear();
                    foreach (DiagnosticModuleSnapshot module in snapshot.Modules)
                    {
                        if (!MatchesFilter(filter, module.Module, module.State.ToString(),
                                module.ReasonCode, module.Summary)) continue;
                        var item = new ListViewItem(module.Module) { Tag = module };
                        item.SubItems.Add(module.State.ToString());
                        item.SubItems.Add(module.ReasonCode ?? string.Empty);
                        item.SubItems.Add(module.Summary ?? string.Empty);
                        _modules.Items.Add(item);
                        moduleCount++;
                    }
                    _modules.EndUpdate();

                    if (selectedModule != null)
                    {
                        ListViewItem? restored = _modules.Items
                            .Cast<ListViewItem>()
                            .FirstOrDefault(item => string.Equals(item.Text, selectedModule, StringComparison.Ordinal));
                        if (restored != null)
                        {
                            restored.Selected = true;
                            restored.Focused = true;
                            _modules.EnsureVisible(restored.Index);
                            ShowSelectedModule();
                        }
                        else
                        {
                            _details.Clear();
                        }
                    }

                    _lastModulesSignature = moduleSig;
                    _lastFilteredModuleCount = moduleCount;
                }

                IReadOnlyList<DiagnosticEvent> events = DiagnosticHub.Current.Store.Snapshot();
                string eventSig = BuildEventsSignature(events, DiagnosticHub.Current.Store.DroppedCount, filter);
                int eventCount = _lastFilteredEventCount;
                if (force || !string.Equals(eventSig, _lastEventsSignature, StringComparison.Ordinal))
                {
                    eventCount = 0;
                    _events.BeginUpdate();
                    _events.Items.Clear();
                    foreach (DiagnosticEvent evt in events)
                    {
                        if (!MatchesFilter(filter, evt.Module, evt.Severity.ToString(),
                                evt.ReasonCode, evt.Context == null ? null : string.Join(" ", evt.Context.Keys))) continue;
                        var item = new ListViewItem(evt.UtcTime.ToLocalTime().ToString("HH:mm:ss"));
                        item.SubItems.Add(evt.Severity.ToString());
                        item.SubItems.Add(evt.Module);
                        item.SubItems.Add(evt.ReasonCode);
                        item.SubItems.Add(evt.RepeatCount.ToString());
                        _events.Items.Add(item);
                        eventCount++;
                    }
                    _events.EndUpdate();
                    _lastEventsSignature = eventSig;
                    _lastFilteredEventCount = eventCount;
                }

                _statusIsError = false;
                _status.ForeColor = UIColors.TextSub;
                string statusText = string.Format(
                    LanguageManager.T("Menu.DiagStatusFormat"),
                    snapshot.CapturedAtUtc.ToLocalTime().ToString("HH:mm:ss"),
                    moduleCount,
                    snapshot.Modules.Count,
                    eventCount,
                    events.Count,
                    DiagnosticHub.Current.Store.DroppedCount);
                if (!string.Equals(_status.Text, statusText, StringComparison.Ordinal))
                {
                    _status.Text = statusText;
                }
            }
            finally
            {
                _refreshing = false;
            }
        }

        private static string BuildModulesSignature(IReadOnlyList<DiagnosticModuleSnapshot> modules, string filter)
        {
            var sb = new System.Text.StringBuilder(128);
            sb.Append(filter).Append('#').Append(modules.Count);
            for (int i = 0; i < modules.Count; i++)
            {
                var m = modules[i];
                sb.Append('|').Append(m.Module)
                  .Append(':').Append((int)m.State)
                  .Append(':').Append(m.ReasonCode)
                  .Append(':').Append(m.Summary)
                  .Append(':').Append(m.ObservedAtUtc.Ticks);
            }
            return sb.ToString();
        }

        private static string BuildEventsSignature(IReadOnlyList<DiagnosticEvent> events, long droppedCount, string filter)
        {
            if (events.Count == 0) return $"{filter}#0#{droppedCount}";
            var first = events[0];
            var last = events[^1];
            return $"{filter}#{events.Count}#{droppedCount}|{first.UtcTime.Ticks}:{first.RepeatCount}|{last.UtcTime.Ticks}:{last.Module}:{last.ReasonCode}:{last.RepeatCount}";
        }

        private static bool MatchesFilter(string filter, params string?[] fields)
        {
            if (string.IsNullOrWhiteSpace(filter)) return true;
            foreach (string? field in fields)
            {
                if (field != null && field.Contains(filter, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private void ShowSelectedModule()
        {
            if (_modules.SelectedItems.Count == 0) return;
            if (_modules.SelectedItems[0].Tag is not DiagnosticModuleSnapshot module)
            {
                _details.Text = string.Empty;
                return;
            }

            var lines = new List<string>
            {
                LanguageManager.T("Menu.DiagDetailModule") + ": " + module.Module,
                LanguageManager.T("Menu.DiagDetailState") + ": " + module.State,
                LanguageManager.T("Menu.DiagDetailReason") + ": " + (module.ReasonCode ?? string.Empty),
                LanguageManager.T("Menu.DiagDetailSummary") + ": " + (module.Summary ?? string.Empty),
                LanguageManager.T("Menu.DiagDetailObserved") + ": " + module.ObservedAtUtc.ToLocalTime().ToString("O"),
                string.Empty,
                LanguageManager.T("Menu.DiagDetailFacts") + ":",
            };
            foreach (KeyValuePair<string, string> pair in module.Facts)
                lines.Add($"  {pair.Key} = {pair.Value}");
            _details.Text = string.Join(Environment.NewLine, lines);
        }

        private async Task RescanHardwareAsync()
        {
            if (UI?.HardwareClient == null) return;
            string title = LanguageManager.T("Menu.DiagTitle");
            try
            {
                var result = await UI.HardwareClient.RequestFullRescanAsync();
                DiagnosticHub.Current.Record(
                    "sampling",
                    result.Accepted ? DiagnosticSeverity.Info : DiagnosticSeverity.Warning,
                    result.Accepted ? "manual-rescan" : "manual-rescan-rejected",
                    context: new Dictionary<string, string>
                    {
                        ["operationId"] = result.OperationId,
                        ["state"] = result.State.ToString(),
                        ["failureReason"] = result.FailureReason ?? string.Empty,
                    });
                MessageBox.Show(
                    result.Accepted
                        ? string.Format(LanguageManager.T("Menu.DiagRescanRequested"), result.State)
                        : string.Format(LanguageManager.T("Menu.DiagRescanRejected"), result.FailureReason),
                    title, MessageBoxButtons.OK,
                    result.Accepted ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
                RefreshView();
            }
            catch (Exception ex)
            {
                DiagnosticHub.Current.Record("sampling", DiagnosticSeverity.Error, "manual-rescan-failed",
                    context: new Dictionary<string, string> { ["error"] = ex.GetType().Name });
                MessageBox.Show(string.Format(LanguageManager.T("Menu.DiagRescanFailed"), ex.GetType().Name),
                    title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void ExportPackage()
        {
            string title = LanguageManager.T("Menu.DiagTitle");
            DiagnosticSnapshot snapshot;
            try
            {
                snapshot = DiagnosticHub.Current.SnapshotProvider();
            }
            catch (Exception ex)
            {
                MessageBox.Show(string.Format(LanguageManager.T("Menu.DiagSnapshotFailed"), ex.GetType().Name),
                    title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            IReadOnlyList<DiagnosticEvent> events = DiagnosticHub.Current.Store.Snapshot();
            var input = new DiagnosticPackageInput(
                snapshot,
                events,
                Application.ProductVersion,
                DiagnosticHub.Current.Store.DroppedCount,
                DiagnosticHub.Current.Store.RejectedCount);
            DiagnosticPackagePreview preview = _packageService.CreatePreview(input);

            using var dialog = new SaveFileDialog
            {
                Title = LanguageManager.T("Menu.DiagExportTitle"),
                FileName = preview.FileName,
                Filter = LanguageManager.T("Menu.DiagExportFilter"),
                AddExtension = true,
                OverwritePrompt = true,
            };
            if (dialog.ShowDialog(FindForm()) != DialogResult.OK) return;

            DiagnosticPackageExportResult result = _packageService.Export(dialog.FileName, input);
            MessageBox.Show(
                result.Success
                    ? string.Format(LanguageManager.T("Menu.DiagExportSaved"), result.Bytes)
                    : string.Format(LanguageManager.T("Menu.DiagExportFailed"), result.ErrorCode),
                title,
                MessageBoxButtons.OK,
                result.Success ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        }
    }
}
