using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;

namespace CodexQuotaPet
{
    internal sealed class ApiBudgetDialog : Window
    {
        internal ApiBudgetSettings Saved { get; private set; }
        private readonly ApiBudgetSettings previous;
        private readonly StackPanel fields = new StackPanel { Margin = new Thickness(18) };
        private readonly TextBox grant = new TextBox();
        private readonly TextBox day = new TextBox();
        private readonly PasswordBox key = new PasswordBox { MaxLength = 2048 };
        private readonly CheckBox forget = new CheckBox { Content = "移除已保存的密钥", Margin = new Thickness(0, 8, 0, 0) };
        private readonly TextBlock error = new TextBlock { TextWrapping = TextWrapping.Wrap };

        internal ApiBudgetDialog(ApiBudgetSettings current)
        {
            previous = current;
            Title = "设置 API 额度";
            Width = 410; SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Content = fields;
            fields.Children.Add(new TextBlock { Text = "填写发放 API 额度的组织信息。宠物会从每期金额中扣除该组织本期的美元消费。", TextWrapping = TextWrapping.Wrap });
            grant.Text = current == null ? "" : current.MonthlyUsd.ToString("0.##", CultureInfo.InvariantCulture);
            day.Text = current == null ? "" : current.RenewalDayUtc.ToString(CultureInfo.InvariantCulture);
            AddField("每期发放金额（美元）", grant);
            AddField("每月发放日（1–31，按 UTC 日统计）", day);
            bool hasKey = current != null && !String.IsNullOrEmpty(current.ProtectedKey);
            AddField(hasKey ? "更换组织 Admin Key（留空保留）" : "组织 Admin Key（读取 API 消费）", key);
            if (hasKey) fields.Children.Add(forget);
            fields.Children.Add(new TextBlock { Text = "密钥由当前 Windows 用户加密保存，仅发送到 api.openai.com 查询组织成本。", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) });
            fields.Children.Add(error);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
            var cancel = new Button { Content = "取消", IsCancel = true, MinWidth = 72 };
            var save = new Button { Content = "保存", IsDefault = true, MinWidth = 72, Margin = new Thickness(8, 0, 0, 0) };
            save.Click += delegate { Save(); };
            buttons.Children.Add(cancel); buttons.Children.Add(save); fields.Children.Add(buttons);
        }

        private void AddField(string caption, Control edit)
        {
            fields.Children.Add(new Label { Content = caption, Target = edit, Padding = new Thickness(0, 10, 0, 3) });
            fields.Children.Add(edit);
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
            if (newKey.Length == 0 && (previous == null || String.IsNullOrEmpty(previous.ProtectedKey)))
            { error.Text = "请粘贴创建时显示的完整 Admin Key。"; key.Focus(); return; }
            if (newKey.Length > 0 && forget.IsChecked == true)
            { error.Text = "要更换密钥，请取消勾选“移除已保存的密钥”。"; return; }
            if (newKey.Length > 0 && (!newKey.StartsWith("sk-admin-", StringComparison.Ordinal) ||
                newKey.Contains("...") || newKey.Contains("…") || newKey.IndexOfAny(new char[] { '\r', '\n', '\t', ' ' }) >= 0))
            { error.Text = "请使用组织 Admin keys 页创建时显示的完整 sk-admin- 密钥。列表里的缩略值和项目密钥均不可用。"; key.Focus(); return; }
            try
            {
                var settings = new ApiBudgetSettings { MonthlyUsd = amount, RenewalDayUtc = renewalDay };
                if (newKey.Length > 0) settings.ProtectedKey = ApiBudgetSettings.ProtectKey(newKey);
                else if (previous != null && forget.IsChecked != true)
                    settings.ProtectedKey = previous.ProtectedKey;
                settings.Save();
                Saved = settings;
                key.Clear();
                DialogResult = true;
            }
            catch (Exception) { error.Text = "无法保存本机设置，请检查当前用户的数据目录。"; }
        }
    }
}
