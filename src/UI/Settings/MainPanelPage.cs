using System;
using System.Drawing;
using System.Net;
using System.Windows.Forms;
using System.Linq;
using LiteMonitor.src.Core;
using LiteMonitor.src.Core.Actions;
using LiteMonitor.src.UI.Controls;
using LiteMonitor.src.WebServer;
using System.Diagnostics;
using LiteMonitor.src.SystemServices;
using LiteMonitor.Rendering.Configuration;

namespace LiteMonitor.src.UI.SettingsPage
{
    public class MainPanelPage : SettingsPageBase
    {
        private Panel _container;
        private bool _isLoaded = false;

        // ★ GPU 材质渲染卡已迁回本页（渲染路线交互优化）：主题选择即渲染意图，
        //   卡片紧随「外观」卡；路线诊断卡在「系统与硬件」页（聚合见 RenderingRouteStatusView）。

        /// <summary>GPU 开关被显式打开后请求一次启动重试（Apply 时由 SettingsForm 消费）。</summary>
        public bool GpuStartupRetryRequested { get; private set; }

        public void AcknowledgeGpuStartupRetryRequest() => GpuStartupRetryRequested = false;

        /// <summary>【S06】启动守卫重试按钮（仅守卫保守时创建；见 CreateGpuRouteCard）。</summary>
        private LiteButton? _gpuRetryButton;

        private bool Chinese => (Config.Language ?? string.Empty)
            .StartsWith("zh", StringComparison.OrdinalIgnoreCase);

        // 迁移自「渲染路线」页的内联双语取词（zh/en 二选一，不经语言文件）。
        private string GetText(string zh, string en) => Chinese ? zh : en;

        public MainPanelPage()
        {
            this.BackColor = UIColors.MainBg;
            this.Dock = DockStyle.Fill;
            this.Padding = new Padding(0);
            _container = new BufferedPanel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(20) };
            this.Controls.Add(_container);
        }

        public override void OnShow()
        {
            base.OnShow();
            if (Config == null || _isLoaded) return;

            _container.SuspendLayout();
            ClearAndDispose(_container.Controls);

            CreateBehaviorCard();
            CreateAppearanceCard();
            CreateGpuRouteCard();
            CreateHorizontalModeGroup();
            CreateWebCard();

            _container.ResumeLayout();
            _isLoaded = true;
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

        /// <summary>主题条目的路线后缀：GPU 主题在本机不可用时直接标注（预探测事实源）。</summary>
        private static string ThemeRouteSuffix(string name)
        {
            if (!ThemeManager.IsGpuTheme(name))
            {
                return LanguageManager.T("Menu.RouteSuffixGdi");
            }

            return Rendering.Gpu.Device.GpuCapabilityProbe.Probe().Availability
                != Rendering.Gpu.Device.GpuAvailability.Unavailable
                ? LanguageManager.T("Menu.RouteSuffixGpu")
                : LanguageManager.T("Menu.RouteSuffixGpuUnavailable");
        }

        private void CreateAppearanceCard()
        {
            var group = new LiteSettingsGroup(LanguageManager.T("Menu.Appearance"));

            // 1. Theme —— 下拉项带渲染路线后缀（R3 §4.2）：每项显示"{主题}{（GPU 材质）/（GDI+）}"，
            //    Value 仍是纯主题名（写回配置不变）。AddComboPair 第二参是**已本地化文本**。
            group.AddComboPair(this, LanguageManager.T("Menu.Theme"),
                ThemeManager.GetAvailableThemes().Select(n => (object)new
                {
                    Label = n + ThemeRouteSuffix(n),
                    Value = n
                }),
                () => Config.Skin,
                v => Config.Skin = v ?? "");
            // E05：设置窗体明暗主题（与悬浮窗 Skin 分离）——选择即写草稿并即时预览，
            // 保存经 ApplySettings 落定（SyncFromSettings 提交），取消/关闭由 FormClosing 还原。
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
                    if (SettingsThemeManager.BeginPreview((SettingThemeMode)idx) && FindForm() is { } root)
                    {
                        SettingsThemeManager.ApplyTo(root);
                        SettingsThemeApplier.Apply(root);
                    }
                });

            // 2. Orientation
            group.AddComboIndex(this, "Menu.DisplayMode", 
                new[] { LanguageManager.T("Menu.Vertical"), LanguageManager.T("Menu.Horizontal") },
                () => Config.HorizontalMode ? 1 : 0, 
                idx => Config.HorizontalMode = (idx == 1));

            // 3. Width
            int[] widths = { 180, 200, 220, 240, 260, 280, 300, 360, 420, 480, 540, 600, 660, 720, 780, 840, 900, 960, 1020, 1080, 1140, 1200 };
            group.AddCombo(this, "Menu.Width", 
                widths.Select(w => w + " px"), 
                () => Config.PanelWidth + " px",
                s => Config.PanelWidth = MetricUtils.ParseInt(s));

            // 4. Opacity
            double[] opacities = { 1.0, 0.95, 0.9, 0.85, 0.8, 0.75, 0.7, 0.6, 0.5, 0.4, 0.3 };
            group.AddCombo(this, "Menu.Opacity",
                opacities.Select(o => Math.Round(o * 100) + "%"),
                () => Math.Round(Config.Opacity * 100) + "%",
                s => Config.Opacity = MetricUtils.ParseDouble(s) / 100.0);

            // 5. Scale
            double[] scales = { 2.0, 1.75, 1.5, 1.25, 1.0, 0.9, 0.85, 0.8, 0.75, 0.7, 0.6, 0.5 };
            group.AddCombo(this, "Menu.Scale",
                scales.Select(s => (s * 100) + "%"),
                () => (Config.UIScale * 100) + "%",
                s => Config.UIScale = MetricUtils.ParseDouble(s) / 100.0);

            // ★ 旧「实时玻璃」开关已随 R3 改动三移除（2026-10-24 步 0 实测 GPU 实时背景
            //   在默认配置下可达，GPU 路线的「实时桌面背景」为替代功能，见「渲染路线」页）。
            //   配置值由 SettingsHelper 每次加载强制置 false；UIController 的玻璃机器保留
            //   （GDI+ 兜底路径 + 句柄代次消费方，LiveGlassRebuildWiringTests 护栏不因本次改动放宽）。

            // ★ 渲染路线状态行已迁入下方「渲染路线（GPU · DirectX 11）」卡的顶部 ——
            //   路线状态必须与它的开关同处一张卡：状态在外观卡、开关在另一张卡会让人
            //   以为"渲染路线页没迁过来"。完整诊断（原因码、守卫状态）在「系统与硬件」页。

            AddGroupToPage(group);

        }

        // ================================================================
        // GPU 材质渲染卡（自「渲染路线」页迁回，行为不变；WDA 首次政策弹窗与
        // GpuStartupRetryRequested 重试申请随迁 —— 渲染路线交互优化）
        // ================================================================
        private void CreateGpuRouteCard()
        {
            var group = new LiteSettingsGroup(GetText("渲染路线（GPU · DirectX 11）", "Rendering route (GPU · DirectX 11)"));

            // ★ 当前生效路线（只读摘要）：与开关同卡 ⇒ 一眼看清"这个主题走哪条路线"。
            //   跟随主题切换与 GPU 运行态刷新；完整诊断在「系统与硬件」页。
            Label routeStatusLabel = RenderingRouteStatusView.MakeValueLabel();
            routeStatusLabel.Text = RenderingRouteStatusView.ComposeStatusSummary(Config, UI, MainForm, Chinese);
            group.AddFullItem(new LiteSettingsItem(
                GetText("当前路线", "Current route"), routeStatusLabel));
            RegisterRefresh(() => routeStatusLabel.Text =
                RenderingRouteStatusView.ComposeStatusSummary(Config, UI, MainForm, Chinese));
            group.AddHint(GetText(
                "完整诊断（实际生效路线与原因码）在「系统与硬件」页。",
                "Full diagnostics (effective route and reason codes) are on the System & Hardware page."));

            group.AddToggle(
                this,
                GetText("GPU 材质渲染", "GPU material rendering"),
                () => Config.GpuThemeEffectsEnabled,
                value =>
                {
                    Config.GpuThemeEffectsEnabled = value;
                    if (value)
                    {
                        GpuStartupRetryRequested = true;
                    }
                });
            group.AddHint(GetText(
                "只对带有 rendering.backend=gpu 的 GPU 主题生效（关闭时显示不可用占位提示）；经典主题始终使用 GDI+ 路径。",
                "Only affects GPU themes with rendering.backend=gpu (shows an unavailable placeholder when off); classic themes always use the GDI+ path."));

            var liveBackground = new LiteCheck(
                Config.GpuLiveBackgroundEnabled,
                GetText("启用", "Enable"));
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
                        GetText(
                            "实时玻璃需要使用 Desktop Duplication，并通过 WDA_EXCLUDEFROMCAPTURE 排除整个顶层窗口。\n\n开启后，受支持的系统截图和录屏会看不到 LiteMonitor++。旧主题和固定输入模式不受影响。\n\n是否接受并开启实时背景？",
                            "Live glass uses Desktop Duplication and excludes the entire top-level window with WDA_EXCLUDEFROMCAPTURE.\n\nWhile active, supported screenshots and recordings will not show LiteMonitor++. Legacy themes and fixed-input mode are unaffected.\n\nAccept and enable live background?"),
                        GetText("实时玻璃捕获说明", "Live glass capture policy"),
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
                GetText("实时桌面背景", "Live desktop background"),
                liveBackground));
            // ★ 程序化刷新必须包在抑制域内：LiteCheck.Checked 赋值会触发 CheckedChanged，
            //   不抑制时「取消更改」等回填场景（值由 true 回落 false）会误弹 WDA 确认框。
            RegisterRefresh(() =>
            {
                using (BeginSuppressWriteBack())
                {
                    liveBackground.Checked = Config.GpuLiveBackgroundEnabled;
                }
            });
            group.AddHint(GetText(
                "实时背景与旧 LiveGlassEnabled 完全独立；赛博朋克主题始终为零抓屏。",
                "Live background is independent from legacy LiveGlassEnabled; cyberpunk always performs zero desktop capture."));

            // ──【S06】启动守卫状态与有界手动重试 ──
            // 守卫保守（上次尝试未确认首帧 / 守卫存储不可用）时提供显式重试入口：
            // 复用 GpuStartupRetryRequested + 既有 Apply 编排（SettingsForm 消费 →
            // AllowGpuStartupRetryAfterExplicitSettingsApply → AllowExplicitManualRetry）。
            // 一次申请一次尝试；页面刷新（RegisterRefresh）只恢复按钮可用性，不自动重试。
            if (GpuStartupGuard.Shared.ConservativeForThisProcess)
            {
                _gpuRetryButton = new LiteButton(GetText("重试 GPU 渲染", "Retry GPU rendering"));
                _gpuRetryButton.Click += (_, _) => OnGpuRetryClicked();
                group.AddItem(new LiteSettingsItem(
                    GetText("GPU 启动重试", "GPU startup retry"),
                    _gpuRetryButton));
                group.AddHint(GetText(
                    "上次 GPU 尝试未正常收尾（见「渲染路线」状态行）。重试按当前已保存的 GPU 与捕获权限执行，不会开启抓屏，也不会提交其他未保存的更改。",
                    "The previous GPU attempt did not finish cleanly (see the rendering route status). Retry uses the currently saved GPU and capture permissions, enables no capture, and submits no other pending changes."));
            }

            group.AddHint(GetText(
                "此处的重试只作用于主面板的 GPU 启动守卫；主题工作室预览有独立的启动守卫，需要在工作室中单独恢复。",
                "The retry here applies to the main panel GPU guard only; the theme studio preview has its own startup guard and is recovered separately in the studio."));

            RegisterRefresh(() =>
            {
                if (_gpuRetryButton is null)
                {
                    return;
                }

                if (!GpuStartupRetryRequested)
                {
                    // 尝试失败后允许再次手动申请（S06 §8.2.6）；成功路径下守卫已清，
                    // 按钮同样恢复，但卡片只在进页时保守才创建。
                    _gpuRetryButton.Enabled = true;
                    _gpuRetryButton.Text = GetText("重试 GPU 渲染", "Retry GPU rendering");
                }
            });

            AddGroupToPage(group);
        }

        /// <summary>
        /// 【S06】「重试 GPU」点击：确认按已保存权限执行后置位重试申请，
        /// 由 SettingsForm 在 Apply 时消费（一次申请一次尝试）。
        /// </summary>
        private void OnGpuRetryClicked()
        {
            if (_gpuRetryButton is null)
            {
                return;
            }

            DialogResult accepted = MessageBox.Show(
                FindForm(),
                GetText(
                    "将按当前已保存的 GPU 与捕获权限重试 GPU 渲染；不会开启抓屏，也不会提交其他未保存的更改。\n\n申请后请点击设置窗口的「应用」生效。",
                    "GPU rendering will be retried using the currently saved GPU and capture permissions; no capture is enabled and no other pending changes are submitted.\n\nClick Apply in the settings window to take effect."),
                GetText("重试 GPU 渲染", "Retry GPU rendering"),
                MessageBoxButtons.OKCancel,
                MessageBoxIcon.Question);
            if (accepted != DialogResult.OK)
            {
                return;
            }

            GpuStartupRetryRequested = true;
            _gpuRetryButton.Enabled = false;
            _gpuRetryButton.Text = GetText("已申请：点击应用生效", "Requested: click Apply");
        }

        private void CreateHorizontalModeGroup()
        {
            // --- Group: Horizontal Mode ---
            var groupHorz = new LiteSettingsGroup(LanguageManager.T("Menu.Horizontal"));

          

            // 1. Follow Taskbar
            groupHorz.AddToggle(this, "Menu.HorizontalFollowsTaskbar", 
                () => Config.HorizontalFollowsTaskbar, 
                v => Config.HorizontalFollowsTaskbar = v);
                
            // 2. Single Line
            groupHorz.AddToggle(this, "Menu.TaskbarSingleLine",
                () => Config.HorizontalSingleLine,
                v => Config.HorizontalSingleLine = v);

            // 3. Spacing
            groupHorz.AddInt(this, "Menu.TaskbarItemSpacing", "px",
                () => Config.HorizontalItemSpacing,
                v => Config.HorizontalItemSpacing = v);

            groupHorz.AddInt(this, "Menu.TaskbarInnerSpacing", "px",
                () => Config.HorizontalInnerSpacing,
                v => Config.HorizontalInnerSpacing = v);
            
            AddGroupToPage(groupHorz);
        }

        private void CreateWebCard()
        {
            var group = new LiteSettingsGroup(LanguageManager.T("Menu.WebServer")); 

            // A. Header with Action Button
            group.AddButton(LanguageManager.T("Menu.WebServerTip"), LanguageManager.T("Menu.OpenWeb"), () => 
            {
                OpenRunningWebMonitor();
            });

            // B. Settings
            group.AddToggle(this, "Menu.WebServer", 
                () => Config.WebServerEnabled, 
                v => Config.WebServerEnabled = v
            );

            // ★ 网页版帧率开关 (默认关闭)
            //   帧率需要额外的外部采集服务，开启会带来额外的采集开销，
            //   所以默认不勾选，由用户显式决定是否让网页端显示 FPS。
            group.AddToggle(this, "Menu.WebServerFps",
                () => Config.WebFpsEnabled,
                v => Config.WebFpsEnabled = v
            );
            group.AddHint(LanguageManager.T("Menu.WebServerFpsTip"));

            group.AddInt(this, "Menu.WebServerPort", "", 
                () => Config.WebServerPort, 
                v => Config.WebServerPort = v,
                60
            );

            bool isChinese = !string.IsNullOrEmpty(Config.Language) && 
                                     Config.Language.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

            // ★ 监听范围（SEC-001 / 契约 W12）
            //   新安装默认「仅本机」；存量配置（WebServerEnabled=true 且旧版本没有该字段）
            //   会被保留为「局域网」，并在下面提示用户收敛。
            group.AddComboIndex(this,
                isChinese ? "监听范围" : "Bind scope",
                isChinese
                    ? new[] { "仅本机 (127.0.0.1)", "局域网（必须设置口令）" }
                    : new[] { "Loopback only (127.0.0.1)", "LAN (password required)" },
                () => Config.WebServerBindMode == WebServerBindMode.Lan ? 1 : 0,
                idx => Config.WebServerBindMode = idx == 1 ? WebServerBindMode.Lan : WebServerBindMode.Loopback);

            // ★ 局域网模式下额外允许的主机名 / IP（进入 Host / Origin 白名单）
            group.AddInput(this,
                isChinese ? "允许的局域网地址" : "Allowed LAN addresses",
                () => Config.WebServerLanAddresses,
                v => Config.WebServerLanAddresses = v,
                isChinese ? "例如 192.168.1.20；留空表示只允许本机访问" : "e.g. 192.168.1.20 (empty = loopback only)",
                160);

            // ★ 明文传输告警（契约 W11）：局域网模式下 HTTP / WebSocket 都是明文。
            group.AddHint(isChinese
                ? "⚠ 局域网模式下 HTTP 与 WebSocket 均为**明文传输**，局域网内可被嗅探：请自行部署反向代理提供 TLS，或只在可信网络中使用。"
                : "⚠ In LAN mode both HTTP and WebSocket are transported in **clear text** and can be sniffed on the LAN: deploy a TLS reverse proxy yourself, or use it on a trusted network only.");

            // ================================================================
            // ★ [F02] 反向代理 / 外部访问（#580）
            // ================================================================

            // 允许的外部地址（外部 authority 白名单）
            group.AddInput(this, "Menu.WebServerAllowedHosts",
                () => Config.WebServerAllowedHosts,
                v => Config.WebServerAllowedHosts = v,
                LanguageManager.T("Menu.WebServerAllowedHostsTip"),
                220);

            // 可信代理（精确 IP）
            group.AddInput(this, "Menu.WebServerTrustedProxies",
                () => Config.WebServerTrustedProxies,
                v => Config.WebServerTrustedProxies = v,
                LanguageManager.T("Menu.WebServerTrustedProxiesTip"),
                220);

            // 信任转发头开关
            group.AddToggle(this, "Menu.WebServerTrustProxyHeaders",
                () => Config.WebServerTrustProxyHeaders,
                v => Config.WebServerTrustProxyHeaders = v);

            group.AddHint(LanguageManager.T("Menu.WebServerTrustProxyHeadersTip"));

            // 范例与错误原因
            group.AddHint(LanguageManager.T("Menu.WebServerReverseProxyExamples"));

            group.AddHint(LanguageManager.T("Menu.WebServerReverseProxyErrors"));

            // ★ 实际监听地址与端口（契约 W11：设置界面必须显示实际监听地址）
            var listenInfo = new LiteLink("", () => { });
            group.AddAction(isChinese ? "实际监听地址" : "Listening address", listenInfo);
            listenInfo.Text = BuildListenAddressText(isChinese);
            RegisterRefresh(() => listenInfo.Text = BuildListenAddressText(isChinese));

            // Password
            group.AddInput(this, "Menu.WebServerPassword",
                () => Config.WebServerPassword,
                v => Config.WebServerPassword = v,
                LanguageManager.T("Menu.WebServerPasswordTip"),
                100, HorizontalAlignment.Center);

            group.AddHint(isChinese
                ? "口令只以 PBKDF2 哈希 + 盐保存（不再回显明文，也不会写进 settings.json）；留空表示不修改。局域网模式必须设置口令：没有口令时服务拒绝启动，运行中清除口令也会停止网页服务。"
                : "The password is stored as a PBKDF2 hash + salt (never in clear text, never in settings.json); leave it empty to keep it unchanged. LAN mode requires a password: the service refuses to start without one, and clearing the password while running stops the web service.");

            // ★ 清除口令：哈希与盐要一起清掉（只清明文字段是不够的）
            group.AddButton(
                isChinese ? "清除访问口令" : "Clear access password",
                isChinese ? "清除" : "Clear",
                () =>
                {
                    Config.WebServerPassword = "";
                    Config.WebServerPasswordHash = "";
                    Config.WebServerPasswordSalt = "";

                    // ★ 局域网模式必须设置口令（R03）：清除并保存后网页服务会被**停止**，
                    //   绝不能变成"局域网里无凭据可访问"。这里先把后果讲清楚。
                    if (Config.WebServerBindMode == WebServerBindMode.Lan)
                    {
                        MessageBox.Show(
                            isChinese
                                ? "已清除访问口令。\n\n当前监听范围是「局域网」：局域网模式必须设置访问口令。\n保存设置后网页服务会被停止（不会以无口令的方式继续对局域网开放）。\n\n如需继续在局域网访问，请重新填写口令。"
                                : "The access password has been cleared.\n\nThe bind scope is LAN, which requires an access password.\nSaving stops the web service (it will not stay open on the LAN without a password).\n\nEnter a password again if you still need LAN access.",
                            isChinese ? "清除访问口令" : "Clear access password",
                            MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }

                    OnShow();   // 立即刷新界面（口令框回到空）
                });

            // ★ 存量配置提示：旧版本没有「监听范围」这一项，升级后仍保持旧的局域网行为，
            //   这里明确告诉用户可以收敛到「仅本机」。
            if (Config.WebServerBindModeNeedsConvergence)
            {
                group.AddHint(isChinese
                    ? "ℹ 升级自旧版本：监听范围已保留为「局域网」以免远程访问突然中断。建议在确认其它设备不再需要访问后改回「仅本机」。"
                    : "ℹ Upgraded from an older version: the bind scope stays on LAN so remote access does not break unexpectedly. Consider switching back to loopback once no other device needs access.");
            }

            // C. API Link
            //   ★ 旧的 "…/api/snapshot?pwd=123456" 链接已移除（契约 W13：口令不得进 URL）。
            //     网页版现在走「登录 → 主会话 Cookie → 一次性票据」的协议。
            group.AddButton(isChinese ? "复制本机访问地址" : "Copy local access address",
                isChinese ? "复制地址" : "Copy address", CopyRunningWebAddress);
            group.AddLink(isChinese ? "连接故障排查" : "Connection troubleshooting",
                isChinese ? "打开防火墙设置与连接指引" : "Open firewall settings and connection guide",
                () => ShowFirewallHelp(isChinese));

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
            var wrapper = new Panel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(0, 0, 0, 20) };
            wrapper.Controls.Add(group);
            _container.Controls.Add(wrapper);
            _container.Controls.SetChildIndex(wrapper, 0);
        }
    }
}
