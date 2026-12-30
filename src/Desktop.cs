using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System.Windows.Automation;

internal sealed class DesktopTarget
{
    internal IntPtr Window;
    internal uint ProcessId;
    internal string Path;
    internal string Hash;
    internal string Name;
    internal long StartedTicks;

    internal static bool IsNativeBrowser(string fileName)
    {
        return string.Equals(fileName, "chrome.exe", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(fileName, "msedge.exe", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsBrowser(string fileName)
    {
        string name = (fileName ?? "").ToLowerInvariant();
        return name == "chrome.exe" || name == "msedge.exe" || name == "firefox.exe" ||
            name == "brave.exe" || name == "opera.exe" || name == "vivaldi.exe";
    }

    internal static string ForegroundName(IntPtr window)
    {
        try
        {
            uint id;
            Native.GetWindowThreadProcessId(window, out id);
            if (id == 0) return "";
            using (Process process = Process.GetProcessById((int)id))
                return process.ProcessName + ".exe";
        }
        catch (ArgumentException) { return ""; }
        catch (InvalidOperationException) { return ""; }
        catch (Win32Exception) { return ""; }
    }

    internal static DesktopTarget Inspect(IntPtr window)
    {
        uint id;
        Native.GetWindowThreadProcessId(window, out id);
        if (id == 0 || id == Process.GetCurrentProcess().Id) return null;
        using (Process process = Process.GetProcessById((int)id))
        {
            string path = process.MainModule.FileName;
            if (IsBrowser(System.IO.Path.GetFileName(path))) return null;
            string name = process.MainModule.FileVersionInfo.ProductName;
            if (string.IsNullOrWhiteSpace(name)) name = System.IO.Path.GetFileNameWithoutExtension(path);
            return new DesktopTarget { Window = window, ProcessId = id, Path = path, StartedTicks = process.StartTime.Ticks,
                Name = name.Length > 120 ? name.Substring(0, 120) : name };
        }
    }

    internal static FileStream OpenExecutable(string path)
    {
        // Avoid thousands of small reads on large Electron executables.
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.SequentialScan);
    }

    internal static string Fingerprint(string path)
    {
        using (var input = OpenExecutable(path))
            return Fingerprint(input);
    }

    internal static string Fingerprint(Stream input)
    {
        using (var sha = SHA256.Create())
            return BitConverter.ToString(sha.ComputeHash(input)).Replace("-", "");
    }

    internal bool StillForeground()
    {
        uint id;
        Native.GetWindowThreadProcessId(Window, out id);
        if (id != ProcessId || Native.ForegroundRoot() != Window) return false;
        try
        {
            using (var process = Process.GetProcessById((int)id))
                return process.StartTime.Ticks == StartedTicks;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (Win32Exception) { return false; }
    }

    internal bool Matches(VaultEntry entry)
    {
        return string.Equals(entry.AppPath, Path, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(entry.AppHash, Hash, StringComparison.OrdinalIgnoreCase);
    }
}

internal static class DesktopFiller
{
    internal static async Task Fill(DesktopTarget target, FillRequest request, Func<bool> active)
    {
        if (request.Mode != FillMode.Both)
        {
            await Single(target, request, active);
            return;
        }
        Guard(target, active);
        var fields = await EditFields.Capture(target.Window, () => active() && target.StillForeground());
        Guard(target, active);
        if (fields.Username == null || fields.Password == null)
            throw new InvalidOperationException("无法唯一确认用户名框和密码框。");

        int focus = await Task.Run(() => FocusedField(fields));
        Guard(target, active);
        if (focus == 2)
        {
            if (!Native.TabInForeground(target.Window, true))
                throw new InvalidOperationException("无法移动到用户名框。");
            await Task.Delay(125);
        }
        else if (focus == 0)
        {
            await Task.Run(() =>
            {
                if (target.StillForeground()) fields.Username.SetFocus();
            });
            Guard(target, active);
        }

        if (!await MatchFocus(target, 1, active) ||
            !Native.TypeIntoForeground(target.Window, request.Username))
            throw new InvalidOperationException("未能填写用户名，请确认输入框焦点。");

        await Task.Delay(120);
        Guard(target, active);
        bool ready = await Task.Run(() =>
        {
            var fresh = EditFields.Find(target.Window);
            if (FocusedField(fresh) != 1) return false;
            object value;
            return !fresh.Username.TryGetCurrentPattern(ValuePattern.Pattern, out value) ||
                ((ValuePattern)value).Current.Value == request.Username;
        });
        Guard(target, active);
        if (!ready || !Native.TabInForeground(target.Window, false))
            throw new InvalidOperationException("请确认用户名已填好，再检查密码框的位置。");

        await Task.Delay(125);
        if (!await MatchFocus(target, 2, active) ||
            !Native.TypeIntoForeground(target.Window, request.Password))
            throw new InvalidOperationException("未能确认密码框焦点，已停止填写。");
    }

    private static async Task Single(DesktopTarget target, FillRequest request, Func<bool> active)
    {
        Guard(target, active);
        bool password = request.Mode == FillMode.Password;
        string value = password ? request.Password : request.Username;
        bool verified = await Task.Run(() =>
        {
            var root = AutomationElement.FromHandle(target.Window);
            var focused = AutomationElement.FocusedElement;
            if (!IsSingleField(root, focused, password)) return false;
            var current = AutomationElement.FocusedElement;
            return current != null && Automation.Compare(focused, current) && current.Current.IsPassword == password;
        });
        Guard(target, active);
        if (!verified || !Native.TypeIntoForeground(target.Window, value))
            throw new InvalidOperationException(password ? "请先点选应用里的密码框。" : "请先点选应用里的账号框。");
    }

    internal static bool IsSingleField(AutomationElement root, AutomationElement field, bool password)
    {
        if (root == null || field == null) return false;
        var info = field.Current;
        if (info.IsPassword != password || !info.IsEnabled || info.IsOffscreen) return false;
        if (!password && (info.ControlType != ControlType.Edit || !InputDiscovery.IsUsernameCandidate(field)))
            return false;
        object pattern;
        if (field.TryGetCurrentPattern(ValuePattern.Pattern, out pattern) && ((ValuePattern)pattern).Current.IsReadOnly)
            return false;
        for (var element = field; element != null; element = TreeWalker.RawViewWalker.GetParent(element))
            if (Automation.Compare(element, root)) return true;
        return false;
    }

    private static async Task<bool> MatchFocus(DesktopTarget target, int expected, Func<bool> active)
    {
        Guard(target, active);
        int field = await Task.Run(() => FocusedField(EditFields.Find(target.Window)));
        Guard(target, active);
        return field == expected;
    }

    private static int FocusedField(EditFields fields)
    {
        AutomationElement focused = AutomationElement.FocusedElement;
        if (focused == null) return 0;
        if (fields.Username != null && Automation.Compare(fields.Username, focused)) return 1;
        if (fields.Password != null && Automation.Compare(fields.Password, focused)) return 2;
        return 0;
    }

    private static void Guard(DesktopTarget target, Func<bool> active)
    {
        if (!active() || !target.StillForeground())
            throw new OperationCanceledException("前台窗口已切换，已取消填写。");
    }
}
