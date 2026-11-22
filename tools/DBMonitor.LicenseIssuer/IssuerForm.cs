using DBMonitor.Licensing;

namespace DBMonitor.LicenseIssuer;

public sealed class IssuerForm : Form
{
    readonly IssuerKeyStore store;
    readonly TextBox customer = new() { Dock = DockStyle.Fill, MaxLength = 160 };
    readonly TextBox requestInfo = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, Height = 100, ScrollBars = ScrollBars.Vertical };
    readonly ComboBox type = new() { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList };
    readonly DateTimePicker starts = new() { Format = DateTimePickerFormat.Custom, CustomFormat = "yyyy-MM-dd HH:mm", Dock = DockStyle.Fill, Value = DateTime.Now.AddMinutes(-5) };
    readonly DateTimePicker ends = new() { Format = DateTimePickerFormat.Custom, CustomFormat = "yyyy-MM-dd HH:mm", Dock = DockStyle.Fill, Value = DateTime.Now.AddYears(1) };
    readonly DateTimePicker maintenance = new() { Format = DateTimePickerFormat.Custom, CustomFormat = "yyyy-MM-dd", Dock = DockStyle.Fill, Value = DateTime.Now.AddYears(1) };
    readonly NumericUpDown count = new() { Minimum = 1, Maximum = 200, Value = 10, Dock = DockStyle.Fill };
    readonly Label status = new() { Dock = DockStyle.Fill, AutoSize = true, Padding = new(4, 10, 4, 4), ForeColor = Color.FromArgb(0, 110, 102) };
    ActivationRequest? request;
    public IssuerForm(IssuerKeyStore store)
    {
        this.store = store; Text = "DB Monitor 离线授权生成工具 1.1.1 · 长虹佳华"; Font = new Font("Microsoft YaHei UI", 10); Width = 980; Height = 930; MinimumSize = new(850, 740); StartPosition = FormStartPosition.CenterScreen;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new(24), ColumnCount = 2, AutoScroll = true }; layout.ColumnStyles.Add(new(SizeType.Absolute, 180)); layout.ColumnStyles.Add(new(SizeType.Percent, 100)); Controls.Add(layout);
        void Row(string title, Control value) { var i = layout.RowCount++; layout.RowStyles.Add(new(SizeType.AutoSize)); layout.Controls.Add(new Label { Text = title, AutoSize = true, Padding = new(0, 8, 8, 8) }, 0, i); value.Margin = new(3, 6, 3, 6); layout.Controls.Add(value, 1, i); }
        Row("产品所有权", new Label { Text = ProductIdentity.Statement, AutoSize = true, MaximumSize = new(700, 0) });
        var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        Button Button(string text, Action action) { var b = new Button { Text = text, AutoSize = true, Padding = new(10, 5, 10, 5) }; b.Click += (_, _) => Safe(action, text); return b; }
        buttons.Controls.Add(Button("加载部署申请", OpenRequest)); buttons.Controls.Add(Button("导出签发公钥", ExportPublic)); Row("离线申请", buttons); Row("部署信息", requestInfo); Row("客户名称", customer);
        type.Items.AddRange(["订阅授权（有截止时间）", "永久授权（维护期单列）"]); type.SelectedIndex = 0; type.SelectedIndexChanged += (_, _) => ends.Enabled = type.SelectedIndex == 0;
        Row("许可类型", type); Row("生效时间", starts); Row("截止时间", ends); Row("升级维护截止", maintenance); Row("数据库实例额度", count);
        Row("功能范围", new Label { Text = "专业版：SQL Server 性能、Always On、告警与历史、通知。\n双 Agent、Listener 和同实例内多个数据库不重复占额度。", AutoSize = true });
        var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill }; actions.Controls.Add(Button("生成授权文件 .lic", Issue)); actions.Controls.Add(Button("加密备份签发密钥", Backup)); actions.Controls.Add(Button("恢复签发密钥", Restore)); Row("签发操作", actions);
        Row("密钥保管", new Label { Text = "本工具仅供产品方签发，不能交付给客户。私钥由当前 Windows 用户的 DPAPI 保护；请另做口令加密备份。只复制程序不包含私钥。", AutoSize = true, MaximumSize = new(570, 0) });
        Row("操作结果", status);
        Shown += (_, _) => Safe(() => { if (!store.Exists) { status.Text = "此电脑没有签发密钥。请恢复已有加密备份；新产品密钥由初始化流程创建。"; return; } status.Text = "签发密钥已就绪：" + store.Public().KeyId; });
    }
    void Safe(Action action, string operation = "检查签发密钥")
    {
        try { action(); status.ForeColor = Color.FromArgb(0, 110, 102); }
        catch (Exception e) {
            var log = IssuerFiles.LogError(store.DirectoryPath, operation, e);
            var message = e is LicenseException or ArgumentException or IssuerFileException or IOException ? e.Message : "操作失败（" + e.GetType().Name + "），请查看诊断日志。";
            status.Text = message; status.ForeColor = Color.Firebrick;
            MessageBox.Show(this, message + (log is null ? "\n\n诊断日志也未能写入，请检查本机目录权限。" : "\n\n诊断日志：\n" + log), operation, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }
    void OpenRequest()
    {
        using var dialog = new OpenFileDialog { Filter = "部署申请 (*.json)|*.json", Title = "选择从客户 Portal 导出的部署申请", RestoreDirectory = true, InitialDirectory = IssuerFiles.InitialDirectory() }; if (dialog.ShowDialog(this) != DialogResult.OK) return;
        if (new FileInfo(dialog.FileName).Length > LicenseFormat.MaxFileBytes) throw new ArgumentException("申请文件过大。");
        var candidate = LicenseFormat.Read<ActivationRequest>(File.ReadAllText(dialog.FileName)); LicenseFormat.VerifyRequest(candidate); request = candidate;
        requestInfo.Text = $"产品：DB Monitor\r\n部署 ID：{request.InstallationId}\r\n指纹：{request.InstallationKeyThumbprint}\r\n试用截止：{request.TrialEndsAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}"; status.Text = "部署申请签名已验证，请填写客户及授权范围。";
    }
    void Issue()
    {
        if (request is null) throw new ArgumentException("请先加载部署申请。"); if (string.IsNullOrWhiteSpace(customer.Text)) throw new ArgumentException("请填写客户名称。");
        using (var key = store.Load()) { }
        using var dialog = new SaveFileDialog { Filter = "DB Monitor 授权 (*.lic)|*.lic", FileName = "dbmonitor-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".lic", DefaultExt = "lic", AddExtension = true, CheckPathExists = true, RestoreDirectory = true, InitialDirectory = IssuerFiles.InitialDirectory() }; if (dialog.ShowDialog(this) != DialogResult.OK) return;
        var claims = store.Issue(request, customer.Text, type.SelectedIndex == 0 ? "subscription" : "perpetual", new DateTimeOffset(starts.Value).ToUniversalTime(), type.SelectedIndex == 0 ? new DateTimeOffset(ends.Value).ToUniversalTime() : null, new DateTimeOffset(maintenance.Value).ToUniversalTime(), (int)count.Value, dialog.FileName);
        status.Text = $"已生成：{dialog.FileName}\n许可编号：{claims.LicenseId}\n序号：{claims.LicenseSequence}；实例额度：{claims.MaxInstances}";
    }
    void ExportPublic() { using var d = new SaveFileDialog { Filter = "签发公钥 (*.json)|*.json", FileName = "issuer-public.json", RestoreDirectory = true, InitialDirectory = IssuerFiles.InitialDirectory(), CheckPathExists = true }; if (d.ShowDialog(this) == DialogResult.OK) { IssuerFiles.At("export_public_key", d.FileName, "无法保存签发公钥", () => File.WriteAllText(d.FileName, LicenseFormat.Write(store.Public()))); status.Text = "公钥已导出，公钥不具备签发能力。"; } }
    string? Password(bool confirm)
    {
        using var form = new Form { Text = confirm ? "设置备份口令" : "输入备份口令", Width = 450, Height = confirm ? 240 : 185, StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false };
        var first = new TextBox { UseSystemPasswordChar = true, Left = 20, Top = 40, Width = 390 }; var second = new TextBox { UseSystemPasswordChar = true, Left = 20, Top = 95, Width = 390 };
        form.Controls.Add(new Label { Text = "备份口令（至少 12 字符）", Left = 20, Top = 15, AutoSize = true }); form.Controls.Add(first);
        if (confirm) { form.Controls.Add(new Label { Text = "再次输入", Left = 20, Top = 72, AutoSize = true }); form.Controls.Add(second); }
        var ok = new Button { Text = "确定", Left = 310, Top = confirm ? 140 : 85, Width = 100 }; ok.Click += (_, _) => { if (first.Text.Length < 12 || confirm && first.Text != second.Text) { MessageBox.Show(form, "口令至少 12 字符，两次输入须一致。"); return; } form.DialogResult = DialogResult.OK; }; form.Controls.Add(ok); form.AcceptButton = ok;
        return form.ShowDialog(this) == DialogResult.OK ? first.Text : null;
    }
    void Backup() { var pass = Password(true); if (pass is null) return; using var d = new SaveFileDialog { Filter = "加密私钥备份 (*.pem)|*.pem", FileName = "dbmonitor-issuer-backup.pem", RestoreDirectory = true, InitialDirectory = IssuerFiles.InitialDirectory(), CheckPathExists = true }; if (d.ShowDialog(this) == DialogResult.OK) { store.ExportBackup(d.FileName, pass); status.Text = "已生成口令加密备份。请将口令与备份分开保管，不要交付客户。"; } }
    void Restore() { using var d = new OpenFileDialog { Filter = "加密私钥备份 (*.pem)|*.pem", RestoreDirectory = true, InitialDirectory = IssuerFiles.InitialDirectory() }; if (d.ShowDialog(this) != DialogResult.OK) return; var pass = Password(false); if (pass is null) return; store.RestoreBackup(d.FileName, pass); status.Text = "签发密钥已恢复：" + store.Public().KeyId; }
}
