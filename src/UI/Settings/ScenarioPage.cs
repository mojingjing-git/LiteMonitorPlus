using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using LiteMonitor.src.Core;
using LiteMonitor.src.Core.Scenarios;
using LiteMonitor.src.UI.Controls;

namespace LiteMonitor.src.UI.SettingsPage
{
    /// <summary>
    /// 场景管理页：列表、从当前创建、重命名、删除、差异预览与手动应用。
    /// 应用动作由 SettingsForm 注入，页面不直接改 live 设置。
    /// </summary>
    public sealed class ScenarioPage : SettingsPageBase, IThemeRefreshable
    {
        private readonly Panel _header;
        private readonly Label _titleLabel;
        private readonly Label _subtitleLabel;
        private readonly FlowLayoutPanel _toolbar;
        private readonly ListView _list;
        private readonly Label _status;
        private readonly LiteButton _apply;
        private readonly LiteButton _refresh;
        private readonly LiteButton _create;
        private readonly LiteButton _preview;
        private readonly LiteButton _rename;
        private readonly LiteButton _delete;
        private readonly ScenarioService _service = new();
        private bool _statusIsError;

        public Func<ScenarioProfile, string?>? ApplyHandler { get; set; }

        public void ReportApplication(string message, bool failed)
        {
            _statusIsError = failed;
            _status.Text = message;
            _status.ForeColor = failed ? UIColors.TextCrit : UIColors.TextSub;
        }

        public ScenarioPage()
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
                Text = LanguageManager.T("Menu.ScenarioSubtitle"),
                Dock = DockStyle.Top,
                AutoSize = true,
                Font = UIFonts.Regular(8.5F),
                ForeColor = UIColors.TextSub,
                BackColor = Color.Transparent,
                Padding = UIUtils.S(new Padding(0, 4, 0, 0)),
            };
            _titleLabel = new Label
            {
                Text = LanguageManager.T("Menu.ScenarioTitle"),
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

            _apply = MakeButton("Menu.ScenarioApplyNow", isPrimary: true);
            _create = MakeButton("Menu.ScenarioNew");
            _preview = MakeButton("Menu.ScenarioPreview");
            _rename = MakeButton("Menu.ScenarioRename");
            _delete = MakeButton("Menu.ScenarioDelete");
            _refresh = MakeButton("Menu.ScenarioRefresh");

            _apply.Click += (_, _) => ApplyProfile();
            _create.Click += (_, _) => CreateProfile();
            _preview.Click += (_, _) => PreviewProfile();
            _rename.Click += (_, _) => RenameProfile();
            _delete.Click += (_, _) => DeleteProfile();
            _refresh.Click += (_, _) => Reload();

            _toolbar.Controls.AddRange(new Control[] { _apply, _create, _preview, _rename, _delete, _refresh });

            _list = new ListView
            {
                Dock = DockStyle.Fill,
                View = View.Details,
                FullRowSelect = true,
                MultiSelect = false,
                HideSelection = false,
                BorderStyle = BorderStyle.FixedSingle,
                BackColor = UIColors.CardBg,
                ForeColor = UIColors.TextMain,
                Font = UIFonts.Regular(9F),
            };
            _list.Columns.Add(LanguageManager.T("Menu.ScenarioColName"), UIUtils.S(220));
            _list.Columns.Add(LanguageManager.T("Menu.ScenarioColAppearance"), UIUtils.S(200));
            _list.Columns.Add(LanguageManager.T("Menu.ScenarioColUpdated"), UIUtils.S(150));
            _list.SelectedIndexChanged += (_, _) => UpdateButtons();
            _list.DoubleClick += (_, _) => ApplyProfile();

            _status = new Label
            {
                Dock = DockStyle.Bottom,
                Height = UIUtils.S(26),
                TextAlign = ContentAlignment.MiddleLeft,
                Font = UIFonts.Regular(8.5F),
                ForeColor = UIColors.TextSub,
                BackColor = UIColors.MainBg,
            };

            Controls.Add(_list);
            Controls.Add(_status);
            Controls.Add(_toolbar);
            Controls.Add(_header);
            _list.BringToFront();
        }

        public void ApplyTheme()
        {
            BackColor = UIColors.MainBg;
            ForeColor = UIColors.TextMain;
            _header.BackColor = UIColors.MainBg;
            _titleLabel.ForeColor = UIColors.TextMain;
            _subtitleLabel.ForeColor = UIColors.TextSub;
            _toolbar.BackColor = UIColors.MainBg;
            _list.BackColor = UIColors.CardBg;
            _list.ForeColor = UIColors.TextMain;
            _status.BackColor = UIColors.MainBg;
            _status.ForeColor = _statusIsError ? UIColors.TextCrit : UIColors.TextSub;
            Invalidate(true);
        }

        public override void OnShow()
        {
            base.OnShow();
            SyncLocalizedTexts();
            Reload();
        }

        private static LiteButton MakeButton(string textKey, bool isPrimary = false)
        {
            string text = LanguageManager.T(textKey);
            var btn = new LiteButton(text, isPrimary);
            UpdateButtonWidth(btn);
            btn.Margin = UIUtils.S(new Padding(0, 0, 6, 4));
            return btn;
        }

        private static void UpdateButtonWidth(LiteButton btn)
        {
            int w = TextRenderer.MeasureText(btn.Text, btn.Font).Width + UIUtils.S(22);
            btn.Size = new Size(Math.Max(UIUtils.S(72), w), UIUtils.S(28));
        }

        private void SyncLocalizedTexts()
        {
            _titleLabel.Text = LanguageManager.T("Menu.ScenarioTitle");
            _subtitleLabel.Text = LanguageManager.T("Menu.ScenarioSubtitle");

            _apply.Text = LanguageManager.T("Menu.ScenarioApplyNow");
            _create.Text = LanguageManager.T("Menu.ScenarioNew");
            _preview.Text = LanguageManager.T("Menu.ScenarioPreview");
            _rename.Text = LanguageManager.T("Menu.ScenarioRename");
            _delete.Text = LanguageManager.T("Menu.ScenarioDelete");
            _refresh.Text = LanguageManager.T("Menu.ScenarioRefresh");
            foreach (var btn in new[] { _apply, _create, _preview, _rename, _delete, _refresh })
                UpdateButtonWidth(btn);

            if (_list.Columns.Count >= 3)
            {
                _list.Columns[0].Text = LanguageManager.T("Menu.ScenarioColName");
                _list.Columns[1].Text = LanguageManager.T("Menu.ScenarioColAppearance");
                _list.Columns[2].Text = LanguageManager.T("Menu.ScenarioColUpdated");
            }
        }

        private ScenarioProfile? Selected =>
            _list.SelectedItems.Count == 1 ? _list.SelectedItems[0].Tag as ScenarioProfile : null;

        private static string FormatAppearanceSummary(ScenarioProfile profile)
        {
            string skin = profile.Settings?.Skin ?? string.Empty;
            string mode = profile.Settings?.HorizontalMode == true
                ? LanguageManager.T("Menu.ScenarioModeHorizontal")
                : LanguageManager.T("Menu.ScenarioModeVertical");
            return string.IsNullOrWhiteSpace(skin) ? mode : $"{skin} · {mode}";
        }

        private void Reload()
        {
            var selectedId = Selected?.Id;
            _list.BeginUpdate();
            try
            {
                _list.Items.Clear();
                foreach (var profile in _service.List().OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase))
                {
                    var item = new ListViewItem(profile.Name) { Tag = profile };
                    item.SubItems.Add(FormatAppearanceSummary(profile));
                    item.SubItems.Add(profile.UpdatedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"));
                    _list.Items.Add(item);
                    if (string.Equals(selectedId, profile.Id, StringComparison.Ordinal))
                        item.Selected = true;
                }
            }
            finally
            {
                _list.EndUpdate();
            }

            _statusIsError = !string.IsNullOrEmpty(_service.Store.LastLoadWarning);
            _status.Text = _service.Store.LastLoadWarning
                ?? string.Format(LanguageManager.T("Menu.ScenarioCount"), _list.Items.Count);
            _status.ForeColor = _statusIsError ? UIColors.TextWarn : UIColors.TextSub;
            UpdateButtons();
        }

        private void UpdateButtons()
        {
            bool has = Selected != null;
            _apply.Enabled = has && ApplyHandler != null;
            _preview.Enabled = has;
            _rename.Enabled = has;
            _delete.Enabled = has;
        }

        private void CreateProfile()
        {
            string? name = PromptName(LanguageManager.T("Menu.ScenarioPromptNew"), LanguageManager.T("Menu.ScenarioColName"));
            if (name == null) return;
            var result = _service.CreateFromCurrent(name, Config);
            if (!result.Success) { ShowError(result.Error); return; }
            Reload();
            ReportApplication(string.Format(LanguageManager.T("Menu.ScenarioCreated"), result.Profile!.Name), failed: false);
        }

        private void RenameProfile()
        {
            var profile = Selected;
            if (profile == null) return;
            string? name = PromptName(LanguageManager.T("Menu.ScenarioPromptRename"), profile.Name);
            if (name == null) return;
            var result = _service.Rename(profile, name);
            if (!result.Success) { ShowError(result.Error); return; }
            Reload();
        }

        private void DeleteProfile()
        {
            var profile = Selected;
            if (profile == null) return;
            if (MessageBox.Show(this,
                    string.Format(LanguageManager.T("Menu.ScenarioDeleteConfirm"), profile.Name),
                    LanguageManager.T("Menu.ScenarioConfirmTitle"),
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;
            var result = _service.Delete(profile);
            if (!result.Success) { ShowError(result.Error); return; }
            Reload();
        }

        private void PreviewProfile()
        {
            var profile = Selected;
            if (profile == null) return;
            var preflight = ScenarioPreflight.Inspect(profile, Config, ThemeExists);
            if (!preflight.CanApply)
            {
                ShowError(LanguageManager.T("Menu.ScenarioCannotApply") + "\n" +
                          string.Join("\n", preflight.BlockingIssues.Select(i => i.Code + ": " + i.Message)));
                return;
            }

            string text = preflight.Changes.Count == 0
                ? LanguageManager.T("Menu.ScenarioNoChanges")
                : string.Join("\n", preflight.Changes.Select(c => $"{c.Field}: {c.CurrentValue} → {c.TargetValue}"));
            MessageBox.Show(this, text, LanguageManager.T("Menu.ScenarioPreviewTitle"), MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void ApplyProfile()
        {
            var profile = Selected;
            if (profile == null || ApplyHandler == null) return;
            string? error = ApplyHandler(profile);
            if (IsDisposed) return;
            if (error == null)
            {
                Reload();
                ReportApplication(string.Format(LanguageManager.T("Menu.ScenarioApplied"), profile.Name), failed: false);
            }
            else
            {
                ShowError(error);
            }
        }

        private static bool ThemeExists(string name)
            => !string.IsNullOrWhiteSpace(name) && ThemeManager.IsGpuTheme(name);

        private void ShowError(string? message)
            => MessageBox.Show(this, message ?? LanguageManager.T("Menu.ScenarioOpFailed"),
                LanguageManager.T("Menu.ScenarioTitle"), MessageBoxButtons.OK, MessageBoxIcon.Warning);

        private string? PromptName(string title, string initial)
        {
            using var dialog = new Form
            {
                Text = title,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                StartPosition = FormStartPosition.CenterParent,
                MinimizeBox = false,
                MaximizeBox = false,
                ClientSize = new Size(UIUtils.S(360), UIUtils.S(120)),
                ShowInTaskbar = false,
                BackColor = UIColors.MainBg,
                ForeColor = UIColors.TextMain,
                Font = UIFonts.Regular(9F),
            };
            var label = new Label
            {
                Text = LanguageManager.T("Menu.ScenarioColName"),
                Left = UIUtils.S(12),
                Top = UIUtils.S(16),
                Width = UIUtils.S(64),
                ForeColor = UIColors.TextMain,
                BackColor = Color.Transparent,
            };
            var text = new TextBox
            {
                Left = UIUtils.S(80),
                Top = UIUtils.S(12),
                Width = UIUtils.S(264),
                Text = initial,
                BackColor = UIColors.InputBg,
                ForeColor = UIColors.InputText,
                BorderStyle = BorderStyle.FixedSingle,
            };
            var ok = new LiteButton(LanguageManager.T("Menu.OK"), p: true)
            {
                DialogResult = DialogResult.OK,
                Left = UIUtils.S(184),
                Top = UIUtils.S(62),
                Size = new Size(UIUtils.S(76), UIUtils.S(28)),
            };
            var cancel = new LiteButton(LanguageManager.T("Menu.Cancel"))
            {
                DialogResult = DialogResult.Cancel,
                Left = UIUtils.S(268),
                Top = UIUtils.S(62),
                Size = new Size(UIUtils.S(76), UIUtils.S(28)),
            };
            dialog.Controls.AddRange(new Control[] { label, text, ok, cancel });
            dialog.AcceptButton = ok;
            dialog.CancelButton = cancel;
            return dialog.ShowDialog(this) == DialogResult.OK && !string.IsNullOrWhiteSpace(text.Text)
                ? text.Text.Trim()
                : null;
        }
    }
}
