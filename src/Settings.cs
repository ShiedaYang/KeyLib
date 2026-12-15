using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Forms;

internal sealed class IdleLockSetting
{
    // GetLastInputInfo reports elapsed time as a 32-bit millisecond count.
    internal const int MaxMinutes = (int)(uint.MaxValue / 60000);
    private const string DisabledPrefix = "off:";
    private readonly string path;
    internal int Minutes { get; private set; }
    internal bool Enabled { get; private set; }

    internal IdleLockSetting(string directory)
    {
        path = Path.Combine(directory, "idle-minutes.txt");
        Minutes = 5;
        Enabled = true;
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 16) return;
            // Existing files contain just the number of minutes.
            string text = File.ReadAllText(path).Trim();
            bool disabled = text.StartsWith(DisabledPrefix, StringComparison.Ordinal);
            int value;
            if (!TryMinutes(disabled ? text.Substring(DisabledPrefix.Length) : text, out value)) return;
            Minutes = value;
            Enabled = !disabled;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal static bool TryMinutes(string text, out int value)
    {
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) &&
            value > 0 && value <= MaxMinutes;
    }

    internal bool Expired(uint idleMilliseconds) { return Enabled && idleMilliseconds / 60000 >= Minutes; }

    internal void Set(int minutes, bool enabled)
    {
        if (minutes < 1 || minutes > MaxMinutes) throw new ArgumentOutOfRangeException("minutes");
        if (Minutes == minutes && Enabled == enabled) return;
        string text = (enabled ? "" : DisabledPrefix) + minutes.ToString(CultureInfo.InvariantCulture);
        VaultFormat.WriteAtomic(path, Encoding.UTF8.GetBytes(text));
        Minutes = minutes;
        Enabled = enabled;
    }
}

internal sealed class SettingsDialog : VaultDialog, IMessageFilter
{
    private Hotkey initial;
    private readonly Panel general;
    private readonly Panel passwordPage;
    private readonly SoftButton cancel;
    private readonly SoftButton change;
    private readonly Label result;
    private readonly TextBox currentPassword, newPassword, confirmation;
    private readonly Label passwordMessage;
    private readonly SoftButton confirmChange;
    private readonly VaultSession vault;
    private readonly IdleLockSetting idleLock;
    private readonly SoftCheckBox idleEnabled;
    private readonly TextBox idleMinutes;
    private readonly Label idleError;
    private bool changing;
    private readonly Func<Hotkey, string> apply;
    private readonly ShortcutKeys caps;
    private readonly SoftButton modify;
    private readonly SoftButton save;
    private readonly Label error;
    private Hotkey candidate;
    private bool recording;
    private bool shortcutUnavailable;
    private readonly HashSet<Keys> held = new HashSet<Keys>();
    private readonly Timer releaseCheck = new Timer { Interval = 25 };

    internal SettingsDialog(Hotkey current, Func<Hotkey, string> apply, IdleLockSetting idleLock,
        VaultSession vault) : base("设置", 508, 392)
    {
        initial = candidate = current;
        this.apply = apply;
        this.vault = vault;
        general = new Panel { Bounds = new Rectangle(24, 74, 460, 302) };
        Controls.Add(general);
        general.Controls.Add(Theme.Label("统一快捷键", 0, 0, 460, 24, Theme.BodyBold, Theme.Ink));
        caps = new ShortcutKeys { Bounds = new Rectangle(0, 32, 336, 40), TabIndex = 0 };
        caps.SetShortcut(current.Display);
        caps.Click += delegate { if (!recording) StartRecording(); };
        general.Controls.Add(caps);
        modify = MainWindow.AddAction(general, "修改", 350, 34, 110, false,
            () => { if (recording) StopRecording(); else StartRecording(); });
        modify.TabIndex = 1;
        cancel = MainWindow.AddAction(general, "取消", 286, 34, 80, false, () => { candidate = initial; RefreshShortcut(); });
        save = MainWindow.AddAction(general, "保存", 374, 34, 86, true, Save);
        error = Theme.Label("", 0, 75, 460, 25, Theme.Small, Theme.Danger);
        general.Controls.Add(error);
        general.Controls.Add(new Panel { Bounds = new Rectangle(0, 105, 460, 1), BackColor = Theme.Line });
        this.idleLock = idleLock;
        general.Controls.Add(Theme.Label("闲置自动锁定", 0, 141, 200, 35, Theme.BodyBold, Theme.Ink));
        idleEnabled = new SoftCheckBox("启用")
        {
            Bounds = new Rectangle(239, 141, 70, 35), AccessibleName = "启用闲置自动锁定", Checked = idleLock.Enabled
        };
        general.Controls.Add(idleEnabled);
        idleMinutes = Theme.TextField(general, new Rectangle(319, 141, 94, 35), "闲置时长（分钟）", 32);
        idleMinutes.TextAlign = HorizontalAlignment.Center;
        idleMinutes.Top = (idleMinutes.Parent.Height - idleMinutes.PreferredHeight) / 2;
        idleMinutes.Height = idleMinutes.PreferredHeight + 2;
        general.Controls.Add(Theme.Label("分钟", 422, 141, 38, 35, Theme.Body, Theme.Ink));
        idleError = Theme.Label("", 0, 179, 460, 24, Theme.Small, Theme.Danger);
        idleError.TextAlign = ContentAlignment.MiddleRight;
        general.Controls.Add(idleError);
        RefreshIdleLock();
        idleEnabled.Enter += delegate { StopRecording(); };
        idleMinutes.Enter += delegate { StopRecording(); };
        idleEnabled.CheckedChanged += delegate
        {
            if (idleEnabled.Checked != idleLock.Enabled) SaveIdleLock(idleLock.Minutes, idleEnabled.Checked);
        };
        idleMinutes.TextChanged += delegate
        {
            int minutes;
            idleError.Text = IdleLockSetting.TryMinutes(idleMinutes.Text.Trim(), out minutes) ? "" :
                minutes > IdleLockSetting.MaxMinutes ? "最多 " + IdleLockSetting.MaxMinutes + " 分钟" : "请输入正整数";
        };
        idleMinutes.Leave += delegate { CommitIdleMinutes(); };
        general.Controls.Add(new Panel { Bounds = new Rectangle(0, 212, 460, 1), BackColor = Theme.Line });
        general.Controls.Add(Theme.Label("主密码", 0, 234, 220, 35, Theme.BodyBold, Theme.Ink));
        change = MainWindow.AddAction(general, "更改主密码", 334, 234, 126, false, () => PasswordPage(true));
        change.LeadingIcon = "lock";
        result = Theme.Label("", 0, 271, 460, 26, Theme.Body, Theme.Accent);
        general.Controls.Add(result);

        passwordPage = new Panel { Bounds = general.Bounds, Visible = false };
        Controls.Add(passwordPage);
        currentPassword = PasswordField("当前主密码", 0);
        newPassword = PasswordField("新主密码（12–256 个字符）", 68);
        confirmation = PasswordField("确认新主密码", 136);
        passwordMessage = Theme.Label("", 0, 202, 460, 26, Theme.Body, Theme.Danger);
        passwordPage.Controls.Add(passwordMessage);
        passwordPage.Controls.Add(Theme.Label("旧备份仍使用原主密码。", 0, 229, 460, 24, Theme.Body, Theme.Muted));
        MainWindow.AddAction(passwordPage, "返回", 230, 264, 100, false, () => PasswordPage(false));
        confirmChange = MainWindow.AddAction(passwordPage, "确认更改", 340, 264, 120, true, ChangePassword);
        RefreshShortcut();
        releaseCheck.Tick += delegate
        {
            // A key registered via WM_HOTKEY can have no matching local KeyUp.
            foreach (Keys key in held)
                if (!Native.IsDown(key)) { FinishRecording(); break; }
        };
        FormClosed += delegate { StopRecording(); };
        Disposed += delegate { Application.RemoveMessageFilter(this); releaseCheck.Dispose(); };
        FormClosing += delegate(object sender, FormClosingEventArgs e)
        {
            if (changing && e.CloseReason == CloseReason.UserClosing && vault.IsOpen) e.Cancel = true;
            if (!e.Cancel)
            {
                if (idleMinutes.Focused) CommitIdleMinutes();
                ClearPasswords();
            }
        };
        Deactivate += delegate { if (recording) StopRecording(); };
    }

    private void RefreshIdleLock()
    {
        idleEnabled.Checked = idleLock.Enabled;
        idleMinutes.Enabled = idleLock.Enabled;
        idleMinutes.Text = idleLock.Minutes.ToString();
        var frame = (SoftInputFrame)idleMinutes.Parent;
        frame.FillColor = idleMinutes.BackColor = idleLock.Enabled ? Theme.Tint : Theme.Sidebar;
        idleError.Text = "";
    }

    private void SaveIdleLock(int minutes, bool enabled)
    {
        string failure = "";
        try { idleLock.Set(minutes, enabled); }
        catch (IOException) { failure = "无法保存锁定设置"; }
        catch (UnauthorizedAccessException) { failure = "无权保存锁定设置"; }
        RefreshIdleLock();
        idleError.Text = failure;
    }

    private void CommitIdleMinutes()
    {
        if (!vault.IsOpen || !idleLock.Enabled || idleMinutes.Text == idleLock.Minutes.ToString()) return;
        int minutes;
        if (IdleLockSetting.TryMinutes(idleMinutes.Text.Trim(), out minutes))
            SaveIdleLock(minutes, true);
        else
            RefreshIdleLock();
    }

    protected override bool ProcessCmdKey(ref Message message, Keys keys)
    {
        if (idleMinutes != null && idleMinutes.Focused)
        {
            if (keys == Keys.Enter)
            {
                if (idleError.Text.Length == 0) CommitIdleMinutes();
                idleMinutes.SelectAll();
                return true;
            }
            if (keys == Keys.Escape && idleMinutes.Text != idleLock.Minutes.ToString())
            {
                RefreshIdleLock();
                return true;
            }
        }
        return base.ProcessCmdKey(ref message, keys);
    }

    private TextBox PasswordField(string name, int top)
    {
        passwordPage.Controls.Add(Theme.Label(name, 0, top, 460, 23, Theme.BodyBold, Theme.Ink));
        var field = Theme.TextField(passwordPage, new Rectangle(0, top + 25, 460, 35), name, 256, true);
        field.TextChanged += delegate { passwordMessage.Text = ""; };
        return field;
    }

    private void ClearPasswords()
    {
        foreach (var field in new[] { currentPassword, newPassword, confirmation })
        {
            field.Clear();
            field.ClearUndo();
        }
    }

    private void PasswordPage(bool open)
    {
        if (changing) return;
        StopRecording();
        ClearPasswords();
        passwordMessage.Text = result.Text = "";
        Text = open ? "更改主密码" : "设置";
        general.Visible = !open;
        passwordPage.Visible = open;
        AcceptButton = open ? confirmChange : null;
        if (open) currentPassword.Focus();
        else { RefreshShortcut(); change.Focus(); }
    }

    private async void ChangePassword()
    {
        if (changing || !passwordPage.Visible) return;
        if (currentPassword.TextLength == 0) { PasswordError("请输入当前主密码。", currentPassword); return; }
        if (newPassword.TextLength < 12 || string.IsNullOrWhiteSpace(newPassword.Text))
        { PasswordError("新主密码至少需要 12 个字符，不能全为空格。", newPassword); return; }
        if (newPassword.Text != confirmation.Text) { PasswordError("两次输入的新主密码不一致。", confirmation); return; }

        changing = true;
        passwordPage.Enabled = false;
        var task = vault.ChangeMasterPasswordAsync(currentPassword.Text, newPassword.Text);
        ClearPasswords();
        passwordMessage.ForeColor = Theme.Muted;
        passwordMessage.Text = "正在更改主密码…";
        string failure = null;
        try { await task; }
        catch (ArgumentException ex) { failure = ex.Message; }
        catch (Exception) { failure = "更改失败，请检查密码库文件和写入权限。"; }
        if (IsDisposed || !vault.IsOpen) return;
        passwordPage.Enabled = true;
        changing = false;
        if (failure != null) { PasswordError(failure, currentPassword); return; }
        PasswordPage(false);
        result.Text = "主密码已更改。";
    }

    private void PasswordError(string message, TextBox field)
    {
        passwordMessage.ForeColor = Theme.Danger;
        passwordMessage.Text = message;
        field.Focus();
        field.SelectAll();
    }

    private void StartRecording()
    {
        if (recording || !general.Visible) return;
        held.Clear();
        Application.AddMessageFilter(this);
        recording = caps.Recording = true;
        caps.SetShortcut("");
        modify.Text = "取消录入";
        modify.AccessibleName = modify.Text;
        error.Visible = false;
        save.Visible = cancel.Visible = false;
        modify.Visible = true;
        AcceptButton = null;
        caps.Width = modify.Left - general.Width * 3 / 100;
        result.Text = "";
        caps.Focus();
    }

    private void StopRecording()
    {
        if (!recording) return;
        Application.RemoveMessageFilter(this);
        releaseCheck.Stop();
        held.Clear();
        recording = caps.Recording = false;
        RefreshShortcut();
    }

    private void RefreshShortcut()
    {
        bool changed = !candidate.SameAs(initial);
        modify.Visible = !changed;
        save.Visible = cancel.Visible = changed;
        AcceptButton = changed ? save : null;
        caps.Width = (changed ? cancel.Left : modify.Left) - general.Width * 3 / 100;
        caps.SetShortcut(candidate.Display);
        modify.Text = "修改";
        modify.AccessibleName = modify.Text;
        ShowWarning();
    }

    internal void SetShortcutUnavailable(bool unavailable)
    {
        if (shortcutUnavailable == unavailable) return;
        shortcutUnavailable = unavailable;
        if (!recording && candidate.SameAs(initial)) ShowWarning();
    }

    private void ShowWarning()
    {
        if (shortcutUnavailable && candidate.SameAs(initial))
        {
            ShowError("快捷键已被占用");
            return;
        }
        error.ForeColor = Theme.Muted;
        error.Text = !candidate.NativeBinding ? "当前应用也会收到这些按键。" :
            candidate.TypingKey ? "此键会影响其他应用的正常输入。" : "";
        error.Visible = error.Text.Length != 0;
    }

    internal void AcceptCurrentShortcut()
    {
        if (!recording || !ContainsFocus) return;
        foreach (var key in initial.KeysDown) AddKey(key);
        releaseCheck.Start();
    }

    private void AddKey(Keys key)
    {
        if (!held.Add(Hotkey.Normalize(key))) return;
        Hotkey preview;
        string message;
        if (Hotkey.TryCapture(held, out preview, out message))
        {
            caps.SetShortcut(preview.Display);
            error.Visible = false;
        }
        else ShowError(message);
    }

    private void FinishRecording()
    {
        Hotkey value;
        string message;
        if (Hotkey.TryCapture(held, out value, out message)) candidate = value;
        StopRecording();
        if (message != null) ShowError(message);
    }

    // Only handle key messages for this dialog during explicit recording.
    bool IMessageFilter.PreFilterMessage(ref Message message)
    {
        if (!recording || !ContainsFocus) return false;
        bool down = message.Msg == 0x100 || message.Msg == 0x104;
        bool up = message.Msg == 0x101 || message.Msg == 0x105;
        if (!down && !up) return false;
        var key = Hotkey.Normalize((Keys)message.WParam.ToInt32());
        if (down && key == Keys.Escape) StopRecording();
        else if (down) AddKey(key);
        else if (held.Contains(key)) FinishRecording();
        return true;
    }

    private void Save()
    {
        if (recording) return;
        try
        {
            string message = apply(candidate);
            if (message != null) { ShowError(message); return; }
            initial = candidate;
            shortcutUnavailable = false;
            RefreshShortcut();
        }
        catch (Exception failure) { ShowError("无法保存快捷键：" + failure.Message); }
    }

    private void ShowError(string message)
    {
        error.ForeColor = Theme.Danger;
        error.Text = message;
        error.Visible = true;
    }
}
