using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CancellationTokenSource = System.Threading.CancellationTokenSource;
using System.Windows.Forms;

internal sealed class BackupDialog : VaultDialog
{
    private enum Mode { Export, Import, Send, Receive }
    private const int WidthOfPage = 486;
    private readonly VaultSession session;
    private readonly Panel rail;
    private readonly List<SoftButton> tabs = new List<SoftButton>();
    private readonly string defaultFolder;
    private readonly Func<LanDiscovery> networkFactory;
    private CancellationTokenSource operation;
    private Panel page;
    private Label transferStatus;
    private Label feedback;
    private bool closed;
    private List<VaultEntry> pending;
    internal BackupDialog(VaultSession session, Func<LanDiscovery> networks = null) : base("加密备份", 720, 434)
    {
        this.session = session;
        defaultFolder = BackupLocation.DefaultFolder();
        networkFactory = networks ?? (() => new LanDiscovery());
        rail = new Panel { Bounds = new Rectangle(1, 58, 177, 375), BackColor = Theme.Sidebar };
        Controls.Add(rail);
        rail.Controls.Add(new Panel { Bounds = new Rectangle(176, 0, 1, rail.Height), BackColor = Theme.Line });
        rail.Controls.Add(Theme.Label("本地文件", 22, 22, 140, 26, Theme.Body, Theme.Muted));
        Tab("导出备份", "export", 55, Mode.Export);
        Tab("导入备份", "backup", 101, Mode.Import);
        rail.Controls.Add(new Panel { Bounds = new Rectangle(22, 166, 131, 1), BackColor = Theme.Line });
        rail.Controls.Add(Theme.Label("局域网传输", 22, 189, 143, 26, Theme.Body, Theme.Muted));
        Tab("发送到其他设备", "send", 222, Mode.Send);
        Tab("从其他设备接收", "receive", 268, Mode.Receive);
        FormClosed += delegate { Stop(); };
        Navigate(Mode.Export);
    }

    private void Tab(string label, string icon, int y, Mode target)
    {
        var button = new SoftButton(label) { Bounds = new Rectangle(10, y, 156, 41),
            LeadingIcon = icon, Navigation = true, TabIndex = tabs.Count };
        button.Click += delegate { if (rail.Enabled && !button.Current) Navigate(target); };
        tabs.Add(button);
        rail.Controls.Add(button);
    }

    private void Stop()
    {
        if (closed) return;
        closed = true;
        CancelNetwork();
        ForgetPreview();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !IsDisposed)
        {
            Stop();
        }
        base.Dispose(disposing);
    }

    private void ForgetPreview()
    {
        if (pending != null) pending.Clear();
        pending = null;
    }

    private void Navigate(Mode target, string path = null)
    {
        if (closed) return;
        CancelNetwork();
        ForgetPreview();
        for (int index = 0; index < tabs.Count; index++)
            tabs[index].Current = index == (int)target;
        switch (target)
        {
            case Mode.Export: ExportPage(BackupLocation.Suggest(defaultFolder)); break;
            case Mode.Import: ImportPage(path); break;
            case Mode.Send: SendPage(); break;
            case Mode.Receive: ReceivePage(BackupLocation.Suggest(defaultFolder)); break;
        }
    }

    // Build each step offscreen, then swap the whole page in one layout pass.
    private void BeginPage(string title, bool busy = false)
    {
        AcceptButton = null;
        rail.Enabled = !busy;
        page = new Panel { Bounds = new Rectangle(206, 80, WidthOfPage, 330), BackColor = Theme.Surface };
        transferStatus = LabelAt(title, 0, 0, WidthOfPage, 36, Theme.Subheading, Theme.Ink);
        feedback = LabelAt("", 0, 214, WidthOfPage, 45, Theme.Body, Theme.Danger);
        feedback.AutoEllipsis = true;
        page.Controls.Add(new Panel { Bounds = new Rectangle(0, 267, WidthOfPage, 1), BackColor = Theme.Line });
    }

    private void Present(Control focus = null)
    {
        SuspendLayout();
        var old = Controls.Find("BackupStep", false).FirstOrDefault();
        page.Name = "BackupStep";
        if (IsHandleCreated)
        {
            float scale = ClientSize.Width / 720f;
            if (Math.Abs(scale - 1f) > 0.01f) page.Scale(new SizeF(scale, scale));
        }
        Controls.Add(page);
        if (old != null) old.Dispose();
        ResumeLayout(true);
        if (focus != null && Visible) focus.Focus();
    }

    private Label LabelAt(string text, int x, int y, int width, int height, Font font, Color color)
    {
        var label = Theme.Label(text, x, y, width, height, font, color);
        page.Controls.Add(label);
        return label;
    }

    private void Caption(string text, int top)
    {
        LabelAt(text, 0, top, WidthOfPage, 25, Theme.BodyBold, Theme.Ink);
    }

    private SoftButton ButtonAt(string title, int x, int y, int width, Action action, bool primary = false)
    {
        var button = new SoftButton(title, primary)
        {
            Bounds = new Rectangle(x, y, width, 40)
        };
        button.Click += delegate { if (!closed && button.Parent == page) action(); };
        page.Controls.Add(button);
        return button;
    }

    private SoftButton Next(string title, Action action)
    {
        var button = ButtonAt(title, WidthOfPage - 154, 289, 154, action, true);
        AcceptButton = button;
        return button;
    }

    private SoftButton Other(string title, Action action)
    {
        return ButtonAt(title, WidthOfPage - 292, 289, 126, action);
    }

    private void Summary(string label, string value, int top)
    {
        var line = LabelAt(label, 0, top, 114, 50, Theme.Body, Theme.Muted);
        line.AutoEllipsis = true;
        var result = LabelAt(value, 118, top + 12, WidthOfPage - 118, 26, Theme.BodyBold, Theme.Ink);
        result.TextAlign = ContentAlignment.MiddleRight;
        result.AutoEllipsis = true;
        page.Controls.Add(new Panel { Bounds = new Rectangle(0, top + 50, WidthOfPage, 1), BackColor = Theme.Line });
    }

    private void Contents()
    {
        Summary("本机密码库", "全部 " + session.Entries.Count + " 个账号", 54);
    }

    private void Error(string message)
    {
        feedback.ForeColor = Theme.Danger;
        feedback.Text = message;
    }

    private void Info(string message)
    {
        feedback.ForeColor = Theme.Accent;
        feedback.Text = message;
    }

    private void FileChoice(string path, int top, bool save, Action<string> selected)
    {
        string name = save ? "保存位置" : "备份文件";
        Caption(name, top);
        Action browse = () =>
        {
            bool restart = operation != null;
            if (restart) CancelNetwork();
            string suggested = save ? (path == null ? "KeyLib-" + DateTime.Now.ToString("yyyy-MM-dd-HHmmss") + ".softvault"
                : Path.GetFileName(path)) : null;
            using (var picker = new BackupFilePicker(suggested, session.IsPrimaryPath,
                path == null ? defaultFolder : Path.GetDirectoryName(path)))
            {
                var result = picker.ShowDialog(this);
                if (closed) return;
                if (result == DialogResult.OK) selected(picker.SelectedPath);
                else if (restart) selected(path);
            }
        };
        if (path == null)
        {
            var choose = ButtonAt(save ? "选择保存位置" : "选择备份文件", 0, top + 30, WidthOfPage, browse);
            choose.LeadingIcon = "folder";
            choose.Navigation = true;
            choose.Current = true;
        }
        else
        {
            page.Controls.Add(BackupFileRow.Create(name, path, top + 28, WidthOfPage, browse));
        }
    }

    private void ExportPage(string path)
    {
        BeginPage("导出加密文件");
        Contents();
        FileChoice(path, 119, true, ExportPage);
        var export = Next("确认导出", () => ExportFile(path));
        export.Enabled = path != null;
        Present();
    }

    private bool ConfirmDestination(string path, out bool replace)
    {
        replace = File.Exists(path);
        if (session.IsPrimaryPath(path)) { Error("请选择其他保存位置。"); return false; }
        return !replace || (ConfirmDialog.Ask(this, "替换已有备份",
            "「" + Path.GetFileName(path) + "」已存在。是否替换这个文件？") && !closed);
    }

    private void ExportFile(string path)
    {
        try
        {
            bool replace;
            if (!ConfirmDestination(path, out replace)) return;
            VaultFormat.WriteAtomic(path, session.Snapshot(), replace);
            FileSaved(path, false);
        }
        catch (Exception error) { Error(FileError(error)); }
    }

    private static string FileError(Exception error)
    {
        if (error is UnauthorizedAccessException) return "没有文件访问权限，请更换位置。";
        if (error is FileNotFoundException || error is DirectoryNotFoundException) return "文件或文件夹不存在，请重新选择。";
        if (error is InvalidDataException || error is System.Security.Cryptography.CryptographicException) return error.Message;
        return "文件读写失败，请检查位置、可用空间或文件占用情况。";
    }

    private void FileSaved(string path, bool received)
    {
        BeginPage(received ? "已接收并保存备份" : "备份已导出");
        Caption("已保存到", 66);
        page.Controls.Add(BackupFileRow.Create("保存位置", path, 94, WidthOfPage, null));
        if (received)
        {
            Other("仅保存文件", () => Close());
            Next("导入这份备份", () => Navigate(Mode.Import, path));
        }
        else Next("完成", () => Close());
        Present();
    }

    private void ImportPage(string path)
    {
        ForgetPreview();
        BeginPage("从加密文件导入");
        FileChoice(path, 43, false, ImportPage);
        Caption("备份时的主密码", 145);
        var password = Theme.TextField(page, new Rectangle(0, 173, WidthOfPage, 40), "备份的主密码", 256, true);
        password.Top = (40 - password.PreferredHeight) / 2;
        password.Height = password.PreferredHeight + 3;
        password.Enabled = path != null;
        var verify = Next("验证备份", async () => await Verify(path, password));
        verify.Enabled = false;
        password.TextChanged += delegate { verify.Enabled = password.TextLength > 0; feedback.Text = ""; };
        Present(path == null ? null : password);
    }

    private async Task Verify(string path, TextBox password)
    {
        string secret = password.Text;
        password.Clear();
        var current = page;
        page.Enabled = rail.Enabled = false;
        Info("正在验证备份…");
        try
        {
            var entries = await Task.Run(() =>
            {
                using (var backup = VaultSession.Open(path, secret, false))
                    return backup.Entries.Select(entry => entry.Copy()).ToList();
            });
            if (closed || current != page) { entries.Clear(); return; }
            pending = entries;
            Preview();
        }
        catch (Exception error)
        {
            if (!closed && current == page)
            {
                page.Enabled = rail.Enabled = true;
                Error(FileError(error));
                password.Focus();
            }
        }
        finally { secret = null; }
    }

    private void Preview()
    {
        int added = session.CountNew(pending);
        BeginPage(added == 0 ? "没有新账号可导入" : "确认导入");
        Summary("保留本机账号", session.Entries.Count + " 个", 48);
        Summary("跳过重复账号", (pending.Count - added) + " 个", 102);
        Summary("新增账号", added + " 个", 156);
        Other("重新选择文件", () => ImportPage(null));
        if (added == 0)
        {
            ForgetPreview();
            Next("完成", () => Close());
        }
        else
        {
            Next("导入 " + added + " 个账号", () =>
            {
                try
                {
                    int count = session.Merge(pending);
                    ForgetPreview();
                    BeginPage("账号已导入");
                    Summary("新增账号", count + " 个", 54);
                    Summary("当前密码库", session.Entries.Count + " 个账号", 116);
                    Next("完成", () => Close());
                    Present();
                }
                catch (Exception error) { Error(FileError(error)); }
            });
            // Verification and import require distinct user actions.
            AcceptButton = null;
        }
        Present();
    }

    private void CancelNetwork()
    {
        var previous = operation;
        operation = null;
        if (previous != null) previous.Cancel();
    }

    private bool Current(CancellationTokenSource request)
    {
        return !closed && operation == request;
    }

    private async void SendPage(string message = null)
    {
        CancelNetwork();
        BeginPage("选择接收设备");
        var list = new SoftListBox
        {
            Bounds = new Rectangle(0, 54, WidthOfPage, 153), ForeColor = Theme.Ink,
            BorderStyle = BorderStyle.None, BackColor = Theme.Surface, DrawMode = DrawMode.OwnerDrawFixed,
            Cursor = Cursors.Hand, ItemHeight = 51, IntegralHeight = false, AccessibleName = "可接收备份的 KeyLib 设备"
        };
        var frame = new SoftListFrame(list);
        page.Controls.Add(frame);
        var empty = LabelAt("正在搜索设备…", 0, 85, WidthOfPage, 80, Theme.Body, Theme.Muted);
        empty.TextAlign = ContentAlignment.MiddleCenter;
        frame.Visible = false;
        list.DrawItem += DrawDevice;
        var refresh = ButtonAt("刷新设备", WidthOfPage - 126, 289, 126, () => SendPage());
        refresh.LeadingIcon = "generator";
        if (message != null) Error(message);
        Present();
        using (var search = new CancellationTokenSource())
        {
            operation = search;
            try
            {
                var lan = networkFactory();
                Action choose = () =>
                {
                    var device = list.SelectedItem as LanDevice;
                    if (device != null && Current(search)) Send(lan, device);
                };
                list.MouseClick += delegate(object sender, MouseEventArgs e)
                {
                    if (e.Button == MouseButtons.Left && list.IndexFromPoint(e.Location) >= 0) choose();
                };
                list.KeyDown += delegate(object sender, KeyEventArgs e)
                {
                    if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; choose(); }
                };
                while (Current(search))
                {
                    var devices = await lan.Find(search.Token);
                    if (!Current(search)) return;
                    var selected = list.SelectedItem as LanDevice;
                    list.BeginUpdate();
                    try
                    {
                        list.Items.Clear();
                        list.Items.AddRange(devices);
                        if (selected != null) list.SelectedIndex = Array.FindIndex(devices,
                            item => Sodium.Equal(item.PublicKey, selected.PublicKey));
                    }
                    finally { list.EndUpdate(); }
                    frame.UpdateScroll();
                    frame.Visible = devices.Length > 0;
                    empty.Visible = devices.Length == 0;
                    empty.Text = "未找到接收设备";
                    await Task.Delay(2250, search.Token);
                }
            }
            catch (Exception)
            {
                if (Current(search))
                {
                    frame.Visible = false;
                    empty.Text = "未连接局域网";
                    empty.Visible = true;
                }
            }
            finally { if (operation == search) operation = null; }
        }
    }

    private static void DrawDevice(object sender, DrawItemEventArgs args)
    {
        var list = (ListBox)sender;
        if (args.Index < 0 || args.Index >= list.Items.Count) return;
        var device = (LanDevice)list.Items[args.Index];
        var bounds = Rectangle.Inflate(args.Bounds, -1, -3);
        var g = args.Graphics;
        bool selected = (args.State & DrawItemState.Selected) != 0;
        using (var background = new SolidBrush(Theme.Surface)) g.FillRectangle(background, args.Bounds);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using (var fill = new SolidBrush(selected ? Theme.TintHover : Theme.Sidebar))
        using (var shape = Theme.Rounded(bounds, 9)) g.FillPath(fill, shape);
        int y = bounds.Top + bounds.Height / 2;
        Theme.DrawIcon(g, "send", new Rectangle(14, y - 10, 20, 20), Theme.Accent);
        var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;
        int ipWidth = TextRenderer.MeasureText("255.255.255.255", Theme.Body).Width + 14;
        TextRenderer.DrawText(g, device.Name, Theme.BodyBold, new Rectangle(46, bounds.Top,
            bounds.Width - ipWidth - 84, bounds.Height), Theme.Ink, flags);
        TextRenderer.DrawText(g, device.EndPoint.Address.ToString(), Theme.Body,
            new Rectangle(bounds.Right - ipWidth - 34, bounds.Top, ipWidth, bounds.Height), Theme.Muted, flags | TextFormatFlags.Right);
        using (var pen = new Pen(Theme.Accent, 1.6f))
            g.DrawLines(pen, new[] { new Point(bounds.Right - 20, y - 5), new Point(bounds.Right - 15, y), new Point(bounds.Right - 20, y + 5) });
    }

    private Task<bool> Ask(CancellationTokenSource request, TransferPrompt prompt, bool incoming)
    {
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (request.IsCancellationRequested) return Task.FromResult(false);
        try
        {
            BeginInvoke((Action)delegate
            {
                if (!Current(request)) { answer.TrySetResult(false); return; }
                BeginPage(incoming ? "收到备份请求" : "确认发送备份", true);
                Summary(incoming ? "发送设备" : "接收设备", prompt.Peer + "    " + prompt.Address, 40);
                var caption = LabelAt("核对两台设备的验证码", 0, 111, WidthOfPage, 30, Theme.BodyBold, Theme.Muted);
                caption.TextAlign = ContentAlignment.MiddleCenter;
                var digits = LabelAt(prompt.Check.Insert(3, "  "), 0, 146, WidthOfPage, 53, Theme.Heading, Theme.Accent);
                digits.TextAlign = ContentAlignment.MiddleCenter;
                digits.AccessibleName = "本次传输核对数字";
                var decline = Other(incoming ? "拒绝" : "取消", () =>
                {
                    if (!answer.TrySetResult(false)) request.Cancel();
                });
                SoftButton accept = null;
                accept = Next(incoming ? "确认接收" : "发送备份", () =>
                {
                    if (!answer.TrySetResult(true)) return;
                    transferStatus.Text = "等待对方确认";
                    accept.Enabled = false;
                    accept.Text = accept.AccessibleName = "已确认";
                    decline.Text = decline.AccessibleName = "取消传输";
                });
                accept.LeadingIcon = incoming ? "receive" : "send";
                AcceptButton = null;
                Present(decline);
            });
        }
        catch (InvalidOperationException) { answer.TrySetResult(false); }
        return answer.Task;
    }

    private void Progress(CancellationTokenSource request, string text)
    {
        try
        {
            BeginInvoke((Action)delegate
            {
                if (Current(request) && !request.IsCancellationRequested) transferStatus.Text = text;
            });
        }
        catch (InvalidOperationException) { /* Dialog closed during transfer. */ }
    }

    private async void Send(LanDiscovery lan, LanDevice device)
    {
        CancelNetwork();
        using (var request = new CancellationTokenSource())
        {
            operation = request;
            BeginPage("正在连接接收设备…", true);
            Summary("接收设备", device.Name, 54);
            Summary("网络地址", device.EndPoint.Address.ToString(), 118);
            ButtonAt("取消", WidthOfPage - 126, 289, 126, request.Cancel);
            Present();
            try
            {
                await Transfer.Send(lan, device, session.Snapshot(), prompt => Ask(request, prompt, false), request.Token,
                    () => Progress(request, "正在发送备份…"));
                if (!Current(request)) return;
                BeginPage("接收设备已保存备份");
                Contents();
                Summary("接收设备", device.Name, 120);
                Next("完成", () => Close());
                Present();
            }
            catch (Exception error)
            {
                if (Current(request)) SendPage(TransferError(request, error));
            }
            finally { if (operation == request) operation = null; }
        }
    }

    private static string TransferError(CancellationTokenSource request, Exception error)
    {
        if (request.IsCancellationRequested || error is OperationCanceledException) return "已取消传输。";
        if (error is TimeoutException) return "确认超时，请重新选择设备。";
        if (error is EndOfStreamException) return "对方已拒绝或断开连接。";
        if (error is UnauthorizedAccessException) return "没有写入权限，请更改保存位置。";
        return "传输未完成，请检查网络和保存位置后重试。";
    }

    private async void ReceivePage(string path)
    {
        CancelNetwork();
        BeginPage("等待接收备份");
        Summary("本机名称", Environment.MachineName, 54);
        FileChoice(path, 119, true, ReceivePage);
        ButtonAt("停止接收", WidthOfPage - 126, 289, 126, () => ReceiveStopped(path, "已停止接收"));
        Present();
        if (path == null) { ReceiveStopped(null, "请选择备份保存位置"); return; }
        bool replace;
        if (!ConfirmDestination(path, out replace)) { ReceiveStopped(BackupLocation.Suggest(defaultFolder), "已停止接收"); return; }
        using (var request = new CancellationTokenSource())
        {
            operation = request;
            try
            {
                var lan = networkFactory();
                await Transfer.Receive(lan, path, prompt => Ask(request, prompt, true), request.Token, replace,
                    () => Progress(request, "正在接收备份…"));
                if (Current(request)) FileSaved(path, true);
            }
            catch (Exception error)
            {
                if (Current(request)) ReceiveStopped(path, error is InvalidOperationException ?
                    "未连接可用的局域网" : TransferError(request, error));
            }
            finally { if (operation == request) operation = null; }
        }
    }

    private void ReceiveStopped(string path, string message)
    {
        CancelNetwork();
        BeginPage("从其他设备接收");
        Summary("本机名称", Environment.MachineName, 54);
        FileChoice(path, 119, true, ReceivePage);
        Info(message);
        var restart = Next("开始接收", () => ReceivePage(path));
        restart.Enabled = path != null;
        Present();
    }
}
