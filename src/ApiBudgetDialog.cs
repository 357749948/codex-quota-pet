using System;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;

namespace CodexQuotaPet
{
    internal sealed class ApiBudgetDialog : Window
    {
        private enum CheckAction { Keep, RecordBalance, ConfirmGrant, Clear }

        internal ApiBudgetSettings Saved { get; private set; }
        private readonly ApiBudgetSettings previous;
        private readonly StackPanel fields = new StackPanel { Margin = new Thickness(18) };
        private readonly TextBox grant = new TextBox();
        private readonly TextBox day = new TextBox();
        private readonly ComboBox checkAction = new ComboBox();
        private readonly TextBox dashboardBalance = new TextBox();
        private readonly PasswordBox key = new PasswordBox { MaxLength = 2048 };
        private readonly CheckBox forget = new CheckBox { Content = "移除已保存的密钥", Margin = new Thickness(0, 8, 0, 0) };
        private readonly TextBlock error = new TextBlock { TextWrapping = TextWrapping.Wrap };

        internal ApiBudgetDialog(ApiBudgetSettings current)
        {
            previous = current;
            Title = "设置 API 额度";
            Width = 440; SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Content = fields;
            fields.Children.Add(new TextBlock { Text = "从账单总览记录实际余额，或确认本期赠额到账后按消费估算。每期重新核对。", TextWrapping = TextWrapping.Wrap });
            var openBilling = new Button { Content = "打开 OpenAI 账单总览", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0) };
            openBilling.Click += delegate
            {
                try { Process.Start(new ProcessStartInfo("https://platform.openai.com/settings/organization/billing/overview") { UseShellExecute = true }); }
                catch (Exception) { error.Text = "无法打开浏览器。"; }
            };
            fields.Children.Add(openBilling);
            grant.Text = current == null ? "" : current.MonthlyUsd.ToString("0.##", CultureInfo.InvariantCulture);
            day.Text = current == null ? "" : current.RenewalDayUtc.ToString(CultureInfo.InvariantCulture);
            AddField("每期发放金额（美元）", grant);
            AddField("每月发放日（1–31，按 UTC 日统计）", day);
            bool hasKey = current != null && !String.IsNullOrEmpty(current.ProtectedKey);
            AddField(hasKey ? "更换组织 Admin Key（留空保留）" : "组织 Admin Key（用于消费估算）", key);
            if (hasKey) fields.Children.Add(forget);
            checkAction.Items.Add("保留现有核对状态");
            checkAction.Items.Add("记录账单实际余额");
            checkAction.Items.Add("已确认本期赠额到账，启用消费估算");
            checkAction.Items.Add("清除本期核对");
            AddField("本期额度", checkAction);
            var balanceLabel = AddField("账单实际余额（美元）", dashboardBalance);
            checkAction.SelectionChanged += delegate
            {
                var visibility = (CheckAction)checkAction.SelectedIndex == CheckAction.RecordBalance
                    ? Visibility.Visible : Visibility.Collapsed;
                balanceLabel.Visibility = dashboardBalance.Visibility = visibility;
            };
            checkAction.SelectedIndex = (int)CheckAction.Keep;
            fields.Children.Add(error);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
            var cancel = new Button { Content = "取消", IsCancel = true, MinWidth = 72 };
            var save = new Button { Content = "保存", IsDefault = true, MinWidth = 72, Margin = new Thickness(8, 0, 0, 0) };
            save.Click += delegate { Save(); };
            buttons.Children.Add(cancel); buttons.Children.Add(save); fields.Children.Add(buttons);
        }

        private Label AddField(string caption, Control edit)
        {
            var label = new Label { Content = caption, Target = edit, Padding = new Thickness(0, 10, 0, 3) };
            fields.Children.Add(label);
            fields.Children.Add(edit);
            return label;
        }

        private void Save()
        {
            decimal amount;
            int renewalDay;
            if (!Decimal.TryParse(grant.Text.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out amount) ||
                amount <= 0 || amount > 1000000000m || amount != Decimal.Round(amount, 2) ||
                !Int32.TryParse(day.Text, out renewalDay) || renewalDay < 1 || renewalDay > 31)
            { error.Text = "请输入有效的美元金额（最多两位小数）和 1–31 之间的发放日。"; return; }
            string newKey = key.Password.Trim();
            bool retainKey = previous != null && forget.IsChecked != true && newKey.Length == 0;
            var action = (CheckAction)checkAction.SelectedIndex;
            if (action == CheckAction.ConfirmGrant && newKey.Length == 0 &&
                (!retainKey || String.IsNullOrEmpty(previous.ProtectedKey)))
            { error.Text = "消费估算需要发放赠额的 API 组织的 Admin Key。"; key.Focus(); return; }
            if (newKey.Length > 0 && forget.IsChecked == true)
            { error.Text = "要更换密钥，请取消勾选“移除已保存的密钥”。"; return; }
            if (newKey.Length > 0 && (!newKey.StartsWith("sk-admin-", StringComparison.Ordinal) ||
                newKey.Contains("...") || newKey.Contains("…") || newKey.IndexOfAny(new char[] { '\r', '\n', '\t', ' ' }) >= 0))
            { error.Text = "请使用组织 Admin keys 页创建时显示的完整 sk-admin- 密钥。列表里的缩略值和项目密钥均不可用。"; key.Focus(); return; }
            decimal recordedBalance = 0m;
            if (action == CheckAction.RecordBalance && (
                !Decimal.TryParse(dashboardBalance.Text.Trim(), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out recordedBalance) || !ApiBudgetSettings.ValidDashboardBalance(recordedBalance)))
            { error.Text = "请输入账单页金额的数字部分，最多两位小数。"; dashboardBalance.Focus(); return; }
            try
            {
                var settings = new ApiBudgetSettings { MonthlyUsd = amount, RenewalDayUtc = renewalDay };
                if (newKey.Length > 0) settings.ProtectedKey = ApiBudgetSettings.ProtectKey(newKey);
                else if (retainKey) settings.ProtectedKey = previous.ProtectedKey;
                if (action == CheckAction.RecordBalance || action == CheckAction.ConfirmGrant)
                {
                    settings.CheckedAtUnix = ApiCosts.Unix(DateTime.UtcNow);
                    if (action == CheckAction.RecordBalance) settings.CheckedBalanceUsd = recordedBalance;
                }
                else if (action == CheckAction.Keep && retainKey && amount == previous.MonthlyUsd && renewalDay == previous.RenewalDayUtc)
                {
                    settings.CheckedAtUnix = previous.CheckedAtUnix;
                    settings.CheckedBalanceUsd = previous.CheckedBalanceUsd;
                }
                settings.Save();
                Saved = settings;
                key.Clear();
                DialogResult = true;
            }
            catch (Exception) { error.Text = "无法保存本机设置，请检查当前用户的数据目录。"; }
        }
    }
}
