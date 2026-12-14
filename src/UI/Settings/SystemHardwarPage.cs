using LiteMonitor.SystemServices; // B3:应用层硬件网关
using System;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using System.Linq;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using LiteMonitor.src.Core;
using LiteMonitor.src.SystemServices;
using LiteMonitor.src.SystemServices.NetworkTraffic;
using LiteMonitor.src.UI.Controls;

namespace LiteMonitor.src.UI.SettingsPage
{
    public class SystemHardwarPage : SettingsPageBase, IThemeRefreshable
    {
        private Panel _container;
        
        // ★★★ 修复：类型更正为 LiteComboBox ★★★
        // ★★★ 这几个下拉框都在构造函数里经 InitializeUI() → CreateSourceCard() 链创建，
        //   编译器看不到这条赋值链，于是在构造函数出口（44 行）报 CS8618。
        //   ★ 运行时它们在构造函数返回前一定已赋值，`= null!` 只是声明占位，运行期行为不变。
        //   ★ 与本文件下方 _cbGpuCount 的既有写法保持一致。
        private LiteComboBox _cbDisk = null!, _cbNet = null!, _cbGpu = null!, _cbMobo = null!, _cbDiskProbe = null!;
        private LiteComboBox _cbFanCpu = null!, _cbFanPump = null!, _cbFanCase = null!;
        private LiteCheck _ipExclusionToggle = null!;
        private Label? _runtimeCapabilityLabel;
        private Panel? _ipPanel;
        private Label? _ipCaption;
        private LiteSettingsGroup _advancedSensorsGroup = null!;
        private LiteSettingsGroup _diskProbeGroup = null!;
        private LiteSettingsGroup _ipExclusionGroup = null!;
        private LiteSettingsGroup _calibrationGroup = null!;
        private bool _initialExpandApplied;

        // ★ [#166] CPU 电压来源下拉（枚举**已发布**的候选，保存稳定传感器标识）
        //   在 CreateSourceCard() 里赋值，同上，用 `= null!` 占位。
        private LiteComboBox _cbCpuVoltage = null!;

        // ★ 实际检测到的显卡数量, 决定「监控显卡数量」下拉的可选上限 ★
        private int _detectedGpuCount = 0;

        // ★「监控显卡数量」下拉的句柄: 构造时拿不到真实卡数, 拿到之后再收窄选项 ★
        //   (CreateSourceCard() 在构造函数里就会被调用, 编译器看不到这条赋值链, 故显式抑制)
        private LiteComboBox _cbGpuCount = null!;

        // ★ 程序化改动下拉选项时抑制回调 ★
        //   真正会触发 SelectedIndexChanged 的是后面的 `SelectedIndex = cur - 1` 赋值;
        //   实测 `Items.Clear()` 本身**不**触发该事件, 也不会把 cmb.Text 清空。
        //   抑制之后, 夹紧后的值由 RefreshGpuCountOptions 显式回写, 不走事件。
        private bool _suppressGpuCountEvent = false;

        // ★ [F08a] 磁盘探测策略的状态行（当前模式 / 迁移提示 / 降级原因）。
        private Label? _diskProbeStatusLabel;

        // ★ 渲染路线诊断已独立成页（「渲染路线」页）：本页不再重复展示，
        //   避免同一份状态在两页出现、彼此不同步。

        private bool Chinese => (Config?.Language ?? string.Empty)
            .StartsWith("zh", StringComparison.OrdinalIgnoreCase);

        // 迁移自「渲染路线」页的内联双语取词（zh/en 二选一，不经语言文件）。
        private string GetText(string zh, string en) => Chinese ? zh : en;

        public SystemHardwarPage()
        {
            this.BackColor = UIColors.MainBg;
            this.Dock = DockStyle.Fill;
            this.Padding = new Padding(0);
            _container = new BufferedPanel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(20) }; 
            this.Controls.Add(_container);

            InitializeUI();
        }

        public void ApplyTheme()
        {
            this.BackColor = UIColors.MainBg;
            _container.BackColor = UIColors.MainBg;
            if (_ipPanel != null) _ipPanel.BackColor = UIColors.CardBg;
            if (_ipCaption != null) _ipCaption.ForeColor = UIColors.TextMain;
            if (_ipListBox != null)
            {
                _ipListBox.BackColor = UIColors.InputBg;
                _ipListBox.ForeColor = UIColors.InputText;
            }
            RefreshRuntimeCapabilityState();
            RefreshDiskProbeStatus();
            RefreshIpExclusionValidation();
            RefreshIpExclusionStatus();
        }

        private void InitializeUI()
        {
            CreateSystemCard();
            CreateHardwareBasicCard();
            CreateAdvancedSensorsCard();
            CreateDiskProbeCard();
            CreateIpExclusionCard();
            CreateCalibrationCard();
        }

        // ===========================================================
        // ★ [F08a] 磁盘探测策略（#466 / #601 / #245 止血）
        // ===========================================================

        /// <summary>
        /// 磁盘探测策略卡片。
        /// <para>★ 本页**不触发**任何存储设备探测：仅计数器模式下硬件树里根本没有存储设备，
        /// 磁盘下拉框会只显示"自动"（原值会被保留成一条只读提示项，**不会被清空**）。</para>
        /// </summary>
        private void CreateDiskProbeCard()
        {
            var group = new LiteSettingsGroup(
                LanguageManager.T("Menu.DiskProbeStrategy"),
                collapsible: true,
                expanded: false,
                summary: LanguageManager.T("Menu.DiskProbeModeCountersOnly"));
            _diskProbeGroup = group;

            _cbDiskProbe = group.AddComboIndex(this, "Menu.DiskProbeMode",
                new[] {
                    LanguageManager.T("Menu.DiskProbeModeCountersOnly"),
                    LanguageManager.T("Menu.DiskProbeModeSmartAllowed")
                },
                () => (Config?.DiskProbeMode ?? DiskProbePolicy.UnconfiguredModeValue) == (int)DiskProbeMode.SmartAllowed ? 1 : 0,
                idx =>
                {
                    if (Config != null) Config.DiskProbeMode = idx == 1 ? (int)DiskProbeMode.SmartAllowed : (int)DiskProbeMode.CountersOnly;
                    UpdateCollapsibleSummaries();
                }
            );

            _diskProbeStatusLabel = new Label
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                Font = UIFonts.Regular(8F),
                ForeColor = UIColors.TextSub,
                Padding = new Padding(0, 4, 0, 4),
            };
            group.AddFullItem(_diskProbeStatusLabel);

            group.AddHint(LanguageManager.T("Menu.DiskProbeHint"));

            RegisterRefresh(() => RefreshDiskProbeStatus());

            AddGroupToPage(group);
        }

        /// <summary>刷新磁盘探测策略状态行（当前模式 + 迁移提示 + 降级原因）。</summary>
        private void RefreshDiskProbeStatus()
        {
            if (_diskProbeStatusLabel == null) return;
            _cbDiskProbe.Enabled = !HardwareGateway.IsHostMode;
            if (HardwareGateway.IsHostMode)
            {
                _diskProbeStatusLabel.Text = GetText(
                    "Host 模式暂不支持磁盘探测策略。",
                    "Disk probe policy is unavailable in Hardware Host mode.");
                _diskProbeStatusLabel.ForeColor = UIColors.TextWarn;
                return;
            }

            DiskProbePolicy? policy = HardwareGateway.DiskProbePolicy;
            string stateKey = policy == null ? "Menu.DiskProbeStateCountersOnly" : policy.State switch
            {
                DiskProbeState.SmartAllowed => "Menu.DiskProbeStateSmartAllowed",
                DiskProbeState.Transitioning => "Menu.DiskProbeStateTransitioning",
                DiskProbeState.Degraded => "Menu.DiskProbeStateDegraded",
                _ => "Menu.DiskProbeStateCountersOnly"
            };

            string text = LanguageManager.T("Menu.DiskProbeStatus") + ": " + LanguageManager.T(stateKey);
            if (!string.IsNullOrEmpty(policy?.LastError)) text += " (" + policy.LastError + ")";

            bool unconfigured = (Config?.DiskProbeMode ?? DiskProbePolicy.UnconfiguredModeValue) == DiskProbePolicy.UnconfiguredModeValue;
            if (unconfigured)
            {
                text += Environment.NewLine + LanguageManager.T("Menu.DiskProbeMigrationNotice");
            }

            bool warn = policy?.State == DiskProbeState.Degraded;
            _diskProbeStatusLabel.ForeColor = warn ? UIColors.TextWarn : UIColors.TextSub;
            _diskProbeStatusLabel.Text = text;
        }

        /// <summary>
        /// ★ [F08a] 把草稿里的磁盘探测模式提交给运行时。
        /// <para>★ UI 线程只投递请求：真正的切换（停采样 → 释放旧对象 → 重建代次 → 恢复）
        /// 在后台线程执行，避免界面卡住。</para>
        /// </summary>
        private void ApplyDiskProbeModeToRuntime()
        {
            if (Config == null || !HardwareGateway.IsRegistered || HardwareGateway.IsHostMode) return;

            DiskProbeMode target = Config.DiskProbeMode == (int)DiskProbeMode.SmartAllowed
                ? DiskProbeMode.SmartAllowed
                : DiskProbeMode.CountersOnly;

            if (HardwareGateway.DiskProbePolicy is not { } policy || target == policy.Mode) return;

            Task.Run(() => HardwareGateway.ApplyDiskProbeMode(target));
        }

        public override void Save()
        {
            base.Save();
            ApplyDiskProbeModeToRuntime();
        }

        // ===========================================================
        // ★ [#610] 按指定 IP 排除实时网速
        // ===========================================================

        private TextBox? _ipListBox;
        private Label? _ipValidationLabel;
        private Label? _ipStatusLabel;

        /// <summary>
        /// IP 排除设置卡片：开关 + 多行 IP 列表 + 逐条校验结果 + 当前后端状态 + 权限提示。
        /// <para>★ 本页**不触发**任何硬件采集、不重开硬件树、不启用额外控制器。</para>
        /// </summary>
        private void CreateIpExclusionCard()
        {
            var group = new LiteSettingsGroup(
                LanguageManager.T("Menu.IpTrafficExclusion"),
                collapsible: true,
                expanded: false,
                summary: LanguageManager.T("Menu.GroupStateDisabled"));
            _ipExclusionGroup = group;

            _ipExclusionToggle = group.AddToggle(this, "Menu.IpTrafficExclusionEnabled",
                () => Config?.IpTrafficExclusionEnabled ?? false,
                v => { if (Config != null) Config.IpTrafficExclusionEnabled = v; });
            _ipExclusionToggle.CheckedChanged += (s, e) =>
            {
                RefreshIpExclusionValidation();
                RefreshIpExclusionStatus();
                UpdateCollapsibleSummaries();
            };

            // ---- 多行 IP 列表 ----
            _ipPanel = new Panel { Dock = DockStyle.Fill, AutoSize = true, BackColor = UIColors.CardBg };
            _ipCaption = new Label
            {
                Text = LanguageManager.T("Menu.ExcludedTrafficIps"),
                AutoSize = true,
                Dock = DockStyle.Top,
                Font = UIFonts.Regular(9F),
                ForeColor = UIColors.TextMain,
                BackColor = Color.Transparent,
            };
            _ipListBox = new TextBox
            {
                Multiline = true,
                ScrollBars = ScrollBars.Vertical,
                BorderStyle = BorderStyle.FixedSingle,
                Dock = DockStyle.Fill,
                Height = UIUtils.S(86),
                Font = UIFonts.Regular(9F),
                BackColor = UIColors.InputBg,
                ForeColor = UIColors.InputText,
            };
            _ipListBox.TextChanged += (s, e) =>
            {
                if (IsWriteBackSuppressed || Config == null) { return; }
                Config.ExcludedTrafficIps = SplitIpLines(_ipListBox.Text);
                RefreshIpExclusionValidation();
                UpdateCollapsibleSummaries();
            };
            _ipPanel.Controls.Add(_ipListBox);
            _ipPanel.Controls.Add(_ipCaption);
            group.AddFullItem(_ipPanel);

            // ---- 校验结果 ----
            _ipValidationLabel = new Label
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                Font = UIFonts.Regular(8F),
                ForeColor = UIColors.TextSub,
                Padding = new Padding(0, 4, 0, 4),
            };
            group.AddFullItem(_ipValidationLabel);

            // ---- 当前状态 ----
            _ipStatusLabel = new Label
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                Font = UIFonts.Regular(8F),
                ForeColor = UIColors.TextSub,
                Padding = new Padding(0, 4, 0, 4),
            };
            group.AddFullItem(_ipStatusLabel);

            // ---- 提示：口径 + 权限 ----
            group.AddHint(LanguageManager.T("Menu.IpExclusionCaliberHint"));
            group.AddHint(LanguageManager.T("Menu.IpExclusionAdminHint"));

            RegisterRefresh(() =>
            {
                if (_ipListBox == null) { return; }
                using (BeginSuppressWriteBack())
                {
                    _ipListBox.Text = string.Join("\r\n", Config?.ExcludedTrafficIps ?? new List<string>());
                }
                RefreshIpExclusionValidation();
                RefreshIpExclusionStatus();
                UpdateCollapsibleSummaries();
            });

            AddGroupToPage(group);
        }

        /// <summary>把多行文本拆成规则行（去空行、去首尾空白）。</summary>
        internal static List<string> SplitIpLines(string text)
        {
            var result = new List<string>();
            if (string.IsNullOrEmpty(text)) { return result; }
            string normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
            foreach (string line in normalized.Split('\n'))
            {
                string trimmed = line.Trim();
                if (trimmed.Length > 0) { result.Add(trimmed); }
            }
            return result;
        }

        /// <summary>逐条标出被拒绝的规则行（不静默忽略）。</summary>
        private void RefreshIpExclusionValidation()
        {
            if (_ipValidationLabel == null) { return; }

            var lines = Config?.ExcludedTrafficIps ?? new List<string>();
            IpRuleCompilationResult result = IpExclusionRules.CompileWithResult(lines);

            if (result.Errors.Count > 0)
            {
                var sb = new StringBuilder();
                sb.AppendLine(LanguageManager.T("Menu.IpExclusionInvalid"));
                foreach (IpRuleError err in result.Errors.Take(8))
                {
                    sb.AppendLine("#" + (err.LineNumber + 1) + " " + err.Text + " — " + err.Reason);
                }
                _ipValidationLabel.Text = sb.ToString().TrimEnd();
                _ipValidationLabel.ForeColor = UIColors.TextWarn;
                return;
            }

            if (result.Rules.IsEmpty)
            {
                if (Config?.IpTrafficExclusionEnabled == true)
                {
                    _ipValidationLabel.Text = LanguageManager.T("Menu.IpExclusionNoRule");
                    _ipValidationLabel.ForeColor = UIColors.TextWarn;
                }
                else
                {
                    _ipValidationLabel.Text = LanguageManager.T("Menu.IpExclusionInactiveHint");
                    _ipValidationLabel.ForeColor = UIColors.Hint;
                }
                return;
            }

            _ipValidationLabel.Text = string.Format(LanguageManager.T("Menu.IpExclusionValid"), result.Rules.RuleCount);
            _ipValidationLabel.ForeColor = UIColors.TextSub;
        }

        /// <summary>显示后端当前状态（准备中/运行/降级/失败 + 权限提示）。</summary>
        private void RefreshIpExclusionStatus()
        {
            if (_ipStatusLabel == null) { return; }
            _ipExclusionToggle.Enabled = !HardwareGateway.IsHostMode;
            if (_ipListBox != null) _ipListBox.Enabled = !HardwareGateway.IsHostMode;
            if (HardwareGateway.IsHostMode)
            {
                _ipStatusLabel.Text = GetText(
                    "Host 模式暂不支持 IP 流量排除。",
                    "IP traffic exclusion is unavailable in Hardware Host mode.");
                _ipStatusLabel.ForeColor = UIColors.TextWarn;
                return;
            }

            NetworkTrafficExclusionStatus? status = HardwareGateway.TrafficExclusionStatus;
            if (status == null)
            {
                _ipStatusLabel.Text = LanguageManager.T("Menu.IpExclusionStatus") + ": " +
                                      LanguageManager.T("Menu.IpExclusionStateDisabled");
                _ipStatusLabel.ForeColor = UIColors.TextSub;
                return;
            }

            string stateKey = status.State switch
            {
                NetworkTrafficExclusionState.Disabled => "Menu.IpExclusionStateDisabled",
                NetworkTrafficExclusionState.Idle => "Menu.IpExclusionStateIdle",
                NetworkTrafficExclusionState.Preparing => "Menu.IpExclusionStatePreparing",
                NetworkTrafficExclusionState.Running => "Menu.IpExclusionStateRunning",
                NetworkTrafficExclusionState.Degraded => "Menu.IpExclusionStateDegraded",
                _ => "Menu.IpExclusionStateFailed",
            };

            string text = LanguageManager.T("Menu.IpExclusionStatus") + ": " + LanguageManager.T(stateKey);
            if (!string.IsNullOrEmpty(status.Detail)) { text += " (" + status.Detail + ")"; }
            _ipStatusLabel.Text = text;
            bool isWarn = status.State is NetworkTrafficExclusionState.Degraded or NetworkTrafficExclusionState.Failed;
            _ipStatusLabel.ForeColor = isWarn ? UIColors.TextWarn : UIColors.TextSub;
        }

        public override void OnShow()
        {
            base.OnShow();
            if (Config == null) return;

            if (!_initialExpandApplied)
            {
                _initialExpandApplied = true;
                _advancedSensorsGroup.SetExpanded(HasCustomSensorSelection(Config));
                _diskProbeGroup.SetExpanded(
                    Config.DiskProbeMode == (int)DiskProbeMode.SmartAllowed ||
                    HardwareGateway.DiskProbePolicy?.State == DiskProbeState.Degraded ||
                    HardwareGateway.IsHostMode);
                _ipExclusionGroup.SetExpanded(
                    Config.IpTrafficExclusionEnabled ||
                    (Config.ExcludedTrafficIps?.Any(s => !string.IsNullOrWhiteSpace(s)) ?? false));
                _calibrationGroup.SetExpanded(false);
            }

            UpdateCollapsibleSummaries();
            PopulateAsyncData();
        }

        private static bool HasCustomSensorSelection(Settings cfg)
        {
            return cfg.MonitoredGpuCount > 1
                || !string.IsNullOrWhiteSpace(cfg.PreferredDisk)
                || !string.IsNullOrWhiteSpace(cfg.PreferredNetwork)
                || !string.IsNullOrWhiteSpace(cfg.PreferredGpu)
                || !string.IsNullOrWhiteSpace(cfg.PreferredMoboTemp)
                || !string.IsNullOrWhiteSpace(cfg.PreferredCpuFan)
                || !string.IsNullOrWhiteSpace(cfg.PreferredCpuPump)
                || !string.IsNullOrWhiteSpace(cfg.PreferredCaseFan)
                || !string.IsNullOrWhiteSpace(cfg.PreferredCpuVoltageSensor);
        }

        private void UpdateCollapsibleSummaries()
        {
            if (Config == null) return;

            _advancedSensorsGroup.SetHeaderSummary(
                HasCustomSensorSelection(Config)
                    ? LanguageManager.T("Menu.GroupStateCustom")
                    : LanguageManager.T("Menu.GroupStateAuto"));

            _diskProbeGroup.SetHeaderSummary(
                Config.DiskProbeMode == (int)DiskProbeMode.SmartAllowed
                    ? LanguageManager.T("Menu.DiskProbeModeSmartAllowed")
                    : LanguageManager.T("Menu.DiskProbeModeCountersOnly"));

            int ruleCount = Config.ExcludedTrafficIps?.Count(s => !string.IsNullOrWhiteSpace(s)) ?? 0;
            string ipSummary = Config.IpTrafficExclusionEnabled
                ? (ruleCount > 0 ? $"{LanguageManager.T("Menu.GroupStateEnabled")} · {ruleCount}" : LanguageManager.T("Menu.GroupStateEnabled"))
                : LanguageManager.T("Menu.GroupStateDisabled");
            _ipExclusionGroup.SetHeaderSummary(ipSummary);
        }

        private bool _hardwareOptionsLoaded;
        private bool _hardwareOptionsLoading;

        // 将 PopulateAsyncData 改为“批量处理”模式
        private async void PopulateAsyncData()
        {
            if (_hardwareOptionsLoaded || _hardwareOptionsLoading) return;
            _hardwareOptionsLoading = true;
            bool layoutSuspended = false;
            try 
            {
                string strAuto = LanguageManager.T("Menu.Auto");

                // The gateway selects process-local discovery or the Host catalog. The settings
                // page never talks to HardwareMonitor directly.
                HardwareSelectionOptions options = await HardwareGateway.GetSelectionOptionsAsync();

                // ★ 页面可能在 await 期间被释放（设置窗体关闭 ⇒ DisposeCachedPages 释放全部页面）。
                //   此时继续操作控件没有意义；而且 async void 的未捕获异常会经
                //   SynchronizationContext 重新抛出 ⇒ 直接崩进程。
                if (IsDisposed) return;

                // ★ 实际检测到的显卡数量 (用于「监控显卡数量」下拉的上限) ★
                //   用局部变量承接: 直接写 `taskGpus.Result?.Count` 会把 Result 的可空状态
                //   污染到下面的 FillGpuSync(_cbGpu, taskGpus.Result, ...) 调用上 (CS8604)。
                var detectedGpus = options.Gpus;
                _detectedGpuCount = detectedGpus.Count;

                // ★ 真实卡数拿到了, 收窄「监控显卡数量」下拉的选项 ★
                // (构造时只能给满 1..8, 因为此刻硬件还没枚举完)
                RefreshGpuCountOptions();

                // 2. ★★★ 锁定全局布局 (防止每填一个框就重绘一次) ★★★
                this.SuspendLayout();
                layoutSuspended = true;
                
            
                // 定义一个同步填充的 Action，避免重复代码
                void FillSync(LiteComboBox combo, List<string> data, string currentVal)
                {
                    if (combo == null || combo.Inner.Items.Count > 2) return;

                    var fullList = new List<string>(data);

                    // ★ W3-3：重填期间必须**抑制选中事件**。
                    //   原值不在候选里（U 盘没插、网卡改名等）时，旧代码会落到"自动"，
                    //   事件随即把空串写回配置 ⇒ 用户的设备偏好就此丢失。
                    using (BeginSuppressWriteBack())
                    {
                        combo.Inner.BeginUpdate(); // 锁定 ComboBox 自身
                        combo.Inner.Items.Clear();
                        combo.AddItem(strAuto, "");
                        foreach (var item in fullList) combo.AddItem(item, item);

                        // 原值不可用时**保留原值**，并加一条只读提示项：
                        // 提示项的取值仍然是原值 ⇒ 即便用户又点回它，写回的也是原值。
                        if (!string.IsNullOrEmpty(currentVal) && !fullList.Contains(currentVal))
                            combo.AddItem(string.Format(LanguageManager.T("Menu.PreferenceUnavailable"), currentVal), currentVal);

                        combo.Inner.EndUpdate(); // 解锁 ComboBox

                        if (!string.IsNullOrEmpty(currentVal)) combo.SelectValue(currentVal);
                        else combo.SelectedIndex = 0;
                    }
                }

                /// <summary>
                /// ★ [F07] 磁盘下拉：**Label + Value** 成对。
                ///   标签是"型号 (+ #序号)"，值是**稳定设备身份** ⇒ 同型号多盘可以分别选择；
                ///   原值不可用时保留原值 + 只读提示项（绝不落到"自动"把配置冲成空串）。
                /// </summary>
                void FillDiskSync(LiteComboBox combo, List<DeviceOption> data, string currentVal)
                {
                    if (combo == null || combo.Inner.Items.Count > 2) return;

                    using (BeginSuppressWriteBack())
                    {
                        combo.Inner.BeginUpdate();
                        combo.Inner.Items.Clear();
                        combo.AddItem(strAuto, "");

                        foreach (var item in data)
                        {
                            if (item == null) continue;
                            combo.AddItem(item.Label, item.Value);
                        }

                        // 原值可能是旧显示名（旧配置）⇒ 唯一命中时按名字回填新值。
                        var selected = data.FirstOrDefault(x =>
                            !string.IsNullOrEmpty(x.Value) &&
                            string.Equals(x.Value, currentVal, StringComparison.OrdinalIgnoreCase));

                        if (selected == null && !string.IsNullOrWhiteSpace(currentVal))
                        {
                            var byName = data.Where(x =>
                                string.Equals(x.Name, currentVal, StringComparison.OrdinalIgnoreCase)).ToList();
                            // ★ 同名多盘 ⇒ 不猜（保留原值 + 提示，等用户明确选择）。
                            selected = byName.Count == 1 ? byName[0] : null;
                        }

                        if (selected == null && !string.IsNullOrWhiteSpace(currentVal))
                        {
                            combo.AddItem(string.Format(LanguageManager.T("Menu.PreferenceUnavailable"), currentVal), currentVal);
                        }

                        combo.Inner.EndUpdate();

                        if (selected != null) combo.SelectValue(selected.Value);
                        else if (!string.IsNullOrEmpty(currentVal)) combo.SelectValue(currentVal);
                        else combo.SelectedIndex = 0;
                    }
                }

                void FillGpuSync(LiteComboBox combo, List<HardwareScanner.GpuOption> data, string currentVal)
                {
                    if (combo == null || combo.Inner.Items.Count > 2) return;

                    HardwareScanner.GpuOption? ResolveCurrent()
                    {
                        if (string.IsNullOrWhiteSpace(currentVal)) return null;

                        var byValue = data.FirstOrDefault(x =>
                            string.Equals(x.Value, currentVal, StringComparison.OrdinalIgnoreCase));
                        if (byValue != null) return byValue;

                        var byName = data.Where(x =>
                            string.Equals(x.Name, currentVal, StringComparison.OrdinalIgnoreCase)).ToList();
                        return byName.Count == 1 ? byName[0] : null;
                    }

                    // ★ W3-3：重填期间抑制选中事件（否则"落到自动"会写空串）。
                    using (BeginSuppressWriteBack())
                    {
                        combo.Inner.BeginUpdate();
                        combo.Inner.Items.Clear();
                        combo.AddItem(strAuto, "");
                        foreach (var item in data) combo.AddItem(item.Label, item.Value);

                        var selected = ResolveCurrent();

                        // 显卡原值不可用时同样保留原值 + 只读提示项，
                        // 绝不落到"自动"把配置写成空串。
                        if (selected == null && !string.IsNullOrWhiteSpace(currentVal))
                            combo.AddItem(string.Format(LanguageManager.T("Menu.PreferenceUnavailable"), currentVal), currentVal);

                        combo.Inner.EndUpdate();
                        combo.SelectValue(selected?.Value ?? currentVal ?? "");
                    }
                }

                // ★ [#166] CPU 电压来源下拉
                //   ★ 只列**已发布**的候选；明确不是核心电压的轨（SoC / GT / DIMM / 输入供电…）不列。
                //   ★ 手动指定后来源消失（换机器 / 热重载后标识变了）→ 保留原值 + 只读提示项，
                //     绝不悄悄落到"自动"（那等于换了另一种含义的电压）。
                void FillCpuVoltageSync(LiteComboBox combo, List<CpuVoltageCandidate> data, string currentVal)
                {
                    if (combo == null || combo.Inner.Items.Count > 2) return;

                    using (BeginSuppressWriteBack())
                    {
                        combo.Inner.BeginUpdate();
                        combo.Inner.Items.Clear();
                        combo.AddItem(strAuto, "");

                        foreach (var c in data)
                        {
                            if (c == null) continue;
                            CpuVoltageSourceKind kind = CpuVoltageResolver.Classify(c.HardwareLevel, c.SensorName, out _);
                            if (kind == CpuVoltageSourceKind.Excluded) continue;

                            string label = string.Format("{0} [{1}] - {2}",
                                c.SensorName, c.HardwareName, MetricUtils.GetCpuVoltageSourceKindLabel(kind));
                            combo.AddItem(label, c.SensorIdentifier);
                        }

                        bool currentExists = data.Any(x => x != null &&
                            string.Equals(x.SensorIdentifier, currentVal, StringComparison.OrdinalIgnoreCase));
                        if (!string.IsNullOrEmpty(currentVal) && !currentExists)
                        {
                            combo.AddItem(string.Format(LanguageManager.T("Menu.PreferenceUnavailable"), currentVal), currentVal);
                        }

                        combo.Inner.EndUpdate();

                        if (!string.IsNullOrEmpty(currentVal)) combo.SelectValue(currentVal);
                        else combo.SelectedIndex = 0;
                    }
                }

                // 3. 瞬间填入所有数据 (因为布局被挂起，用户看不见中间过程)
                FillDiskSync(_cbDisk, options.Disks.ToList(), Config.PreferredDisk);
                FillSync(_cbNet, options.Networks.ToList(), Config.PreferredNetwork);
                FillGpuSync(_cbGpu, options.Gpus.ToList(), Config.PreferredGpu);
                FillSync(_cbMobo, options.MoboTemperatures.ToList(), Config.PreferredMoboTemp);
                
                // Fan 的数据是复用的
                FillSync(_cbFanCpu, options.Fans.ToList(), Config.PreferredCpuFan);
                FillSync(_cbFanPump, options.Fans.ToList(), Config.PreferredCpuPump);
                FillSync(_cbFanCase, options.Fans.ToList(), Config.PreferredCaseFan);

// CPU 电压来源
                FillCpuVoltageSync(_cbCpuVoltage, options.CpuVoltageCandidates.ToList(), Config.PreferredCpuVoltageSensor);

                if (options.IsHostLimited)
                {
                    _cbDisk.Enabled = options.Disks.Count > 0;
                    _cbNet.Enabled = options.Networks.Count > 0;
                    _cbGpu.Enabled = options.Gpus.Count > 0;
                    _cbGpuCount.Enabled = options.Gpus.Count > 0;
                    _cbMobo.Enabled = options.MoboTemperatures.Count > 0;
                    _cbFanCpu.Enabled = options.Fans.Count > 0;
                    _cbFanPump.Enabled = options.Fans.Count > 0;
                    _cbFanCase.Enabled = options.Fans.Count > 0;
                    _cbCpuVoltage.Enabled = options.CpuVoltageCandidates.Count > 0;

                    if (_runtimeCapabilityLabel != null)
                    {
                        _runtimeCapabilityLabel.Visible = true;
                        _runtimeCapabilityLabel.Text = GetText(
                            "Host 模式只使用 Host 发布的硬件目录；没有可用候选的来源已禁用，未支持的指标不会由本地补数。",
                            "Host mode uses only the Host catalog. Sources without candidates are disabled, and unsupported metrics are not filled locally.");
                        _runtimeCapabilityLabel.ForeColor = UIColors.TextWarn;
                    }
                    string limited = GetText(
                        "Host 模式当前只提供 CPU/GPU 目录；其余来源保持原值但不可用。",
                        "Host mode currently exposes only CPU/GPU entries; other sources keep their saved values but are unavailable.");
                    if (_diskProbeStatusLabel != null)
                    {
                        _diskProbeStatusLabel.Text = limited;
                        _diskProbeStatusLabel.ForeColor = UIColors.TextWarn;
                    }
                    if (_ipStatusLabel != null)
                    {
                        _ipStatusLabel.Text = limited;
                        _ipStatusLabel.ForeColor = UIColors.TextWarn;
                    }
                }

                _hardwareOptionsLoaded = true;
            }
            catch (Exception ex)
            {
                // 记录日志，或者只是简单地忽略（硬件读取失败不应该影响用户进入设置）
                Debug.WriteLine("硬件列表加载失败: " + ex.Message);
            }
            finally
            {
                _hardwareOptionsLoading = false;
                if (layoutSuspended && !IsDisposed) this.ResumeLayout(true);
            }
        }

        /// <summary>
        /// 按实际检测到的显卡数收窄「监控显卡数量」下拉的选项。
        /// CreateSourceCard() 是在构造函数里跑的 (InitializeUI), 那一刻硬件还没枚举完,
        /// _detectedGpuCount 恒为 0 —— 所以必须等 PopulateAsyncData() 之后再调一次。
        /// </summary>
        private void RefreshGpuCountOptions()
        {
            if (_cbGpuCount == null) return;

            // ★ 还没探测到显卡 (或探测失败) 时不要收窄选项, 更不要动用户的配置 ★
            if (_detectedGpuCount <= 0) return;

            int maxSelectable = Math.Max(1, Math.Min(GpuKey.MaxGpuCount, _detectedGpuCount));
            int cur = Math.Max(1, Math.Min(maxSelectable, Config?.MonitoredGpuCount ?? 1));

            try
            {
                // ★ 抑制事件回调: 下面改 **SelectedIndex** 会触发 SelectedIndexChanged,
                //   把中间态写进 draft。夹紧后的值由下面**显式**回写, 不走事件。 ★
                //   (实测: Items.Clear() 本身不触发该事件, 真正会触发的是 SelectedIndex 赋值)
                _suppressGpuCountEvent = true;

                _cbGpuCount.Items.Clear();
                for (int i = 1; i <= maxSelectable; i++) _cbGpuCount.Items.Add(i.ToString());
                _cbGpuCount.SelectedIndex = cur - 1;
            }
            finally
            {
                _suppressGpuCountEvent = false;
            }

            // ★★★ [关键] 把夹紧后的值显式写回 draft ★★★
            //   不写回会有个隐蔽的坑: 设置页**再次打开**时, SettingsPageBase.OnShow()
            //   会重跑 AddCombo 注册的刷新回调, 而它的逻辑是
            //     "当前值不在 Items 里 -> SelectedIndex = 0" ——
            //   于是超出实际卡数的值 (比如 3) 会被**静默改成 1**, 而不是我们期望的 2。
            //   先写回夹紧值, 下次打开时当前值就在 Items 里, 不会被改成 1。
            if (Config != null && Config.MonitoredGpuCount != cur)
            {
                Config.MonitoredGpuCount = cur;
            }
        }

        private void RefreshRuntimeCapabilityState()
        {
            bool hostMode = HardwareGateway.IsHostMode;
            if (_cbDiskProbe is not null) _cbDiskProbe.Enabled = !hostMode;
            if (_ipExclusionToggle is not null) _ipExclusionToggle.Enabled = !hostMode;
            if (_ipListBox is not null) _ipListBox.Enabled = !hostMode;
            if (_runtimeCapabilityLabel == null) return;

            _runtimeCapabilityLabel.Visible = hostMode;
            if (hostMode)
            {
                _runtimeCapabilityLabel.Text = GetText(
                    "Host 模式不执行主进程驱动检查；磁盘探测和 IP 流量排除仅保留原配置，不能在本次运行中启用。",
                    "Host mode does not run the main-process driver check. Disk probing and IP traffic exclusion keep their saved values but cannot be enabled in this run.");
                _runtimeCapabilityLabel.ForeColor = UIColors.TextWarn;
            }
            else
            {
                _runtimeCapabilityLabel.Text = string.Empty;
            }
        }

        private void CreateHardwareBasicCard()
        {
            var group = new LiteSettingsGroup(LanguageManager.T("Menu.HardwareSettings"));

            group.AddToggle(this, "Menu.UseWinPerCounters", () => Config?.UseWinPerCounters ?? false, v => { if (Config != null) Config.UseWinPerCounters = v; });

            group.AddToggle(this, LanguageManager.T("Menu.IgnoreSMBTraffic"),
                () => Config?.IgnoreSmbTraffic ?? false,
                v => { if (Config != null) Config.IgnoreSmbTraffic = v; }
            );

            _runtimeCapabilityLabel = new Label
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                Font = UIFonts.Regular(8F),
                ForeColor = UIColors.TextSub,
                Padding = new Padding(0, 4, 0, 4),
                Visible = HardwareGateway.IsHostMode
            };
            group.AddFullItem(_runtimeCapabilityLabel);
            RegisterRefresh(RefreshRuntimeCapabilityState);

            AddGroupToPage(group);
        }

        private void CreateAdvancedSensorsCard()
        {
            var group = new LiteSettingsGroup(
                LanguageManager.T("Menu.AdvancedSensorsCardTitle"),
                collapsible: true,
                expanded: false,
                summary: LanguageManager.T("Menu.GroupStateAuto"));
            _advancedSensorsGroup = group;
            string strAuto = LanguageManager.T("Menu.Auto");

            _cbDisk = (LiteComboBox)group.AddComboPair(this, LanguageManager.T("Menu.DiskSource"),
                new[] { new { Label = strAuto, Value = "" } },
                () => Config?.PreferredDisk ?? "",
                v => { if (Config != null) Config.PreferredDisk = v ?? ""; });

            _cbNet = (LiteComboBox)group.AddComboPair(this, LanguageManager.T("Menu.NetworkSource"),
                new[] { new { Label = strAuto, Value = "" } },
                () => Config?.PreferredNetwork ?? "",
                v => { if (Config != null) Config.PreferredNetwork = v ?? ""; });

            _cbGpu = (LiteComboBox)group.AddComboPair(this, LanguageManager.T("Menu.GpuSource"),
                new[] { new { Label = strAuto, Value = "" } },
                () => Config?.PreferredGpu ?? "",
                v => { if (Config != null) Config.PreferredGpu = v ?? ""; });

            var gpuCountOptions = Enumerable.Range(1, GpuKey.MaxGpuCount).Select(c => c.ToString()).ToList();
            _cbGpuCount = (LiteComboBox)group.AddCombo(this, "Menu.GpuMonitorCount", gpuCountOptions,
                () => (Config?.MonitoredGpuCount ?? 1).ToString(),
                v => {
                    if (Config == null) return;
                    if (_suppressGpuCountEvent) return;
                    Config.MonitoredGpuCount = Math.Max(1, MetricUtils.ParseInt(v));
                    LiteMonitor.src.Core.Alerts.AlertRuleMigration.SyncGpuRules(
                        Config, Config.MonitoredGpuCount);
                }
            );
            group.AddHint(LanguageManager.T("Menu.GpuMonitorCountTip"));

            _cbMobo = (LiteComboBox)group.AddComboPair(this, LanguageManager.T("Items.MOBO.Temp"),
                new[] { new { Label = strAuto, Value = "" } },
                () => Config?.PreferredMoboTemp ?? "",
                v => { if (Config != null) Config.PreferredMoboTemp = v ?? ""; });

            _cbFanCpu = (LiteComboBox)group.AddComboPair(this, LanguageManager.T("Items.CPU.Fan"),
                new[] { new { Label = strAuto, Value = "" } },
                () => Config?.PreferredCpuFan ?? "",
                v => { if (Config != null) Config.PreferredCpuFan = v ?? ""; });

            _cbFanPump = (LiteComboBox)group.AddComboPair(this, LanguageManager.T("Items.CPU.Pump"),
                new[] { new { Label = strAuto, Value = "" } },
                () => Config?.PreferredCpuPump ?? "",
                v => { if (Config != null) Config.PreferredCpuPump = v ?? ""; });

            _cbFanCase = (LiteComboBox)group.AddComboPair(this, LanguageManager.T("Items.CASE.Fan"),
                new[] { new { Label = strAuto, Value = "" } },
                () => Config?.PreferredCaseFan ?? "",
                v => { if (Config != null) Config.PreferredCaseFan = v ?? ""; });

            _cbCpuVoltage = (LiteComboBox)group.AddComboPair(this, LanguageManager.T("Menu.CpuVoltageSource"),
                new[] { new { Label = strAuto, Value = "" } },
                () => Config?.PreferredCpuVoltageSensor ?? "",
                v => { if (Config != null) Config.PreferredCpuVoltageSensor = v ?? ""; });
            group.AddHint(LanguageManager.T("Menu.CpuVoltageSourceTip"));

            AddGroupToPage(group);
        }

        private void CreateCalibrationCard()
        {
            var group = new LiteSettingsGroup(
                LanguageManager.T("Menu.Calibration"),
                collapsible: true,
                expanded: false,
                summary: LanguageManager.T("Menu.GroupStateCollapsed"));
            _calibrationGroup = group;
            string suffix = " (" + LanguageManager.T("Menu.MaxLimits") + ")";

            void AddCalib(string key, string unit, Func<float> get, Action<float> set)
            {
                // 占位 key（语言表不命中，T() 原样透传）：真实标题随后内联覆盖为 T(key)+suffix
                var input = group.AddDouble(this, "TITLE_SET_INLINE", unit,
                    () => (int)(get?.Invoke() ?? 0),        
                    v => set?.Invoke((float)(int)v)
                );
                var parent = input.Parent;
                if (parent is not null && parent.Controls.Count > 0 && parent.Controls[0] is Label lbl)
                {
                    lbl.Text = LanguageManager.T(key) + suffix;
                }
            }
            
            group.AddHint(LanguageManager.T("Menu.CalibrationTip"));
            AddCalib("Items.CPU.Power", "W",   () => Config?.RecordedMaxCpuPower ?? 100, v => { if(Config!=null) Config.RecordedMaxCpuPower = v; });
            AddCalib("Items.CPU.Clock", "MHz", () => Config?.RecordedMaxCpuClock ?? 5000, v => { if(Config!=null) Config.RecordedMaxCpuClock = v; });
            AddCalib("Items.GPU.Power", "W",   () => Config?.RecordedMaxGpuPower ?? 300, v => { if(Config!=null) Config.RecordedMaxGpuPower = v; });
            AddCalib("Items.SYS.Power", "W",   () => Config?.RecordedMaxSysPower ?? 800, v => { if(Config!=null) Config.RecordedMaxSysPower = v; });
            AddCalib("Items.GPU.Clock", "MHz", () => Config?.RecordedMaxGpuClock ?? 2000, v => { if(Config!=null) Config.RecordedMaxGpuClock = v; });
            AddCalib("Items.CPU.Fan",   "RPM", () => Config?.RecordedMaxCpuFan ?? 2000, v => { if(Config!=null) Config.RecordedMaxCpuFan = v; });
            AddCalib("Items.CPU.Pump",  "RPM", () => Config?.RecordedMaxCpuPump ?? 2000, v => { if(Config!=null) Config.RecordedMaxCpuPump = v; });
            AddCalib("Items.GPU.Fan",   "RPM", () => Config?.RecordedMaxGpuFan ?? 2000, v => { if(Config!=null) Config.RecordedMaxGpuFan = v; });
            AddCalib("Items.CASE.Fan",  "RPM", () => Config?.RecordedMaxChassisFan ?? 2000, v => { if(Config!=null) Config.RecordedMaxChassisFan = v; });

            AddGroupToPage(group);
        }

        private void CreateSystemCard()
        {
            var group = new LiteSettingsGroup(LanguageManager.T("Menu.SystemSettings"));
            
            var langs = new List<string>();
            string langDir = Path.Combine(AppContext.BaseDirectory, "resources/lang");
            if (Directory.Exists(langDir))
                langs.AddRange(Directory.EnumerateFiles(langDir, "*.json").Select(f => Path.GetFileNameWithoutExtension(f).ToUpper()));
            
            group.AddCombo(this, "Menu.Language", langs,
                () => string.IsNullOrEmpty(Config?.Language) ? LanguageManager.CurrentLang.ToUpper() : Config.Language.ToUpper(),
                v => { if(Config!=null) Config.Language = v.ToLower(); }
            );

            group.AddToggle(this, "Menu.AutoStart", () => Config?.AutoStart ?? false, v => { if(Config!=null) Config.AutoStart = v; });
            group.AddToggle(this, "Menu.AutoCheckUpdate", () => Config?.AutoCheckUpdate ?? true, v => { if(Config!=null) Config.AutoCheckUpdate = v; });

            var chkTray = group.AddToggle(this, "Menu.HideTrayIcon", 
                () => Config?.HideTrayIcon ?? false, 
                v => { if(Config!=null) Config.HideTrayIcon = v; });
            chkTray.CheckedChanged += (s, e) => { if(Config!=null) EnsureSafeVisibility(null, chkTray, null); };

            string[] memOptions = { LanguageManager.T("Menu.Percent"), LanguageManager.T("Menu.UsedSize") };
            group.AddComboIndex(this, "Menu.MemoryDisplayMode", memOptions,
                () => Config?.MemoryDisplayMode ?? 0,
                idx => { if (Config != null) Config.MemoryDisplayMode = idx; }
            );

            int[] rates = { 100, 200, 300, 500, 600, 700, 800, 1000, 1500, 2000, 3000 };
            static string FormatRefreshLabel(int ms) => ms switch
            {
                500 => $"500 ms ({LanguageManager.T("Menu.RefreshSmooth")})",
                1000 => $"1000 ms ({LanguageManager.T("Menu.RefreshRecommended")})",
                _ => $"{ms} ms"
            };
            var cbRefresh = group.AddComboPair(this, LanguageManager.T("Menu.Refresh"),
                rates.Select(r => (object)new { Label = FormatRefreshLabel(r), Value = r.ToString() }),
                () => (Config?.RefreshMs ?? 1000).ToString(),
                v =>
                {
                    if (Config == null) return;
                    int parsed = MetricUtils.ParseInt(v);
                    if (parsed > 0) Config.RefreshMs = parsed;
                }
            );
            cbRefresh.Width = UIUtils.S(155);
            group.AddHint(LanguageManager.T("Menu.RefreshTip"));

            AddGroupToPage(group);
        }

        // ===========================================================
        // 渲染路线诊断卡（自「渲染路线」页迁入；只读陈述事实，原因码真实）
        // ===========================================================

        /// <summary>
        /// 路线诊断卡：已独立成「渲染路线」页（<see cref="RenderingRoutePage"/>），
        /// 本页不再重复展示同一份状态。
        /// </summary>
        private void AddGroupToPage(LiteSettingsGroup group)
        {
            var wrapper = new Panel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Padding = new Padding(0, 0, 0, 20)
            };
            wrapper.Controls.Add(group);
            _container.Controls.Add(wrapper);
            _container.Controls.SetChildIndex(wrapper, 0);
        }
    }
}
