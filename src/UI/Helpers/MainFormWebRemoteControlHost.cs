using System;
using System.Collections.Generic;
using System.Linq;
using LiteMonitor.src.Core;
using LiteMonitor.src.Core.Actions;
using LiteMonitor.src.Core.Scenarios;
using LiteMonitor.WebServer;

namespace LiteMonitor.UI.Helpers
{
    /// <summary>
    /// 网页远程控制主窗体适配层：仅在 <c>Settings.WebServerRemoteControlEnabled</c> 开启时响应，
    /// 严格按本机已安装主题与情景库白名单校验，并安全切回 WinForms UI 线程执行。
    /// </summary>
    internal sealed class MainFormWebRemoteControlHost : IWebRemoteControlHost
    {
        private readonly MainForm _mainForm;
        private readonly Settings _cfg;
        private readonly UIController _ui;

        public MainFormWebRemoteControlHost(MainForm mainForm, Settings cfg, UIController ui)
        {
            _mainForm = mainForm ?? throw new ArgumentNullException(nameof(mainForm));
            _cfg = cfg ?? throw new ArgumentNullException(nameof(cfg));
            _ui = ui ?? throw new ArgumentNullException(nameof(ui));
        }

        public string GetCurrentTheme() => _cfg.Skin ?? "";

        public IReadOnlyList<string> GetAvailableThemes()
        {
            try
            {
                return ThemeManager.GetAvailableThemes()
                    .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
            }
            catch
            {
                return Array.Empty<string>();
            }
        }

        public IReadOnlyList<(string Id, string Name)> GetAvailableScenarios()
        {
            try
            {
                return new ScenarioProfileStore()
                    .LoadAll()
                    .Select(p => (p.Id, string.IsNullOrWhiteSpace(p.Name) ? p.Id : p.Name))
                    .ToArray();
            }
            catch
            {
                return Array.Empty<(string, string)>();
            }
        }

        public bool TrySwitchTheme(string themeName, out string? error)
        {
            error = null;
            if (!_cfg.WebServerRemoteControlEnabled)
            {
                error = "网页远程控制未启用。";
                return false;
            }

            IReadOnlyList<string> allowed = GetAvailableThemes();
            string? canonical = allowed.FirstOrDefault(t => string.Equals(t, themeName, StringComparison.OrdinalIgnoreCase));
            if (canonical is null)
            {
                error = "目标主题不在允许列表内。";
                return false;
            }

            return ExecuteOnUiThread(() =>
            {
                _cfg.Skin = canonical;
                _cfg.Save();
                AppActions.ApplyThemeAndLayout(_cfg, _ui, _mainForm);
            }, out error);
        }

        public bool TrySwitchScenario(string scenarioId, out string? error)
        {
            error = null;
            if (!_cfg.WebServerRemoteControlEnabled)
            {
                error = "网页远程控制未启用。";
                return false;
            }

            ScenarioProfile? profile;
            try
            {
                profile = new ScenarioProfileStore()
                    .LoadAll()
                    .FirstOrDefault(p => string.Equals(p.Id, scenarioId, StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }

            if (profile is null)
            {
                error = "目标情景不在允许列表内。";
                return false;
            }

            return ExecuteOnUiThread(() =>
            {
                var service = new ScenarioService(
                    applyModules: (live, candidate) =>
                    {
                        Settings before = live.CloneForDiff();
                        SettingsChanger.Merge(live, candidate);
                        return AppActions.ApplySettingsSelectivelyWithResults(before, live, _mainForm, _ui, applyAutoStart: false);
                    });
                ScenarioApplyOutcome outcome = service.Apply(profile, _cfg);
                if (outcome.Operation.OverallStatus != LiteMonitor.Core.Actions.Services.ApplyOperationStatus.Applied)
                {
                    throw new InvalidOperationException(outcome.Operation.FailureCode ?? "情景切换失败。");
                }
            }, out error);
        }

        private bool ExecuteOnUiThread(Action action, out string? error)
        {
            error = null;
            if (_mainForm.IsDisposed || _mainForm.IsClosing)
            {
                error = "主窗口不可用。";
                return false;
            }

            try
            {
                if (_mainForm.InvokeRequired)
                {
                    Exception? captured = null;
                    _mainForm.Invoke(new Action(() =>
                    {
                        try { action(); }
                        catch (Exception ex) { captured = ex; }
                    }));
                    if (captured != null)
                    {
                        error = captured.Message;
                        return false;
                    }
                }
                else
                {
                    action();
                }
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }
    }
}
