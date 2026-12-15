using System;
using System.Drawing;
using System.Windows.Forms;

internal class VaultDialog : SoftWindow
{
    protected VaultDialog(string title, int width, int height)
    {
        Text = title;
        SetContentSize(width, height);
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        var header = new Panel { Bounds = new Rectangle(1, 1, width - 2, 57), BackColor = Theme.Sidebar };
        var heading = Theme.Label(title, 24, 18, width - 95, 36, Theme.Subheading, Theme.Ink);
        header.Controls.Add(heading);
        TextChanged += delegate { heading.Text = Text; };
        header.Controls.Add(new Panel { Bounds = new Rectangle(0, 56, header.Width, 1), BackColor = Theme.Line });
        AddEdgePanel(header);
        MakeDraggable(header);
        MakeDraggable(heading);
        AddWindowButtons(false, parent: header);
        KeyPreview = true;
        KeyDown += delegate(object sender, KeyEventArgs args)
        {
            if (args.KeyCode != Keys.Escape) return;
            args.SuppressKeyPress = true;
            DialogResult = DialogResult.Cancel;
        };
    }

    protected TextBox Field(string label, int x, int y, int width, int max, bool masked = false, string value = "")
    {
        Controls.Add(Theme.Label(label, x, y, width, 24, Theme.Body, Theme.Muted));
        return Theme.TextField(this, new Rectangle(x, y + 26, width, 34), label, max, masked, value);
    }

    protected SoftButton Action(string title, int x, int y, int width, bool primary, Action click)
    {
        var button = new SoftButton(title, primary) { Bounds = new Rectangle(x, y, width, 38) };
        button.Click += delegate { click(); };
        Controls.Add(button);
        return button;
    }

}

internal sealed class NoticeDialog : VaultDialog
{
    private NoticeDialog(string title, string message) : base(title, 460, 220)
    {
        StartPosition = FormStartPosition.CenterScreen;
        var explanation = Theme.Label(message, 24, 67, 412, 91, Theme.Body, Theme.Ink);
        explanation.AutoEllipsis = true;
        Controls.Add(explanation);
        AcceptButton = Action("知道了", 329, 164, 107, true, () => DialogResult = DialogResult.OK);
    }

    internal static void ShowMessage(string title, string message)
    {
        using (var dialog = new NoticeDialog(title, message)) dialog.ShowDialog();
    }
}

internal sealed class ConfirmDialog : VaultDialog
{
    private ConfirmDialog(string title, string question, bool destructive) : base(title, 435, 185)
    {
        Controls.Add(Theme.Label(question, 24, 61, 387, 55, Theme.Body, Theme.Muted));
        var cancel = Action("取消", 217, 124, 90, false, () => DialogResult = DialogResult.Cancel);
        var confirm = Action(destructive ? "删除" : "确认", 319, 124, 92, true, () => DialogResult = DialogResult.OK);
        confirm.Destructive = destructive;
        CancelButton = cancel;
    }

    internal static bool Ask(Form owner, string title, string question, bool destructive = false)
    {
        using (var dialog = new ConfirmDialog(title, question, destructive))
            return dialog.ShowDialog(owner) == DialogResult.OK;
    }
}

internal sealed class AppVerificationDialog : VaultDialog
{
    internal AppVerificationDialog(string application, string path) : base("确认应用", 498, 326)
    {
        var explanation = Theme.Label("「" + application + "」的程序文件已更改，请核对安装位置。",
            24, 70, 450, 64, Theme.Body, Theme.Ink);
        explanation.AutoEllipsis = true;
        Controls.Add(explanation);
        Controls.Add(Theme.Label("应用安装位置", 24, 142, 450, 22, Theme.Small, Theme.Muted));
        var location = Theme.TextField(this, new Rectangle(24, 167, 450, 72), "应用安装位置", 2048, value: path);
        location.Multiline = true;
        location.ReadOnly = true;
        location.Bounds = new Rectangle(11, 6, 428, 60);
        var cancel = Action("取消", 252, 265, 102, false, () => DialogResult = DialogResult.Cancel);
        Action("更新验证", 366, 265, 108, true, () => DialogResult = DialogResult.OK);
        CancelButton = cancel;
        ActiveControl = cancel;
    }
}

internal sealed class GeneratorDialog : VaultDialog
{
    private readonly TextBox password;
    private readonly TextBox length;
    private readonly SoftCheckBox symbols;
    private readonly Label status;
    internal string Value { get; private set; }

    internal GeneratorDialog() : base("随机密码", 475, 269)
    {
        password = Field("新密码", 24, 65, 427, 96);
        password.ReadOnly = true;
        Controls.Add(Theme.Label("长度", 24, 137, 41, 36, Theme.Body, Theme.Muted));
        var fewer = Action("−", 65, 136, 32, false, () => ChangeLength(-1));
        fewer.AccessibleName = "减少密码长度";
        length = Theme.TextField(this, new Rectangle(100, 138, 50, 34), "密码长度", 2, value: "24");
        length.TextAlign = HorizontalAlignment.Center;
        var more = Action("+", 153, 136, 32, false, () => ChangeLength(1));
        more.AccessibleName = "增加密码长度";
        length.KeyDown += delegate(object sender, KeyEventArgs args)
        {
            if (args.KeyCode != Keys.Up && args.KeyCode != Keys.Down) return;
            args.SuppressKeyPress = true;
            ChangeLength(args.KeyCode == Keys.Up ? 1 : -1);
        };
        symbols = new SoftCheckBox("包含符号") { Bounds = new Rectangle(201, 140, 115, 29), Checked = true };
        Controls.Add(symbols);
        Action("重新生成", 328, 135, 123, false, Generate);
        Action("保存为账号", 24, 201, 130, true, Finish);
        status = Theme.Label("", 171, 201, 280, 38, Theme.Small, Theme.Muted);
        Controls.Add(status);
        Generate();
    }

    private void ChangeLength(int step)
    {
        int current;
        if (!int.TryParse(length.Text, out current)) current = 24;
        length.Text = Math.Min(96, Math.Max(12, current + step)).ToString();
        status.Text = "";
    }

    private void Generate()
    {
        int count;
        if (!int.TryParse(length.Text, out count) || count < 12 || count > 96)
        {
            status.Text = "密码长度为 12–96 个字符";
            length.Focus();
            length.SelectAll();
            return;
        }
        password.Text = Passwords.Generate(count, symbols.Checked);
        status.Text = "";
    }

    private void Finish()
    {
        Value = password.Text;
        password.Clear();
        DialogResult = DialogResult.OK;
    }
}
