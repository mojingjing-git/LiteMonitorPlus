using System;
using System.Drawing;
using System.Net;
using System.Windows.Forms;
using System.Linq;
using LiteMonitor.src.Core;
using LiteMonitor.src.Core.Actions;
using LiteMonitor.src.Core.Scenarios;
using LiteMonitor.src.UI.Controls;
using LiteMonitor.src.WebServer;
using System.Diagnostics;
using LiteMonitor.src.SystemServices;
using LiteMonitor.Rendering.Configuration;
using LiteMonitor.UI.Controls;

namespace LiteMonitor.src.UI.SettingsPage
{
    public class MainPanelPage : SettingsPageBase
    {
        private Panel _container;
        private bool _isLoaded = false;
        private readonly System.Windows.Forms.Timer _effectStatusTimer = new() { Interval = 1000 };
        private FullWidthDetailRow? _effectStatusRow;
        private LiteSettingsGroup? _gpuRouteGroup;
        private LiteCheck? _liveBackgroundToggle;
        private LiteComboBox? _displayModeCombo;
        private LiteComboBox? _panelLayoutModeCombo;
        private LiteSliderInput? _panelWidthSlider;
        private int? _autoWidenedFromWidth;
        private bool _autoSwitchedFromHorizontal;

        internal LiteComboBox? DisplayModeComboForTesting => _displayModeCombo;
        internal LiteComboBox? PanelLayoutModeComboForTesting => _panelLayoutModeCombo;
        internal LiteSliderInput? PanelWidthSliderForTesting => _panelWidthSlider;

        // ★ GPU 材质渲染卡已迁回本页（渲染路线交互优化）：主题选择即渲染意图，
        //   卡片紧随「外观」卡；路线诊断卡在「系统与硬件」页（聚合见 RenderingRouteStatusView）。

        /// <summary>GPU 开关被显式打开后请求一次启动重试（Apply 时由 SettingsForm 消费）。</summary>
        public bool GpuStartupRetryRequested { get; private set; }

        public Action<string>? NavigateRequested { get; set; }
        public Action? OpenThemeStudioRequested { get; set; }

        public void AcknowledgeGpuStartupRetryRequest() => GpuStartupRetryRequested = false;

        /// <summary>启动守卫重试按钮（仅守卫保守时创建）。</summary>
        private LiteButton? _gpuRetryButton;

        private bool Chinese => (Config?.Language ?? LanguageManager.CurrentLang ?? string.Empty)
            .StartsWith("zh", StringComparison.OrdinalIgnoreCase);

        private string GetText(string zh, string en) => Chinese ? zh : en;

        public MainPanelPage()
        {
            this.BackColor = UIColors.MainBg;
            this.Dock = DockStyle.Fill;
            this.Padding = new Padding(0);
            _container = new BufferedPanel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(20) };
            this.Controls.Add(_container);
            _effectStatusTimer.Tick += (_, _) => RefreshEffectStatus();
        }

        public override void OnShow()
        {
            base.OnShow();
            if (Config == null) return;
            if (_isLoaded)
            {
                RefreshEffectStatus();
                if (Parent is not null) _effectStatusTimer.Start();
                return;
            }

            _container.SuspendLayout();
            ClearAndDispose(_container.Controls);

            CreateAppearanceCard();
            CreateBehaviorCard();
            CreateGpuRouteCard();
            CreateHorizontalModeGroup();
            CreateWebCard();
            CreateWebReverseProxyCard();

            _container.ResumeLayout(true);
            _isLoaded = true;
            RefreshEffectStatus();
            if (Parent is not null) _effectStatusTimer.Start();
        }

        public override void OnHide()
        {
            _effectStatusTimer.Stop();
            base.OnHide();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _effectStatusTimer.Dispose();
            base.Dispose(disposing);
        }

        private void RefreshEffectStatus()
        {
            if (_effectStatusRow is null) return;
            string summary = RenderingRouteStatusView.ComposeStatusSummary(Config, UI, MainForm, Chinese);
            if (_effectStatusRow.DetailText == summary) return;
            _effectStatusRow.DetailText = summary;
            _gpuRouteGroup?.SetHeaderSummary(summary);
        }

        private void OpenEffectSettings()
        {
            _gpuRouteGroup?.SetExpanded(true);
            Control? target = UI?.IsGpuPresentationActive == true
                ? (Control?)_liveBackgroundToggle
                : (_gpuRetryButton ?? (Control?)_liveBackgroundToggle);
            if (target is null) return;
            _container.ScrollControlIntoView(target);
            target.Focus();
        }

        private void CreateBehaviorCard()
        {
            var group = new LiteSettingsGroup(LanguageManager.T("Menu.MainFormSettings"));

            // 1. Hide Main Form (with logic)
            var chkHide = group.AddToggle(this, "Menu.HideMainForm", 
                () => Config.HideMainForm, 
                v => Config.HideMainForm = v);
            
            chkHide.CheckedChanged += (s, e) => EnsureSafeVisibility(chkHide, null, null);

            // 2. Toggles
            group.AddToggle(this, "Menu.TopMost", () => Config.TopMost, v => Config.TopMost = v);
            group.AddToggle(this, "Menu.ClampToScreen", () => Config.ClampToScreen, v => Config.ClampToScreen = v);
            group.AddToggle(this, "Menu.AutoHide", () => Config.AutoHide, v => Config.AutoHide = v);
            group.AddToggle(this, "Menu.ClickThrough", () => Config.ClickThrough, v => Config.ClickThrough = v);

            // 3. Double Click Action
            string[] actions = { 
                LanguageManager.T("Menu.ActionSwitchLayout"),
                LanguageManager.T("Menu.ActionTaskMgr"),
                LanguageManager.T("Menu.ActionSettings"),
                LanguageManager.T("Menu.ActionTrafficHistory"),
                LanguageManager.T("Menu.CleanMemory"),
                LanguageManager.T("Menu.OpenWeb")
            };
            group.AddComboIndex(this, "Menu.DoubleClickAction", actions,
                () => Config.MainFormDoubleClickAction,
                idx => Config.MainFormDoubleClickAction = idx
            );

            AddGroupToPage(group);
        }

        /// <summary>主题条目的可用性后缀：本机不可用时直接标注（预探测事实源）。</summary>
        private static string ThemeRouteSuffix()
        {
            return Rendering.Gpu.Device.GpuCapabilityProbe.Probe().Availability
                != Rendering.Gpu.Device.GpuAvailability.Unavailable
                ? string.Empty
                : LanguageManager.T("Menu.RouteSuffixGpuUnavailable");
        }

        private void CreateAppearanceCard()
        {
            var group = new LiteSettingsGroup(LanguageManager.T("Menu.Appearance"));

            var btnMarket = new LiteHeaderBtn(LanguageManager.T("Menu.ThemeMarket"));
            btnMarket.Click += (_, _) => NavigateRequested?.Invoke("ThemeMarket");
            group.AddHeaderAction(btnMarket);

            var btnStudio = new LiteHeaderBtn(LanguageManager.T("Menu.ThemeStudio"));
            btnStudio.Click += (_, _) => OpenThemeStudioRequested?.Invoke();
            group.AddHeaderAction(btnStudio);

            // 1. Theme —— 下拉项带渲染路线后缀，Value 仍是纯主题名（循环外计算一次 GPU 可用性后缀）
            string routeSuffix = ThemeRouteSuffix();
            group.AddComboPair(this, LanguageManager.T("Menu.Theme"),
                ThemeManager.GetAvailableThemes().Select(n => (object)new
                {
                    Label = n + routeSuffix,
                    Value = n
                }),
                () => Config.Skin,
                v =>
                {
                    string nextSkin = v ?? "";
                    Config.Skin = nextSkin;
                    if (!IsWriteBackSuppressed)
                    {
                        LiteMonitor.UI.Helpers.ThemeLiveCaptureConsentHelper.EnsureConsentForLiveTheme(FindForm(), Config, nextSkin);
                    }
                });
            group.AddLink(LanguageManager.T("Menu.ThemeEffectStatus.Label"),
                LanguageManager.T("Menu.OpenThemeEffectSettings"), OpenEffectSettings);
            _effectStatusRow = new FullWidthDetailRow(string.Empty);
            group.AddFullItem(_effectStatusRow);
            // 设置窗体明暗主题（与悬浮窗皮肤分离）：BeginPreview 已同步通知 SettingsForm.OnSettingsThemeChanged，不再重复全树遍历着色
            group.AddComboIndex(this, "Menu.SettingsThemeMode",
                new[]
                {
                    LanguageManager.T("Menu.SettingsThemeSystem"),
                    LanguageManager.T("Menu.SettingsThemeLight"),
                    LanguageManager.T("Menu.SettingsThemeDark"),
                },
                () => (int)Config.SettingThemeMode,
                idx =>
                {
                    Config.SettingThemeMode = (SettingThemeMode)idx;
                    SettingsThemeManager.BeginPreview((SettingThemeMode)idx);
                });

            // 2. Orientation
            _displayModeCombo = group.AddComboIndex(this, "Menu.DisplayMode",
                new[] { LanguageManager.T("Menu.Vertical"), LanguageManager.T("Menu.Horizontal") },
                () => Config.HorizontalMode ? 1 : 0,
                idx =>
                {
                    Config.HorizontalMode = (idx == 1);
                    _autoSwitchedFromHorizontal = false;
                });

            // 2.5 V3 面板网格布局与指标视觉样式
            _panelLayoutModeCombo = group.AddComboPair(this, LanguageManager.T("Menu.PanelLayoutMode"),
                new object[]
                {
                    new { Label = LanguageManager.T("Menu.PanelLayoutSingleColumn"), Value = "SingleColumn" },
                    new { Label = LanguageManager.T("Menu.PanelLayoutBentoGrid"), Value = "BentoGrid" }
                },
                () => string.IsNullOrWhiteSpace(Config.PanelLayoutMode) ? "SingleColumn" : Config.PanelLayoutMode,
                ApplyPanelLayoutModeEdit);

            group.AddComboPair(this, LanguageManager.T("Menu.MetricCardStyle"),
                new object[]
                {
                    new { Label = LanguageManager.T("Menu.MetricCardStyleAuto"), Value = "Auto" },
                    new { Label = LanguageManager.T("Menu.MetricCardStyleBar"), Value = "Bar" },
                    new { Label = LanguageManager.T("Menu.MetricCardStyleRingGauge"), Value = "RingGauge" },
                    new { Label = LanguageManager.T("Menu.MetricCardStyleSparklineCard"), Value = "SparklineCard" }
                },
                () => string.IsNullOrWhiteSpace(Config.MetricCardStyle) ? "Auto" : Config.MetricCardStyle,
                v => Config.MetricCardStyle = string.IsNullOrWhiteSpace(v) ? "Auto" : v);

            group.AddHint(LanguageManager.T("Menu.PanelLayoutModeHint"));

            // 3. Width / Opacity / Scale sliders
            _panelWidthSlider = group.AddFullSlider(this, "Menu.Width",
                min: UILayout.MinPanelWidthDip, max: 1200, step: 10,
                () => Config.PanelWidth,
                v =>
                {
                    Config.PanelWidth = v;
                    _autoWidenedFromWidth = null;
                },
                v => $"{v} px",
                width: 260);
            group.AddHint(LanguageManager.T("Menu.PanelWidthHint"));

            RegisterRefresh(() =>
            {
                _autoWidenedFromWidth = null;
                _autoSwitchedFromHorizontal = false;
            });

            group.AddFullSlider(this, "Menu.Opacity",
                min: 30, max: 100, step: 5,
                () => (int)Math.Round(Config.Opacity * 100),
                v => Config.Opacity = Math.Round(v / 100.0, 2),
                v => $"{v}%",
                width: 260);

            group.AddFullSlider(this, "Menu.Scale",
                min: 50, max: 200, step: 5,
                () => (int)Math.Round(Config.UIScale * 100),
                v => Config.UIScale = Math.Round(v / 100.0, 2),
                v => $"{v}%",
                width: 260);

            AddGroupToPage(group);
        }

        private void ApplyPanelLayoutModeEdit(string? value)
        {
            string normalized = string.IsNullOrWhiteSpace(value) ? "SingleColumn" : value;
            Config.PanelLayoutMode = normalized;

            if (string.Equals(normalized, "BentoGrid", StringComparison.OrdinalIgnoreCase))
            {
                // Bento 双列网格仅作用于竖屏模式，且面板宽度需 >= 340 DIP 才会启用双列；
                // 从横屏或过窄默认宽度切换时同步调整草稿并回显控件，避免点击应用后无任何变化。
                if (Config.HorizontalMode)
                {
                    _autoSwitchedFromHorizontal = true;
                    Config.HorizontalMode = false;
                    if (_displayModeCombo != null)
                    {
                        using (BeginSuppressWriteBack())
                        {
                            _displayModeCombo.SelectedIndex = 0;
                        }
                    }
                }

                if (Config.PanelWidth < UILayout.BentoMinPanelWidthDip)
                {
                    _autoWidenedFromWidth ??= Config.PanelWidth;
                    Config.PanelWidth = UILayout.BentoRecommendedPanelWidthDip;
                    _panelWidthSlider?.SetValueSilent(Config.PanelWidth);
                }
            }
            else
            {
                if (_autoWidenedFromWidth.HasValue)
                {
                    Config.PanelWidth = _autoWidenedFromWidth.Value;
                    _autoWidenedFromWidth = null;
                    _panelWidthSlider?.SetValueSilent(Config.PanelWidth);
                }

                if (_autoSwitchedFromHorizontal)
                {
                    Config.HorizontalMode = true;
                    _autoSwitchedFromHorizontal = false;
                    if (_displayModeCombo != null)
                    {
                        using (BeginSuppressWriteBack())
                        {
                            _displayModeCombo.SelectedIndex = 1;
                        }
                    }
                }
            }
        }

        private void CreateGpuRouteCard()
        {
            bool expanded = true;
            string initialSummary = RenderingRouteStatusView.ComposeStatusSummary(Config, UI, MainForm, Chinese);
            var group = new LiteSettingsGroup(
                LanguageManager.T("Menu.GpuEffectsCardTitle"),
                collapsible: true,
                expanded: expanded,
                summary: initialSummary);

            _gpuRouteGroup = group;
            group.AddLink(
                LanguageManager.T("Menu.RenderingRoute"),
                LanguageManager.T("Menu.OpenRenderingRouteDetails"),
                () => NavigateRequested?.Invoke("Rendering"));

            var liveBackground = _liveBackgroundToggle = new LiteCheck(
                Config.GpuLiveBackgroundEnabled,
                LanguageManager.T("Menu.Enable"));
            liveBackground.CheckedChanged += (_, _) =>
            {
                if (IsWriteBackSuppressed)
                {
                    return;
                }

                bool want = liveBackground.Checked;
                if (want && !Config.GpuWdaCapturePolicyAccepted)
                {
                    DialogResult accepted = MessageBox.Show(
                        FindForm(),
                        LanguageManager.T("Menu.LiveBackgroundConsentBody"),
                        LanguageManager.T("Menu.LiveBackgroundConsentTitle"),
                        MessageBoxButtons.OKCancel,
                        MessageBoxIcon.Warning);
                    if (accepted != DialogResult.OK)
                    {
                        using (BeginSuppressWriteBack())
                        {
                            liveBackground.Checked = false;
                        }
                        return;
                    }

                    Config.GpuWdaCapturePolicyAccepted = true;
                }

                Config.GpuLiveBackgroundEnabled = want;
                if (want)
                {
                    GpuStartupRetryRequested = true;
                }
            };
            group.AddItem(new LiteSettingsItem(
                LanguageManager.T("Menu.LiveBackgroundLabel"),
                liveBackground));
            RegisterRefresh(() =>
            {
                using (BeginSuppressWriteBack())
                {
                    liveBackground.Checked = Config.GpuLiveBackgroundEnabled;
                }
            });
            group.AddHint(LanguageManager.T("Menu.LiveBackgroundHint"));

            // V3 能效模式与全屏自动降档 / 场景切换
            group.AddComboPair(this, LanguageManager.T("Menu.PowerMode"),
                new object[]
                {
                    new { Label = LanguageManager.T("Menu.PowerModeAuto"), Value = "Auto" },
                    new { Label = LanguageManager.T("Menu.PowerModeOff"), Value = "Off" },
                    new { Label = LanguageManager.T("Menu.PowerModeEco"), Value = "Eco" }
                },
                () => string.IsNullOrWhiteSpace(Config.PowerMode) ? "Auto" : Config.PowerMode,
                v => Config.PowerMode = string.IsNullOrWhiteSpace(v) ? "Auto" : v);

            group.AddToggle(this, "Menu.AutoEcoOnFullscreen",
                () => Config.AutoEcoOnFullscreen,
                v => Config.AutoEcoOnFullscreen = v);

            var scenarioItems = new System.Collections.Generic.List<object>
            {
                new { Label = LanguageManager.T("Menu.None"), Value = "" }
            };
            try
            {
                foreach (var sc in new ScenarioProfileStore().LoadAll())
                {
                    if (!string.IsNullOrWhiteSpace(sc.Id))
                    {
                        scenarioItems.Add(new { Label = string.IsNullOrWhiteSpace(sc.Name) ? sc.Id : sc.Name, Value = sc.Id });
                    }
                }
            }
            catch
            {
                // 场景目录不可用时保持仅「无」选项，避免阻塞设置页打开。
            }

            group.AddComboPair(this, LanguageManager.T("Menu.FullscreenAutoScenario"),
                scenarioItems,
                () => Config.FullscreenAutoScenarioId ?? "",
                v => Config.FullscreenAutoScenarioId = v ?? "");

            group.AddHint(LanguageManager.T("Menu.PowerModeHint"));

            if (GpuStartupGuard.Shared.ConservativeForThisProcess)
            {
                _gpuRetryButton = new LiteButton(LanguageManager.T("Menu.GpuRetryButton"));
                _gpuRetryButton.Click += (_, _) => OnGpuRetryClicked();
                group.AddItem(new LiteSettingsItem(
                    LanguageManager.T("Menu.GpuRetryLabel"),
                    _gpuRetryButton));
                group.AddHint(LanguageManager.T("Menu.GpuRetryHint"));
                group.AddHint(LanguageManager.T("Menu.GpuRetryStudioHint"));
            }

            RegisterRefresh(() =>
            {
                if (_gpuRetryButton is null)
                {
                    return;
                }

                if (!GpuStartupRetryRequested)
                {
                    _gpuRetryButton.Enabled = true;
                    _gpuRetryButton.Text = LanguageManager.T("Menu.GpuRetryButton");
                }
            });

            AddGroupToPage(group);
        }

        private void OnGpuRetryClicked()
        {
            if (_gpuRetryButton is null)
            {
                return;
            }

            DialogResult accepted = MessageBox.Show(
                FindForm(),
                LanguageManager.T("Menu.GpuRetryConfirmBody"),
                LanguageManager.T("Menu.GpuRetryConfirmTitle"),
                MessageBoxButtons.OKCancel,
                MessageBoxIcon.Question);
            if (accepted != DialogResult.OK)
            {
                return;
            }

            GpuStartupRetryRequested = true;
            _gpuRetryButton.Enabled = false;
            _gpuRetryButton.Text = LanguageManager.T("Menu.GpuRetryRequested");
        }

        private void CreateHorizontalModeGroup()
        {
            string BuildSummary() => Config.HorizontalMode
                ? LanguageManager.T("Menu.GroupStateEnabled")
                : LanguageManager.T("Menu.HorizontalCollapsedSummary");

            var groupHorz = new LiteSettingsGroup(
                LanguageManager.T("Menu.Horizontal"),
                collapsible: true,
                expanded: Config.HorizontalMode,
                summary: BuildSummary());

            groupHorz.AddToggle(this, "Menu.TaskbarSingleLine",
                () => Config.HorizontalSingleLine,
                v => Config.HorizontalSingleLine = v);

            groupHorz.AddInt(this, "Menu.TaskbarItemSpacing", "px",
                () => Config.HorizontalItemSpacing,
                v => Config.HorizontalItemSpacing = v);

            groupHorz.AddInt(this, "Menu.TaskbarInnerSpacing", "px",
                () => Config.HorizontalInnerSpacing,
                v => Config.HorizontalInnerSpacing = v);

            groupHorz.AddLink(
                LanguageManager.T("Menu.HorizontalItemsLinkTitle"),
                LanguageManager.T("Menu.HorizontalItemsLinkText"),
                () => NavigateRequested?.Invoke("Monitor"));

            RegisterRefresh(() => groupHorz.SetHeaderSummary(BuildSummary()));

            AddGroupToPage(groupHorz);
        }

        private void CreateWebCard()
        {
            string BuildSummary() => Config.WebServerEnabled
                ? $"{LanguageManager.T("Menu.GroupStateEnabled")} · :{Config.WebServerPort}"
                : LanguageManager.T("Menu.GroupStateDisabled");

            var group = new LiteSettingsGroup(
                LanguageManager.T("Menu.WebServer"),
                collapsible: true,
                expanded: Config.WebServerEnabled,
                summary: BuildSummary());

            group.AddButton(LanguageManager.T("Menu.WebServerTip"), LanguageManager.T("Menu.OpenWeb"), () =>
            {
                OpenRunningWebMonitor();
            });

            group.AddToggle(this, "Menu.WebServer",
                () => Config.WebServerEnabled,
                v => Config.WebServerEnabled = v
            );

            group.AddToggle(this, "Menu.WebServerFps",
                () => Config.WebFpsEnabled,
                v => Config.WebFpsEnabled = v
            );
            group.AddHint(LanguageManager.T("Menu.WebServerFpsTip"));

            group.AddToggle(this, "Menu.WebServerRemoteControl",
                () => Config.WebServerRemoteControlEnabled,
                v => Config.WebServerRemoteControlEnabled = v
            );
            group.AddHint(LanguageManager.T("Menu.WebServerRemoteControlHint"));

            group.AddInt(this, "Menu.WebServerPort", "",
                () => Config.WebServerPort,
                v => Config.WebServerPort = v,
                60
            );

            bool isChinese = Chinese;

            group.AddComboIndex(this,
                isChinese ? "监听范围" : "Bind scope",
                isChinese
                    ? new[] { "仅本机 (127.0.0.1)", "局域网（必须设置口令）" }
                    : new[] { "Loopback only (127.0.0.1)", "LAN (password required)" },
                () => Config.WebServerBindMode == WebServerBindMode.Lan ? 1 : 0,
                idx => Config.WebServerBindMode = idx == 1 ? WebServerBindMode.Lan : WebServerBindMode.Loopback);

            group.AddInput(this,
                isChinese ? "允许的局域网地址" : "Allowed LAN addresses",
                () => Config.WebServerLanAddresses,
                v => Config.WebServerLanAddresses = v,
                isChinese ? "例如 192.168.1.20；留空表示只允许本机访问" : "e.g. 192.168.1.20 (empty = loopback only)",
                160);

            group.AddHint(isChinese
                ? "注意：局域网模式下 HTTP 与 WebSocket 均为明文传输，局域网内可被嗅探；如需公网或不可信网络访问，请在下方配置反向代理提供 TLS。"
                : "Notice: In LAN mode both HTTP and WebSocket use unencrypted traffic on the LAN; configure a TLS reverse proxy below or limit use to a trusted network.");

            var listenInfo = new LiteLink("", () => { });
            group.AddAction(isChinese ? "实际监听地址" : "Listening address", listenInfo);
            listenInfo.Text = BuildListenAddressText(isChinese);
            RegisterRefresh(() =>
            {
                listenInfo.Text = BuildListenAddressText(Chinese);
                group.SetHeaderSummary(BuildSummary());
            });

            group.AddInput(this, "Menu.WebServerPassword",
                () => Config.WebServerPassword,
                v => Config.WebServerPassword = v,
                LanguageManager.T("Menu.WebServerPasswordTip"),
                100, HorizontalAlignment.Center);

            group.AddHint(LanguageManager.T("Menu.WebServerPasswordFriendlyHint"));

            group.AddButton(
                isChinese ? "清除访问口令" : "Clear access password",
                isChinese ? "清除" : "Clear",
                () =>
                {
                    Config.WebServerPassword = "";
                    Config.WebServerPasswordHash = "";
                    Config.WebServerPasswordSalt = "";

                    if (Config.WebServerBindMode == WebServerBindMode.Lan)
                    {
                        MessageBox.Show(
                            isChinese
                                ? "已清除访问口令。\n\n当前监听范围是「局域网」：局域网模式必须设置访问口令。\n保存设置后网页服务会被停止（不会以无口令的方式继续对局域网开放）。\n\n如需继续在局域网访问，请重新填写口令。"
                                : "The access password has been cleared.\n\nThe bind scope is LAN, which requires an access password.\nSaving stops the web service (it will not stay open on the LAN without a password).\n\nEnter a password again if you still need LAN access.",
                            isChinese ? "清除访问口令" : "Clear access password",
                            MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }

                    OnShow();
                });

            if (Config.WebServerBindModeNeedsConvergence)
            {
                group.AddHint(isChinese
                    ? "ℹ 升级自旧版本：监听范围已保留为「局域网」以免远程访问突然中断。建议在确认其它设备不再需要访问后改回「仅本机」。"
                    : "ℹ Upgraded from an older version: the bind scope stays on LAN so remote access does not break unexpectedly. Consider switching back to loopback once no other device needs access.");
            }

            group.AddButton(isChinese ? "复制本机访问地址" : "Copy local access address",
                isChinese ? "复制地址" : "Copy address", CopyRunningWebAddress);
            group.AddLink(isChinese ? "连接故障排查" : "Connection troubleshooting",
                isChinese ? "打开防火墙设置与连接指引" : "Open firewall settings and connection guide",
                () => ShowFirewallHelp(isChinese));

            AddGroupToPage(group);
        }

        private void CreateWebReverseProxyCard()
        {
            bool HasProxyConfig() =>
                !string.IsNullOrWhiteSpace(Config.WebServerAllowedHosts) ||
                !string.IsNullOrWhiteSpace(Config.WebServerTrustedProxies) ||
                Config.WebServerTrustProxyHeaders;

            string BuildSummary() => HasProxyConfig()
                ? LanguageManager.T("Menu.GroupStateConfigured")
                : LanguageManager.T("Menu.GroupStateNotConfigured");

            var group = new LiteSettingsGroup(
                LanguageManager.T("Menu.WebServerReverseProxyCardTitle"),
                collapsible: true,
                expanded: HasProxyConfig(),
                summary: BuildSummary());

            group.AddInput(this, "Menu.WebServerAllowedHosts",
                () => Config.WebServerAllowedHosts,
                v => Config.WebServerAllowedHosts = v,
                LanguageManager.T("Menu.WebServerAllowedHostsTip"),
                220);

            group.AddInput(this, "Menu.WebServerTrustedProxies",
                () => Config.WebServerTrustedProxies,
                v => Config.WebServerTrustedProxies = v,
                LanguageManager.T("Menu.WebServerTrustedProxiesTip"),
                220);

            group.AddToggle(this, "Menu.WebServerTrustProxyHeaders",
                () => Config.WebServerTrustProxyHeaders,
                v => Config.WebServerTrustProxyHeaders = v);

            group.AddHint(LanguageManager.T("Menu.WebServerTrustProxyHeadersTip"));
            group.AddHint(LanguageManager.T("Menu.WebServerReverseProxyExamples"));
            group.AddHint(LanguageManager.T("Menu.WebServerReverseProxyErrors"));

            RegisterRefresh(() => group.SetHeaderSummary(BuildSummary()));

            AddGroupToPage(group);
        }

        /// <summary>
        /// 构造"实际监听地址"的显示文本（契约 W11：必须显示真实监听地址与端口）。
        /// </summary>
        /// <remarks>
        /// ★ 事实来源**只有真实端点一个**：<see cref="LiteWebServer.CurrentListenEndpoint"/>。
        ///   以前这里读的是**配置草稿** <c>Config.WebServerBindMode</c>，而端口读的是运行态
        ///   （<c>server.CurrentRunningPort</c>）—— 两端口径不一致：
        ///   用户在下拉框改了监听范围但还没点"应用设置"时，界面就已经按新草稿显示，
        ///   于是 LAN → 仅本机 时界面写着 127.0.0.1，而 socket 其实还绑在 0.0.0.0 上
        ///   ⇒ **对外暴露状态与界面显示相反**。
        /// ★ 未运行时**没有**真实端点 ⇒ 由 <see cref="AppActions.DescribeListenAddress"/> 显示 "-"，
        ///   绝不用配置草稿冒充"实际监听地址"。
        /// </remarks>
        internal string BuildListenAddressText(bool isChinese)
        {
            var server = LiteWebServer.Instance;
            bool running = server != null && server.IsRunning;
            IPEndPoint? endpoint = server != null && server.IsRunning ? server.CurrentListenEndpoint : null;
            return AppActions.DescribeListenAddress(endpoint, running, Config.WebServerPort, isChinese);
        }

        private string? RunningWebAddress()
        {
            var server = LiteWebServer.Instance;
            if (server?.IsRunning == true && server.CurrentRunningPort > 0)
                return $"http://127.0.0.1:{server.CurrentRunningPort}/";
            MessageBox.Show(FindForm(), GetText("网页版尚未启动。请先启用网页版并应用设置。", "The web monitor is not running. Enable it and apply settings first."), "LiteMonitor++", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return null;
        }

        private void OpenRunningWebMonitor()
        {
            string? address = RunningWebAddress();
            if (address == null) return;
            try { Process.Start(new ProcessStartInfo(address) { UseShellExecute = true }); }
            catch (Exception ex) { MessageBox.Show(FindForm(), ex.Message, "LiteMonitor++"); }
        }

        private void CopyRunningWebAddress()
        {
            string? address = RunningWebAddress();
            if (address == null) return;
            try { Clipboard.SetText(address); MessageBox.Show(FindForm(), GetText("已复制本机访问地址。", "Local access address copied."), "LiteMonitor++"); }
            catch (Exception ex) { MessageBox.Show(FindForm(), ex.Message, "LiteMonitor++"); }
        }

        private void ShowFirewallHelp(bool isChinese)
        {
            try
            {
                Process.Start(new ProcessStartInfo("firewall.cpl") { UseShellExecute = true });

                string msg;
                if (isChinese)
                {
                    msg = "如果您在首次启动时的【Windows 防火墙授权弹窗】中点击了“取消”，\n" +
                          "或者是直接关闭了弹窗，会导致手机无法内网访问网页。\n\n" +
                          "已为你打开防火墙设置，请按以下步骤手动“解封”：\n" +
                          "------------------------------\n" +
                          "1. 【关键】请点击新窗口左上侧的【允许应用或功能通过 Windows Defender 防火墙】。\n" +
                          "2. 点击右上角的【更改设置】按钮（如果是灰色的）。\n" +
                          "3. 在列表中找到【LiteMonitor++】。\n" +
                          "4. ★ 必须打三个勾（缺一不可）：\n" +
                          "   左侧名字【LiteMonitor++】\n" +
                          "   右侧【专用】\n" +
                          "   右侧【公用】\n" +
                          "5. 点击底部的【确定】保存。";
                }
                else
                {
                    msg = "If you clicked 'Cancel' or closed the firewall permission dialog on the first launch,\n" +
                          "your mobile device will not be able to connect to the web page.\n\n" +
                          "The firewall settings have been opened for you. Please follow these steps:\n" +
                          "------------------------------\n" +
                          "1. [Critical] Click 'Allow an app or feature through Windows Defender Firewall' on the top-left.\n" +
                          "2. Click the 'Change settings' button (if greyed out).\n" +
                          "3. Find 'LiteMonitor++' in the list.\n" +
                          "4. ★ You MUST check all three boxes:\n" +
                          "   Left Name [LiteMonitor++]\n" +
                          "   Right [Private]\n" +
                          "   Right [Public]\n" +
                          "5. Click [OK] at the bottom to save.";
                }
                MessageBox.Show(msg, isChinese ? "内网连接修复指引" : "Connection Fix Guide", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            catch (Exception ex) { MessageBox.Show(ex.Message); }
        }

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
