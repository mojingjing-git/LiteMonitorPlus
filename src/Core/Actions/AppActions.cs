using System;
using System.Drawing;
using System.Net;
using System.Net.Sockets;
using System.Windows.Forms;
using LiteMonitor.src.UI;
// B3:HardwareMonitor 相关改走应用层网关(全限定),SystemServices using 移除(A-2 棘轮下降)
using LiteMonitor.src.WebServer; // ★★★ 引用 WebServer 命名空间 ★★★
using LiteMonitor.src.Plugins;
using System.Linq;
using System.Collections.Generic;
using LiteMonitor.Core.Actions.Services;
using LiteMonitor.Diagnostics;

namespace LiteMonitor.src.Core.Actions
{
    /// <summary>
    /// 全局动作执行器
    /// 封装所有“修改配置后需要立即生效”的业务逻辑
    /// 供 MenuManager (右键菜单) 和 SettingsForm (设置中心) 共同调用
    /// </summary>
    public static class AppActions
    {

        // ★★★ B3：选择性应用计划（纯函数，可测）★★★
        /// <summary>
        /// 差异 → 应用计划。UiGroup=界面重建组（含主题扇出面：Appearance/Sampling/Taskbar/Other
        /// 任一变化都整组重应用，保持 ApplyAllSettings 的既有顺序约束）；WebServer/Plugins
        /// 与界面无交叉依赖，可独立应用。空差异 → 三项全 false（保存零扰动）。
        /// </summary>
        internal readonly record struct ApplyPlan(bool UiGroup, bool WebServer, bool Plugins)
        {
            public bool Any => UiGroup || WebServer || Plugins;
        }

        internal static ApplyPlan ResolveApplyPlan(System.Collections.Generic.IEnumerable<LiteMonitor.Core.Actions.Services.SettingsFieldDiff> diffs)
            => ResolveApplyPlan(diffs, credentialChanged: false);

        internal static ApplyPlan ResolveApplyPlan(System.Collections.Generic.IEnumerable<LiteMonitor.Core.Actions.Services.SettingsFieldDiff> diffs, bool credentialChanged)
        {
            bool ui = false, web = false, plugins = false;
            foreach (var d in diffs)
            {
                switch (d.Module)
                {
                    case LiteMonitor.Core.Actions.Services.SettingsModule.WebServer: web = true; break;
                    case LiteMonitor.Core.Actions.Services.SettingsModule.Plugins: plugins = true; break;
                    default: ui = true; break;
                }
            }
            // R7：内存口令不进持久化快照比对——真实凭据变更由此显式触发 Web 应用，
            // 既修"空保存幻影 Web 差异"，也不丢真实改口令后的生效路径。
            if (credentialChanged) web = true;
            return new ApplyPlan(ui, web, plugins);
        }

        /// <summary>
        /// E00/R7 测试接缝：保存编排的「差异 + 凭据比对 → 应用计划」决策（<see cref="ApplySettingsSelectively"/>
        /// 的前缀原样抽出，行为零变化）。ApplySettingsSelectively 需要 MainForm/UIController 实例、
        /// 单测不可构造 ⇒ 测试在 CloneForDiff→Merge 之后调用本方法，验证完整保存编排的四态判定。
        /// </summary>
        internal static (ApplyPlan Plan, List<LiteMonitor.Core.Actions.Services.SettingsFieldDiff> Diffs)
            ResolveSaveApplyPlan(Settings before, Settings cfg)
        {
            var diffs = LiteMonitor.src.Core.Actions.SettingsChanger.ComputeDiff(before, cfg);
            bool credentialChanged =
                !string.Equals(before.WebServerPassword, cfg.WebServerPassword, StringComparison.Ordinal) ||
                !string.Equals(before.StoredWebPasswordHash, cfg.StoredWebPasswordHash, StringComparison.Ordinal) ||
                !string.Equals(before.WebServerPasswordSalt, cfg.WebServerPasswordSalt, StringComparison.Ordinal);
            return (ResolveApplyPlan(diffs, credentialChanged), diffs);
        }

        private static readonly HashSet<string> WindowAttributeFields = new(StringComparer.Ordinal)
        {
            "TopMost", "ClickThrough", "AutoHide", "Opacity", "ClampToScreen", "MainFormDoubleClickAction"
        };

        private static readonly HashSet<string> VisibilityFields = new(StringComparer.Ordinal)
        {
            "HideMainForm", "HideTrayIcon", "ShowTaskbar"
        };

        private static readonly HashSet<string> ThemeAndLayoutFields = new(StringComparer.Ordinal)
        {
            "Skin", "Language", "HorizontalMode", "HorizontalSingleLine",
            "HorizontalItemSpacing", "HorizontalInnerSpacing", "HorizontalFollowsTaskbar",
            "PanelWidth", "UIScale", "RefreshMs", "AnimationSpeed",
            "PanelLayoutMode", "MetricCardStyle",
            "GpuLiveBackgroundEnabled", "GpuWdaCapturePolicyAccepted",
            "PowerMode", "AutoEcoOnFullscreen", "FullscreenAutoScenarioId"
        };

        private static readonly HashSet<string> MonitorAndHardwareFields = new(StringComparer.Ordinal)
        {
            "RefreshMs", "ControllerProbeMode", "DiskProbeMode", "MonitorItems", "HorizontalFollowsTaskbar",
            "MonitoredGpuCount", "PreferredDisk", "PreferredNetwork", "PreferredGpu",
            "PreferredCpuFan", "PreferredCpuPump", "PreferredCaseFan", "PreferredMoboTemp",
            "CpuVoltageSource", "NetworkSpeedUnit", "DataTrafficUnit", "WebFpsEnabled",
            "IpTrafficExclusionEnabled", "IpTrafficExcludedCidrs", "IpTrafficExcludedIpv6Cidrs",
            "GroupAliases"
        };

        private static readonly HashSet<string> PassiveUiFields = new(StringComparer.Ordinal)
        {
            "SettingThemeMode", "AutoCheckUpdate", "AutoStart",
            "AlertMuteAll", "AlertTempEnabled", "AlertTempThreshold", "Thresholds", "AlertRules", "AlertRulesVersion",
            "RecordedMaxCpuPower", "RecordedMaxCpuClock", "RecordedMaxGpuPower", "RecordedMaxGpuClock",
            "RecordedMaxGpuDynamic"
        };

        /// <summary>
        /// B3：按 live/draft 差异选择性应用设置副作用。
        /// 空差异不应用；纯 Web/插件变更只动对应模块（不重建界面）；其余走与
        /// <see cref="ApplyAllSettings"/> 同序的界面重建组。返回应用摘要（诊断/日志用）。
        /// </summary>
        public static string ApplySettingsSelectively(Settings before, Settings cfg, MainForm mainForm, UIController ui, bool applyAutoStart)
        {
            var (plan, _) = ResolveSaveApplyPlan(before, cfg);
            if (!plan.Any) return "no-change";

            _ = ApplySettingsSelectivelyWithResults(before, cfg, mainForm, ui, applyAutoStart);
            return (plan.UiGroup ? "ui" : "") + (plan.WebServer ? "+web" : "") + (plan.Plugins ? "+plugins" : "");
        }

        /// <summary>
        /// INF-06：与 <see cref="ApplySettingsSelectively"/> 同序执行，但把每个受影响模块的
        /// 实际结果返回给调用方。组级失败（UI 重建组任一环节异常）按组标记失败，绝不把
        /// 未执行的模块报成成功；设置已落盘的事实由 SavedState 表达。
        /// </summary>
        public static IReadOnlyList<LiteMonitor.Core.Actions.Services.ModuleApplyResult> ApplySettingsSelectivelyWithResults(
            Settings before, Settings cfg, MainForm mainForm, UIController ui, bool applyAutoStart)
        {
            var (plan, diffs) = ResolveSaveApplyPlan(before, cfg);
            var results = new List<LiteMonitor.Core.Actions.Services.ModuleApplyResult>();
            if (!plan.Any) return results;

            if (plan.UiGroup)
            {
                string[] uiModules = diffs
                    .Where(d => d.Module != LiteMonitor.Core.Actions.Services.SettingsModule.WebServer
                             && d.Module != LiteMonitor.Core.Actions.Services.SettingsModule.Plugins)
                    .Select(d => d.Module.ToString())
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();
                try
                {
                    bool wasHorizontal = ui.IsLayoutHorizontal;
                    bool languageChanged = false;
                    bool languageOverridesChanged = false;
                    bool windowAttrChanged = false;
                    bool visibilityChanged = false;
                    bool themeOrLayoutChanged = false;
                    bool monitorOrHardwareChanged = false;
                    bool taskbarChanged = false;

                    foreach (var d in diffs)
                    {
                        if (d.Module is LiteMonitor.Core.Actions.Services.SettingsModule.WebServer
                                     or LiteMonitor.Core.Actions.Services.SettingsModule.Plugins)
                        {
                            continue;
                        }

                        bool classified = false;
                        if (d.Field == "Language")
                        {
                            languageChanged = true;
                            languageOverridesChanged = true;
                            themeOrLayoutChanged = true;
                            taskbarChanged = true;
                            classified = true;
                        }
                        if (d.Field is "GroupAliases" or "MonitorItems")
                        {
                            languageOverridesChanged = true;
                            classified = true;
                        }
                        if (WindowAttributeFields.Contains(d.Field))
                        {
                            windowAttrChanged = true;
                            classified = true;
                        }
                        if (VisibilityFields.Contains(d.Field))
                        {
                            visibilityChanged = true;
                            classified = true;
                        }
                        if (ThemeAndLayoutFields.Contains(d.Field))
                        {
                            themeOrLayoutChanged = true;
                            classified = true;
                        }
                        if (MonitorAndHardwareFields.Contains(d.Field) ||
                            d.Module == LiteMonitor.Core.Actions.Services.SettingsModule.Sampling)
                        {
                            monitorOrHardwareChanged = true;
                            classified = true;
                        }
                        if (d.Module == LiteMonitor.Core.Actions.Services.SettingsModule.Taskbar ||
                            d.Field is "HorizontalFollowsTaskbar" or "MonitorItems")
                        {
                            taskbarChanged = true;
                            classified = true;
                        }
                        if (PassiveUiFields.Contains(d.Field))
                        {
                            classified = true;
                        }

                        // 未知字段保守兜底：确保不会遗漏主题或布局刷新。
                        if (!classified)
                        {
                            themeOrLayoutChanged = true;
                            taskbarChanged = true;
                        }
                    }

                    if (languageChanged)
                    {
                        LanguageManager.Load(cfg.Language);
                    }
                    if (languageOverridesChanged)
                    {
                        cfg.SyncToLanguage();
                    }

                    if (applyAutoStart) ApplyAutoStart(cfg);

                    if (windowAttrChanged)
                    {
                        ApplyWindowAttributesCore(cfg, mainForm, rebuildMenus: false);
                    }

                    if (monitorOrHardwareChanged)
                    {
                        SyncMonitorItemsAndHardware(cfg);
                    }

                    if (themeOrLayoutChanged)
                    {
                        ApplyThemeAndLayoutCore(cfg, ui, mainForm, wasHorizontal, retainData: false,
                            rebuildMenus: false, reloadTaskbar: false);
                    }
                    else if (monitorOrHardwareChanged)
                    {
                        ui.RebuildLayout();
                    }

                    if (taskbarChanged && !themeOrLayoutChanged)
                    {
                        TaskbarRenderer.ReloadStyle(cfg);
                    }

                    if (visibilityChanged)
                    {
                        ApplyVisibilityCore(cfg, mainForm, rebuildMenus: false);
                    }

                    // 批处理收尾：任务栏与右键菜单各至多刷新 1 次（原路径 4×Taskbar + 5×Menus + 2×ApplyTheme）。
                    if (taskbarChanged || languageChanged || themeOrLayoutChanged || monitorOrHardwareChanged)
                    {
                        ReloadTaskbarWindows();
                    }
                    if (languageChanged || windowAttrChanged || themeOrLayoutChanged || monitorOrHardwareChanged || visibilityChanged)
                    {
                        mainForm.RebuildMenus();
                    }

                    foreach (string module in uiModules)
                        results.Add(LiteMonitor.Core.Actions.Services.ModuleApplyResult.Ok(module, "applied", "ui-group"));
                }
                catch (Exception ex)
                {
                    foreach (string module in uiModules)
                        results.Add(LiteMonitor.Core.Actions.Services.ModuleApplyResult.Fail(module, "applied", null, ex.Message));
                }
            }

            if (plan.WebServer)
            {
                try
                {
                    // R09：ApplyWebServer 是 void 门面，真实拒绝/启动失败通过
                    // WebServerApplyResult 返回且不会抛异常；必须消费它，不能把
                    // “未抛异常”当成“已生效”。
                    WebServerApplyResult webResult = ApplyWebServerWithResult(cfg);
                    bool rejected = webResult.RejectedLanWithoutPassword
                        || webResult.RejectedExternalWithoutPassword;
                    bool started = !cfg.WebServerEnabled || webResult.ServiceRunning;
                    if (rejected || !started)
                    {
                        string reason = string.IsNullOrWhiteSpace(webResult.ErrorMessage)
                            ? "网页服务未按请求生效。"
                            : webResult.ErrorMessage;
                        results.Add(LiteMonitor.Core.Actions.Services.ModuleApplyResult.Fail(
                            nameof(LiteMonitor.Core.Actions.Services.SettingsModule.WebServer),
                            "applied", null, reason, retryable: true));
                    }
                    else
                    {
                        results.Add(LiteMonitor.Core.Actions.Services.ModuleApplyResult.Ok(
                            nameof(LiteMonitor.Core.Actions.Services.SettingsModule.WebServer),
                            "applied",
                            webResult.ServiceRunning ? $"web:running:{cfg.WebServerPort}" : "web:stopped"));
                    }
                }
                catch (Exception ex)
                {
                    results.Add(LiteMonitor.Core.Actions.Services.ModuleApplyResult.Fail(nameof(LiteMonitor.Core.Actions.Services.SettingsModule.WebServer), "applied", null, ex.Message));
                }
            }

            if (plan.Plugins)
            {
                try
                {
                    PluginManager.Instance.Reload(cfg);
                    results.Add(LiteMonitor.Core.Actions.Services.ModuleApplyResult.Ok(nameof(LiteMonitor.Core.Actions.Services.SettingsModule.Plugins), "applied", "plugins"));
                }
                catch (Exception ex)
                {
                    results.Add(LiteMonitor.Core.Actions.Services.ModuleApplyResult.Fail(nameof(LiteMonitor.Core.Actions.Services.SettingsModule.Plugins), "applied", null, ex.Message));
                }
            }

            return results;
        }

        // ★★★ 新增：全局应用入口 ★★★
        public static void ApplyAllSettings(Settings cfg, MainForm mainForm, UIController ui, bool applyAutoStart = false)
        {
            // 0. [核心修复] 在任何逻辑执行前，记录当前的渲染模式
            // 防止 ApplyLanguage -> ApplyTheme 提前重置了 ui 的状态导致无法判断是否切换了模式
            bool wasHorizontal = ui.IsLayoutHorizontal;

            // 1. 语言变更 (注意：传 null 给 ui，防止它在此提前触发 ApplyTheme)
            ApplyLanguage(cfg, null, mainForm); 

            // 2. 系统级设置
            // 开机启动会调用 schtasks 写计划任务，只能在开关变化时执行，避免每次应用设置都触发杀软拦截。
            if (applyAutoStart) ApplyAutoStart(cfg);
            ApplyWindowAttributes(cfg, mainForm); // 基础窗口属性

            // 3. 界面布局与主题 (传入原始状态以判断是否需要居中)
            ApplyThemeAndLayout(cfg, ui, mainForm, wasHorizontal); 
            
            // 4. 子模块特定设置
            ApplyMonitorLayout(cfg, ui, mainForm); // 监控项、硬件源变更
            ApplyTaskbarStyle(cfg, ui);       // 任务栏样式

            // ★★★ 5. [新增] 应用网页服务设置 (重启服务以应用端口变更) ★★★
            ApplyWebServer(cfg);

            // 6. 应用插件设置 (重载实例并清除缓存)
            PluginManager.Instance.Reload(cfg);

            // 7. 可见性 (最后执行，避免闪烁)
            ApplyVisibility(cfg, mainForm);
        }

        
        // =============================================================
        // 1. 核心系统动作 (语言、开机自启)
        // =============================================================

        public static void ApplyLanguage(Settings cfg, UIController? ui, MainForm form)
        {
            // 1. 加载语言资源
            LanguageManager.Load(cfg.Language);
            
            // 2. 同步自定义名称 (防止语言包覆盖了用户的自定义重命名)
            cfg.SyncToLanguage();

            // 3. 刷新主题（这也同时刷新了字体、布局计算、Timer间隔等）
            ui?.ApplyTheme(cfg.Skin);
            
            // 4. 重建右键菜单（更新文字）
            form.RebuildMenus();
            
            // 5. 刷新任务栏窗口（如果有）
            ReloadTaskbarWindows();
        }

        public static void ApplyAutoStart(Settings cfg)
        {
            LiteMonitor.src.SystemServices.AutoStart.Set(cfg.AutoStart);
        }

        // =============================================================
        // 2. 窗口行为与属性 (置顶、穿透、自动隐藏、透明度)
        // =============================================================

        public static void ApplyWindowAttributes(Settings cfg, MainForm form) =>
            ApplyWindowAttributesCore(cfg, form, rebuildMenus: true);

        private static void ApplyWindowAttributesCore(Settings cfg, MainForm form, bool rebuildMenus)
        {
            // 置顶
            if (form.TopMost != cfg.TopMost) form.TopMost = cfg.TopMost;
            form.RefreshTopMost(forceReinsert: true);
            
            // 鼠标穿透
            form.SetClickThrough(cfg.ClickThrough);
            
            // 自动隐藏（R2）：tick 常驻（看门狗/泊出恢复常活）；关闭时恢复泊出态。
            // 旧实现 StopAutoHideTimer 会停掉整个 250ms tick ⇒ 泊出恢复与看门狗成死代码（评审 P1）。
            form.InitAutoHideTimer();
            if (!cfg.AutoHide) form.DisableAutoHide();

            // 透明度
            double targetOpacity = Math.Clamp(cfg.Opacity, 0.1, 1.0);
            if (Math.Abs(form.WindowOpacity - targetOpacity) > 0.01)
                form.SetWindowOpacity(targetOpacity);

            // 5. 刷新菜单 (确保透明度、置顶等勾选状态同步更新)
            if (rebuildMenus) form.RebuildMenus();
        }

        // =============================================================
        // 3. 窗口可见性管理 (主界面、托盘、任务栏) - 含防呆
        // =============================================================

        public static void ApplyVisibility(Settings cfg, MainForm form) =>
            ApplyVisibilityCore(cfg, form, rebuildMenus: true);

        private static void ApplyVisibilityCore(Settings cfg, MainForm form, bool rebuildMenus)
        {
            // --- 防呆逻辑 ---
            // 检查三者（任务栏显示、隐藏界面、托盘图标）是否至少保留一个
            if (!cfg.ShowTaskbar && cfg.HideMainForm && cfg.HideTrayIcon)
            {
                // 如果全关了，强制打开托盘图标
                cfg.HideTrayIcon = false; 
                // (注意：配置值的持久化Save由调用方负责，或者在这里Save也可以，但为了逻辑分离通常由调用方Save)
            }

            // --- 执行动作 ---
            
            // 1. 托盘
            if (cfg.HideTrayIcon) form.HideTrayIcon();
            else form.ShowTrayIcon();

            // 2. 主窗口
            // HideMainForm = true 意味着我们要执行 Hide()
            if (cfg.HideMainForm) form.Hide();
            else form.Show();

            // 3. 任务栏窗口
            form.ToggleTaskbar(cfg.ShowTaskbar);
            
            // 4. 刷新菜单
            // 因为可见性改变可能影响菜单项的勾选状态（尤其是防呆逻辑修正后），也可能影响“任务栏显示”等选项的状态
            if (rebuildMenus) form.RebuildMenus(); 
        }

        // =============================================================
        // 4. 外观与布局 (主题、缩放、宽度、刷新率、显示模式)
        // =============================================================

        public static void ApplyThemeAndLayout(Settings cfg, UIController? ui, MainForm form, bool? wasHorizontal = null, bool retainData = false) =>
            ApplyThemeAndLayoutCore(cfg, ui, form, wasHorizontal, retainData, rebuildMenus: true, reloadTaskbar: true);

        private static void ApplyThemeAndLayoutCore(
            Settings cfg, UIController? ui, MainForm form, bool? wasHorizontal, bool retainData,
            bool rebuildMenus, bool reloadTaskbar)
        {
            ApplyOperationResult result = ApplyThemeAndLayoutWithResult(
                cfg, ui, form, wasHorizontal, retainData, revision: 0,
                rebuildMenus: rebuildMenus, reloadTaskbar: reloadTaskbar);
            if (result.OverallStatus is ApplyOperationStatus.Failed or ApplyOperationStatus.Partial)
            {
                string reason = string.Join("；", result.Modules
                    .Where(m => !m.Applied)
                    .Select(m => m.Module + "：" + (m.FailureReason ?? "失败")));
                throw new InvalidOperationException(reason);
            }
        }

        /// <summary>
        /// R3/F02：按阶段报告主题运行时提交、菜单、任务栏、布局结果。
        /// 主题已提交后后续模块失败时返回 Partial，绝不声称原子回滚。
        /// </summary>
        internal static bool HasThemeCommitted(
            ThemeManager.ThemeLoadResult? previousLoad,
            ThemeManager.ThemeLoadResult? actualLoad,
            Theme? previousTheme,
            Theme? actualTheme)
        {
            if (!ReferenceEquals(previousTheme, actualTheme)) return true;
            if (previousLoad is null || actualLoad is null) return false;

            // 同名文件也可能已经是新修订：必须比较来源文件和内容摘要，
            // 不能只比较 Theme.Name（显示名）。
            return !string.Equals(actualLoad.SourceHash, previousLoad.SourceHash,
                       StringComparison.OrdinalIgnoreCase)
                || !string.Equals(actualLoad.SourcePath, previousLoad.SourcePath,
                       StringComparison.OrdinalIgnoreCase);
        }

        private static bool CanRestorePrevious(ThemeManager.ThemeLoadResult? previous)
        {
            if (previous is not { Success: true, Theme: not null }
                || string.IsNullOrWhiteSpace(previous.RequestedName)
                || string.IsNullOrWhiteSpace(previous.SourcePath)
                || !System.IO.File.Exists(previous.SourcePath))
            {
                return false;
            }

            try
            {
                ThemeManager.ThemeLoadResult current =
                    ThemeManager.Inspect(previous.SourcePath, previous.RequestedName);
                current.Theme?.DisposeFonts();
                return current.Success
                    && string.Equals(current.SourceHash, previous.SourceHash, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        public static ApplyOperationResult ApplyThemeAndLayoutWithResult(
            Settings cfg, UIController? ui, MainForm form, bool? wasHorizontal = null,
            bool retainData = false, long revision = 0) =>
            ApplyThemeAndLayoutWithResult(cfg, ui, form, wasHorizontal, retainData, revision,
                rebuildMenus: true, reloadTaskbar: true);

        private static ApplyOperationResult ApplyThemeAndLayoutWithResult(
            Settings cfg, UIController? ui, MainForm form, bool? wasHorizontal,
            bool retainData, long revision, bool rebuildMenus, bool reloadTaskbar)
        {
            var modules = new List<ModuleApplyResult>();
            string operationId = "theme:" + cfg.Skin + ":" + Guid.NewGuid().ToString("N")[..8];

            // 1. 确定是否发生了模式切换
            // 如果外部没传 wasHorizontal，则尝试从 ui 获取当前渲染状态
            bool oldMode = wasHorizontal ?? (ui?.IsLayoutHorizontal ?? cfg.HorizontalMode);
            bool modeChanged = (oldMode != cfg.HorizontalMode);

            Point? center = null;
            if (modeChanged && form.Visible && form.WindowState == FormWindowState.Normal)
            {
                center = new Point(form.Left + form.Width / 2, form.Top + form.Height / 2);
            }

            // 2. 应用主题（真正的运行时提交）
            ThemeManager.ThemeLoadResult? previousLoad = ThemeManager.LastLoad;
            Theme previousThemeObject = ThemeManager.Current;
            string previousTheme = previousThemeObject.Name;
            if (ui is null)
            {
                modules.Add(ModuleApplyResult.Ok("ThemeRuntime", saved: "no-ui", effective: "skipped"));
            }
            else
            {
                try
                {
                    ui.ApplyTheme(cfg.Skin, retainData);
                    modules.Add(ModuleApplyResult.Ok("ThemeRuntime", saved: cfg.Skin,
                        effective: ThemeManager.Current.Name, moduleRevision: revision));
                }
                catch (Exception ex)
                {
                    // R08：ApplyTheme 可能在 ThemeManager.Current 已切到新主题之后、
                    // 窗口/外观/路由后段才抛错。此时不能假装“旧主题仍有效”，
                    // 必须先按来源身份/摘要确认是否已提交，再尝试恢复旧修订；
                    // 同名文件被覆盖时不能仅凭显示名加载“旧主题”。
                    ThemeManager.ThemeLoadResult? actualLoad = ThemeManager.LastLoad;
                    string actualTheme = ThemeManager.Current.Name;
                    bool committed = HasThemeCommitted(
                        previousLoad, actualLoad, previousThemeObject, ThemeManager.Current);
                    bool restored = false;
                    string restoreError = "";
                    if (committed)
                    {
                        if (CanRestorePrevious(previousLoad))
                        {
                            try
                            {
                                ui.ApplyTheme(previousLoad!.RequestedName, retainData);
                                ThemeManager.ThemeLoadResult? restoredLoad = ThemeManager.LastLoad;
                                restored = restoredLoad is { Success: true }
                                    && string.Equals(restoredLoad.RequestedName, previousLoad.RequestedName, StringComparison.Ordinal)
                                    && string.Equals(restoredLoad.SourceHash, previousLoad.SourceHash, StringComparison.OrdinalIgnoreCase);
                                actualTheme = ThemeManager.Current.Name;
                                if (!restored)
                                    restoreError = "旧主题文件已变化，恢复后身份不一致。";
                            }
                            catch (Exception restoreEx)
                            {
                                restoreError = restoreEx.Message;
                                actualTheme = ThemeManager.Current.Name;
                            }
                        }
                        else
                        {
                            restoreError = "旧主题文件已被同名修订覆盖，无法恢复旧版本。";
                        }
                    }

                    modules.Add(ModuleApplyResult.Fail("ThemeRuntime", cfg.Skin,
                        actualTheme, ex.Message + (restored ? "；已恢复旧主题。" : ""),
                        retryable: true, moduleRevision: revision));

                    if (committed && !restored)
                    {
                        // 运行时已部分提交且恢复失败：后续菜单/任务栏不能继续按
                        // “全部失败”处理，否则调用方会回滚 Skin 而画面仍是新主题。
                        ApplyOperationResult partial = new(
                            operationId,
                            revision,
                            revision == 0 ? null : revision,
                            ApplyOperationStatus.Partial,
                            modules,
                            "theme-runtime-partial");
                        RecordApplyDiagnostic(partial);
                        return partial;
                    }

                    ApplyOperationResult failed = ApplyOperationResult.FromModules(operationId, revision, modules,
                        effectiveRevision: null, failureCode: "theme-runtime-failed");
                    RecordApplyDiagnostic(failed);
                    return failed;
                }
            }

            // 3. 菜单
            if (rebuildMenus)
            {
                try
                {
                    form.RebuildMenus();
                    modules.Add(ModuleApplyResult.Ok("Menus", moduleRevision: revision));
                }
                catch (Exception ex)
                {
                    modules.Add(ModuleApplyResult.Fail("Menus", "rebuilt", null, ex.Message,
                        retryable: true, moduleRevision: revision));
                }
            }

            // 4. 任务栏窗口
            if (reloadTaskbar)
            {
                try
                {
                    ReloadTaskbarWindows();
                    modules.Add(ModuleApplyResult.Ok("Taskbar", moduleRevision: revision));
                }
                catch (Exception ex)
                {
                    modules.Add(ModuleApplyResult.Fail("Taskbar", "reloaded", null, ex.Message,
                        retryable: true, moduleRevision: revision));
                }
            }

            // 5. 居中重定位
            if (center.HasValue)
            {
                try
                {
                    form.ApplyRoundedCorners();
                    form.Location = new Point(center.Value.X - form.Width / 2, center.Value.Y - form.Height / 2);
                    form.EnsureVisibleAndSavePos();
                    modules.Add(ModuleApplyResult.Ok("Layout", moduleRevision: revision));
                }
                catch (Exception ex)
                {
                    modules.Add(ModuleApplyResult.Fail("Layout", "center", null, ex.Message,
                        retryable: false, moduleRevision: revision));
                }
            }

            ApplyOperationResult completed = ApplyOperationResult.FromModules(operationId, revision, modules,
                effectiveRevision: revision > 0 ? revision : null);
            RecordApplyDiagnostic(completed);
            return completed;
        }

        private static void RecordApplyDiagnostic(ApplyOperationResult result)
        {
            try
            {
                DiagnosticSeverity severity = result.OverallStatus switch
                {
                    ApplyOperationStatus.Applied => DiagnosticSeverity.Info,
                    ApplyOperationStatus.Partial => DiagnosticSeverity.Warning,
                    ApplyOperationStatus.Pending or ApplyOperationStatus.Cancelled => DiagnosticSeverity.Warning,
                    _ => DiagnosticSeverity.Error,
                };
                var context = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["status"] = result.OverallStatus.ToString(),
                    ["revision"] = result.RequestRevision.ToString(),
                    ["count"] = result.Modules.Count.ToString(),
                };
                if (!string.IsNullOrWhiteSpace(result.FailureCode)) context["error_code"] = result.FailureCode;
                DiagnosticHub.Current.Record("apply", severity,
                    result.OverallStatus == ApplyOperationStatus.Applied ? "apply-applied" : "apply-not-applied",
                    result.OperationId, context);
            }
            catch
            {
                // 诊断失败不得影响应用路径。
            }
        }

        // =============================================================
        // 5. 数据源与监控项 (磁盘/网络源、监控开关)
        // =============================================================

        private static void SyncMonitorItemsAndHardware(Settings cfg)
        {
            if (cfg != null)
            {
                int detectedGpuCount = LiteMonitor.SystemServices.HardwareGateway.DetectedGpuCount;
                int cap = detectedGpuCount > 0
                    ? detectedGpuCount
                    : Math.Max(1, cfg.MonitoredGpuCount);

                GpuItemSync.Ensure(cfg, availableGpuCount: cap);
            }

            if (LiteMonitor.SystemServices.HardwareGateway.SupportsHardwareRefresh)
            {
                LiteMonitor.SystemServices.HardwareGateway.RefreshHardwareConfig();
            }
        }

        public static void ApplyMonitorLayout(Settings cfg, UIController? ui, MainForm form, bool rebuildMenus = true)
        {
            SyncMonitorItemsAndHardware(cfg);

            // 重新计算哪些格子要显示 (主界面和任务栏的数据列都会重建)
            ui?.RebuildLayout();
            
            // 因为监控项变了（比如开启了GPU），菜单里的勾选状态也得变
            // 优化：在右键菜单直接操作时，无需重建菜单，避免冗余
            if (rebuildMenus)
            {
                form.RebuildMenus();
            }
            
            // 任务栏窗口的内容也取决于监控项配置，必须刷新
            ReloadTaskbarWindows();
        }

        // =============================================================
        // 6. 任务栏样式 (字体、对齐、紧凑模式)
        // =============================================================
        
        public static void ApplyTaskbarStyle(Settings cfg, UIController? ui)
        {
            // 仅刷新任务栏样式与窗口，不再无条件触发主面板完整 ApplyTheme / GPU 重配。
            TaskbarRenderer.ReloadStyle(cfg);
            ReloadTaskbarWindows();
        }

        // =============================================================
        // 7. 网页服务 (新增逻辑)
        // =============================================================

        /// <summary>
        /// 应用网页服务设置（启停 / 端口 / 凭据）。
        /// </summary>
        /// <remarks>
        /// ★ 保留无返回值的老签名给既有调用点；需要结果（提示 / 断言）用
        ///   <see cref="ApplyWebServerWithResult"/>。
        /// </remarks>
        public static void ApplyWebServer(Settings cfg)
        {
            ApplyWebServerWithResult(cfg);
        }

        /// <summary>
        /// 应用网页服务设置，并返回**确定的结果**（停止 / 重启 / 拒绝 / 失败）。
        /// </summary>
        /// <remarks>
        /// ★ R03：判定"凭据是否变了"必须用**有效凭据指纹**
        ///   （<see cref="Settings.GetWebPasswordFingerprint"/>）而不是明文 ——
        ///   迁移后的生产形态里明文恒为空串，拿明文比较**永远发现不了**
        ///   "哈希被清掉 / 哈希被换掉"这类变更。
        /// ★ R03：「局域网暴露 + 没有有效凭据」⇒ **停止服务**（并给出明确结果），
        ///   绝不"无口令继续监听"；判定与冷启动守卫共用
        ///   <see cref="WebServerAccessPolicy"/>，运行中的变更绕不过冷启动约束。
        /// ★ 停止 / 重启都会连带撤销全部主会话、票据与已建立的 WebSocket 连接
        ///   （见 <c>WebSessionManager.Stop()</c>）—— 凭据变了还留着旧连接等于撤销形同虚设。
        /// </remarks>
        public static WebServerApplyResult ApplyWebServerWithResult(Settings cfg)
        {
            var result = new WebServerApplyResult();
            var server = LiteWebServer.Instance;
            if (server == null || cfg == null)
            {
                result.ServiceRunning = false;
                return result;
            }

            bool shouldRun = cfg.WebServerEnabled;
            bool isRunning = server.IsRunning;
            int targetPort = cfg.WebServerPort;
            int currentPort = server.CurrentRunningPort;

            // ★ 有效凭据指纹："" = 没有有效凭据
            string targetFingerprint = cfg.GetWebPasswordFingerprint();
            string currentFingerprint = server.CurrentCredentialFingerprint;
            bool credentialChanged = !string.Equals(targetFingerprint, currentFingerprint, StringComparison.Ordinal);

            // ★ 监听范围是否变了：比的是"配置要的"与"运行中**实际生效**的"。
            //   只改监听范围（不动端口、不动凭据）同样必须重绑 ——
            //   否则用户把「局域网」收回「仅本机」，socket 仍绑在 0.0.0.0 上
            //   （对外暴露状态与界面显示相反：界面写着 127.0.0.1，实际却是全网卡）。
            //   反向（仅本机 → 局域网）同样要重绑，否则服务仍旧只监听 127.0.0.1。
            // ★ 归一化口径与 LiteWebServer.Start 完全一致：只有 Lan 才是局域网，其余（含 Unset）按仅本机。
            WebServerBindMode targetBindMode = cfg.WebServerBindMode == WebServerBindMode.Lan
                ? WebServerBindMode.Lan
                : WebServerBindMode.Loopback;
            bool bindModeChanged = server.CurrentBindMode.HasValue
                && server.CurrentBindMode.Value != targetBindMode;

            // ★ [F02] 访问边界（允许的外部地址 / 可信代理 / 信任开关）变了 ⇒ 必须重启：
            //   重启会撤销全部会话 / 票据 / 已建立的 WS 连接 ⇒ 白名单收紧后旧连接无法绕过新策略。
            string targetPolicyFingerprint = WebServerAccessPolicy.BuildBoundary(cfg, targetPort).Fingerprint;
            bool accessPolicyChanged = !string.Equals(
                server.CurrentAccessPolicyFingerprint, targetPolicyFingerprint, StringComparison.Ordinal);

            // ★ 运行时监听策略：配置要求监听局域网，**或**运行时实际绑在非回环地址上
            bool runtimeLanExposed = server.IsLanExposed;

            // ★ 注意：WebFpsEnabled 不需要重启服务。
            //   它只在"网页版帧率"开关里参与 FPS 需求判定（WebFpsDemand），
            //   而需求判定是每次实时读取配置的，改完立即生效。
            //   反过来，服务 Stop/重启会清空全部 Web 需求（连接 + HTTP 租期），见 WebSessionManager.Stop()。

            // ★ 「局域网暴露 + 没有有效凭据」⇒ 停止服务（确定行为，不是"继续监听"）
            if (shouldRun && WebServerAccessPolicy.IsLanAccessForbidden(cfg, runtimeLanExposed))
            {
                if (isRunning)
                {
                    // ★ Stop 会连带撤销全部会话 / 票据 / 已建立的 WS 连接
                    server.Stop();
                }
                result.RejectedLanWithoutPassword = true;
                result.ServiceRunning = server.IsRunning;
                result.ErrorMessage = "局域网模式必须设置访问口令：网页服务已停止" +
                                      "（不会以无口令方式继续对局域网监听）。";
                System.Diagnostics.Debug.WriteLine("[WebServer] " + result.ErrorMessage);
                return result;
            }

            // ★ [F02] 「外部（反向代理）暴露 + 没有有效凭据」⇒ 同样停止服务。
            //   与局域网那条**共用同一套凭据口径**：反代从环回连进来也算对外暴露，
            //   不继承"环回无凭据"的信任。
            if (shouldRun && WebServerAccessPolicy.IsExternalAccessForbidden(cfg, false))
            {
                if (isRunning)
                {
                    server.Stop();
                }
                result.RejectedExternalWithoutPassword = true;
                result.ServiceRunning = server.IsRunning;
                result.ErrorMessage = "配置了允许的外部地址（反向代理）就必须设置访问口令：网页服务已停止" +
                                      "（不会以无口令方式继续对外提供访问）。";
                System.Diagnostics.Debug.WriteLine("[WebServer] " + result.ErrorMessage);
                return result;
            }

            if (shouldRun)
            {
                if (!isRunning)
                {
                    if (!server.Start(out string err))
                    {
                        result.ErrorMessage = err;
                        System.Diagnostics.Debug.WriteLine("WebServer start failed: " + err);
                    }
                }
                else if (targetPort != currentPort || credentialChanged || bindModeChanged || accessPolicyChanged)
                {
                    // ★ 端口变更 / **凭据变更**（含"凭据被清掉"）/ **监听范围变更** /
                    //   **访问边界变更**（白名单 / 可信代理）均触发重启
                    //   ⇒ 重启会撤销全部会话 / 票据 / WS 连接
                    server.Stop();
                    if (!server.Start(out string err))
                    {
                        result.ErrorMessage = err;
                        System.Diagnostics.Debug.WriteLine("WebServer restart failed: " + err);
                    }
                    else
                    {
                        result.Restarted = true;
                    }
                }
                // else：端口、凭据与监听范围都没变 ⇒ **不**重启（避免每次"应用设置"都断连）
            }
            else
            {
                // 如果需要关闭，且当前正在运行 -> 关闭
                if (isRunning)
                {
                    server.Stop();
                }
            }

            result.ServiceRunning = server.IsRunning;
            return result;
        }

        /// <summary>
        /// 构造"实际监听地址"的显示文本（契约 W11：设置界面必须显示**真实**监听地址与端口）。
        /// </summary>
        /// <param name="endpoint">
        /// **真实监听端点**（<c>LiteWebServer.CurrentListenEndpoint</c>）；null ⇒ 没有可显示的端点。
        /// </param>
        /// <param name="running">服务当前是否在运行。</param>
        /// <param name="configuredPort">配置里的端口（仅在**没有真实端点**时作为端口显示值）。</param>
        /// <param name="isChinese">界面文案用中文还是英文。</param>
        /// <remarks>
        /// ★ 事实来源**只有端点一个**：地址与端口都来自
        ///   <see cref="LiteWebServer.CurrentListenEndpoint"/>（真实绑定结果）。
        ///   以前界面把地址取自**配置草稿** <c>Settings.WebServerBindMode</c>、端口却取自运行态，
        ///   口径不一致 ⇒ "用户改了但还没点应用"时界面会按草稿显示：
        ///   LAN → 仅本机 时界面写着 127.0.0.1，而 socket 其实还绑在 0.0.0.0 上
        ///   ⇒ **对外暴露状态与界面显示相反**（安全向）。
        /// ★ 没有真实端点（未运行 / 运行中但端点不可得）⇒ 地址显示 "-"，
        ///   **不**拿配置草稿冒充事实。
        /// ★ 抽成纯函数是为了能脱离 WinForms 控件单测这条规则；
        ///   界面侧（<c>MainPanelPage.BuildListenAddressText</c>）只做取端点与转发的薄壳。
        /// ★ 可见性：**internal**（不是 public）—— 显示辅助不该变成新的公开开关；
        ///   测试程序集通过 <c>InternalsVisibleTo("LiteMonitor.Tests")</c> 访问它。
        /// </remarks>
        internal static string DescribeListenAddress(IPEndPoint? endpoint, bool running, int configuredPort, bool isChinese)
        {
            string state = running
                ? (isChinese ? "运行中" : "running")
                : (isChinese ? "未运行" : "not running");

            if (endpoint == null) return $"-:{configuredPort} ({state})";

            // ★ IPv6 地址必须加方括号：[::]:8080。
            //   局域网模式下服务绑的是 IPAddress.IPv6Any（DualMode，同时接受 IPv4 连接），
            //   不加括号会拼出 ":::8080" —— 用户一眼看过去像非法地址。
            //   IPv4 维持原样：127.0.0.1:8080。
            string host = endpoint.Address.AddressFamily == AddressFamily.InterNetworkV6
                ? "[" + endpoint.Address + "]"
                : endpoint.Address.ToString();

            return $"{host}:{endpoint.Port} ({state})";
        }

        // --- 内部辅助 ---
        private static void ReloadTaskbarWindows()
        {
            // [Fix] 使用 ToList() 创建副本，防止 ReloadLayout -> TooltipHelper -> Dispose 修改 OpenForms 集合导致枚举异常
            var targets = Application.OpenForms.OfType<TaskbarForm>().ToList();
            foreach (var tf in targets)
            {
                tf.ReloadLayout();
            }
        }
    }

    /// <summary>
    /// 网页服务设置的**应用结果**（供设置界面提示与回归测试断言）。
    /// </summary>
    /// <remarks>
    /// ★ 存在的意义：把"应用设置"对网页服务的影响变成**可断言的事实**，
    ///   而不是只有一行 <c>Debug.WriteLine</c>（R03）。
    /// </remarks>
    public sealed class WebServerApplyResult
    {
        /// <summary>应用完成后服务是否在运行。</summary>
        public bool ServiceRunning { get; set; }

        /// <summary>本次应用是否**重启**了服务（端口、凭据或监听范围变化）。</summary>
        public bool Restarted { get; set; }

        /// <summary>本次应用是否拒绝了「局域网模式 + 无有效凭据」（服务已被停止）。</summary>
        public bool RejectedLanWithoutPassword { get; set; }

        /// <summary>
        /// 本次应用是否拒绝了「配置了外部地址（反代）+ 无有效凭据」（服务已被停止）。
        /// </summary>
        /// <remarks>
        /// ★ [F02] 与 <see cref="RejectedLanWithoutPassword"/> **分开**：两条规则的触发条件不同
        ///   （外部暴露由「允许的外部地址」白名单决定，与监听范围无关），
        ///   混成一个标记会让设置界面无法区分"为什么被停"。
        /// </remarks>
        public bool RejectedExternalWithoutPassword { get; set; }

        /// <summary>失败 / 拒绝的原因（成功时为空串）。</summary>
        public string ErrorMessage { get; set; } = "";
    }
}
