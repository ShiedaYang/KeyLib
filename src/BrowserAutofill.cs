using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Automation;

internal sealed class BrowserTarget
{
    internal IntPtr Window;
    internal uint ProcessId;
    internal string Url;
    internal string Origin;
    internal string Name;
    internal int[] DocumentId;
    internal AutomationElement Document;

    internal static BrowserTarget Inspect(IntPtr window)
    {
        uint pid;
        Native.GetWindowThreadProcessId(window, out pid);
        string path;
        using (var process = Process.GetProcessById((int)pid)) path = process.MainModule.FileName;
        if (!KnownBrowserPath(path)) throw new InvalidOperationException("目前免扩展填写支持已安装的 Chrome 和 Edge。");
        var root = AutomationElement.FromHandle(window);
        var addressBars = root.FindAll(TreeScope.Descendants,
            new AndCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
                new PropertyCondition(AutomationElement.ClassNameProperty, "OmniboxViewViews")));
        var addresses = addressBars.Cast<AutomationElement>()
            .Where(address => Visible(address) && !HasDocumentParent(address, root)).ToList();
        if (addresses.Count != 1)
            throw new InvalidOperationException("无法核对浏览器地址栏。请返回普通网页后重试。");
        string addressText = ReadValue(addresses[0]);

        var documents = root.FindAll(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document));
        var pages = new List<BrowserTarget>();
        foreach (AutomationElement document in documents)
        {
            if (!Visible(document) || HasDocumentParent(document, root)) continue;
            string url;
            if (!TryReadValue(document, out url)) continue;
            Uri pageUrl;
            if (!Uri.TryCreate(url, UriKind.Absolute, out pageUrl) || !MatchesAddress(addressText, pageUrl)) continue;
            string origin = VaultFormat.WebOrigin(pageUrl.AbsoluteUri);
            pages.Add(new BrowserTarget { Window = window, ProcessId = pid, Url = pageUrl.AbsoluteUri,
                Origin = origin, Name = new Uri(origin).Authority, DocumentId = document.GetRuntimeId(), Document = document });
        }
        if (pages.Count != 1)
            throw new InvalidOperationException("无法用地址栏确认当前 HTTPS 网页。请结束网址编辑或页面跳转后重试。");
        return pages[0];
    }

    // The Chromium address bar exposes its display text. Keep the origin from the
    // complete document URL, using display normalization only to corroborate it.
    internal static bool MatchesAddress(string address, Uri page)
    {
        if (string.IsNullOrWhiteSpace(address) || VaultFormat.WebOrigin(page.AbsoluteUri).Length == 0)
            return false;
        bool hasScheme = address.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            address.StartsWith("http://", StringComparison.OrdinalIgnoreCase);
        Uri shown;
        if (!Uri.TryCreate(hasScheme ? address : "https://" + address, UriKind.Absolute, out shown) ||
            shown.Scheme != Uri.UriSchemeHttps || shown.UserInfo.Length != 0 || shown.Port != page.Port)
            return false;
        string host = page.IdnHost;
        if (!string.Equals(shown.IdnHost, host, StringComparison.OrdinalIgnoreCase) &&
            (hasScheme || !host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(shown.IdnHost, host.Substring(4), StringComparison.OrdinalIgnoreCase)))
            return false;
        return string.Equals(
            shown.GetComponents(UriComponents.PathAndQuery | UriComponents.Fragment, UriFormat.SafeUnescaped),
            page.GetComponents(UriComponents.PathAndQuery | UriComponents.Fragment, UriFormat.SafeUnescaped),
            StringComparison.Ordinal);
    }

    internal static async Task<BrowserTarget> Capture(IntPtr window, Func<bool> active)
    {
        var clock = Stopwatch.StartNew();
        for (;;)
        {
            if (!active()) throw new OperationCanceledException();
            try { return await Task.Run(() => Inspect(window)); }
            catch (Exception error)
            {
                if (clock.ElapsedMilliseconds >= 2000 || !IsRetryableInspectionError(error)) throw;
            }
            await Task.Delay(90);
        }
    }

    internal static bool IsRetryableInspectionError(Exception error)
    {
        return error is InvalidOperationException || error is ElementNotAvailableException ||
            error is System.Runtime.InteropServices.COMException;
    }

    internal bool StillForeground()
    {
        uint pid;
        Native.GetWindowThreadProcessId(Window, out pid);
        return pid == ProcessId && Native.ForegroundRoot() == Window;
    }

    internal bool SamePage()
    {
        return StillForeground() && MatchesDocument(Inspect(Window));
    }

    internal bool MatchesDocument(BrowserTarget current)
    {
        return current != null && current.Window == Window && current.ProcessId == ProcessId &&
            current.Url == Url && current.Origin == Origin && current.DocumentId != null && DocumentId != null &&
            current.DocumentId.SequenceEqual(DocumentId);
    }

    private static bool KnownBrowserPath(string path)
    {
        string file = Path.GetFileName(path);
        if (!DesktopTarget.IsNativeBrowser(file)) return false;
        string relative = file.Equals("chrome.exe", StringComparison.OrdinalIgnoreCase)
            ? @"Google\Chrome\Application\chrome.exe" : @"Microsoft\Edge\Application\msedge.exe";
        foreach (string root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) })
            if (!string.IsNullOrEmpty(root) && string.Equals(Path.GetFullPath(path), Path.Combine(root, relative), StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    internal static bool Visible(AutomationElement element)
    {
        var info = element.Current;
        return info.IsEnabled && !info.IsOffscreen && !info.BoundingRectangle.IsEmpty &&
            info.BoundingRectangle.Width > 0 && info.BoundingRectangle.Height > 0;
    }

    private static bool HasDocumentParent(AutomationElement element, AutomationElement root)
    {
        for (var parent = TreeWalker.ControlViewWalker.GetParent(element); parent != null;
            parent = TreeWalker.ControlViewWalker.GetParent(parent))
        {
            if (Automation.Compare(parent, root)) return false;
            if (parent.Current.ControlType == ControlType.Document) return true;
        }
        return false;
    }

    internal static bool InTopDocument(AutomationElement element, AutomationElement document)
    {
        for (var parent = TreeWalker.ControlViewWalker.GetParent(element); parent != null;
            parent = TreeWalker.ControlViewWalker.GetParent(parent))
            if (parent.Current.ControlType == ControlType.Document) return Automation.Compare(parent, document);
        return false;
    }

    internal static string ReadValue(AutomationElement element)
    {
        string value;
        if (!TryReadValue(element, out value))
            throw new InvalidOperationException("浏览器没有提供可确认的网页信息。");
        return value;
    }

    private static bool TryReadValue(AutomationElement element, out string value)
    {
        value = null;
        object pattern;
        if (element.Current.IsPassword || !element.TryGetCurrentPattern(ValuePattern.Pattern, out pattern))
            return false;
        value = ((ValuePattern)pattern).Current.Value ?? "";
        return true;
    }
}

internal sealed class BrowserFields
{
    internal AutomationElement User;
    internal AutomationElement Password;
    private static readonly string[] Excluded = { "captcha", "one-time", "one time", "otp", "verification", "验证码", "校验码", "动态码", "搜索", "search", "first name", "last name", "姓名" };
    private static readonly string[] UsernameHints = { "username", "user name", "email", "e-mail", "account", "login", "identifier", "用户名", "帐号", "账号", "邮箱", "电子邮件" };

    internal static Task<BrowserFields> Capture(BrowserTarget target, bool passwordOnly, Func<bool> active)
    {
        return InputDiscovery.Wait(() => Find(target, passwordOnly),
            fields => InputDiscovery.Identity(fields.User) + "/" + InputDiscovery.Identity(fields.Password),
            fields => passwordOnly || (fields.User != null && fields.Password != null) ? 250 : 750,
            () => active() && target.StillForeground());
    }

    internal static BrowserFields Find(BrowserTarget target, bool passwordOnly = false)
    {
        var edits = target.Document.FindAll(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit));
        var plain = new List<AutomationElement>();
        var passwords = new List<AutomationElement>();
        AutomationElement focused = AutomationElement.FocusedElement;
        foreach (AutomationElement element in edits)
        {
            var info = element.Current;
            if (!BrowserTarget.Visible(element) || !info.IsKeyboardFocusable || !BrowserTarget.InTopDocument(element, target.Document)) continue;
            object pattern;
            if (element.TryGetCurrentPattern(ValuePattern.Pattern, out pattern) && ((ValuePattern)pattern).Current.IsReadOnly) continue;
            if (info.IsPassword) passwords.Add(element);
            else if (!Excluded.Any(word => Description(element).IndexOf(word, StringComparison.OrdinalIgnoreCase) >= 0)) plain.Add(element);
        }
        var result = new BrowserFields();
        if (passwords.Count == 1) result.Password = passwords[0];
        else if (passwords.Count > 1)
        {
            result.Password = passwords.FirstOrDefault(element => focused != null && Automation.Compare(element, focused));
            if (result.Password == null) throw new InvalidOperationException("网页里有多个密码框，请先点选要填写的密码框。");
        }
        if (passwordOnly)
        {
            if (result.Password == null) throw new InvalidOperationException("请先点选网页中的密码框。");
            return result;
        }
        var named = plain.Where(element => UsernameHints.Any(word => Description(element).IndexOf(word, StringComparison.OrdinalIgnoreCase) >= 0)).ToList();
        var selected = plain.FirstOrDefault(element => focused != null && Automation.Compare(element, focused));
        if (named.Count == 1) result.User = named[0];
        else if (selected != null) result.User = selected;
        else if (plain.Count == 1 && result.Password != null) result.User = plain[0];
        else if (plain.Count > 0) throw new InvalidOperationException("无法唯一确认用户名框，请先点选用户名框。");
        if (result.User == null && result.Password == null) throw new InvalidOperationException("没有找到可确认的登录输入框。");
        return result;
    }

    internal static AutomationElement RefreshPassword(BrowserTarget target, AutomationElement previous, string id)
    {
        try
        {
            if (BrowserTarget.Visible(previous) && previous.Current.IsPassword &&
                BrowserTarget.InTopDocument(previous, target.Document)) return previous;
        }
        catch (ElementNotAvailableException) { }

        if (string.IsNullOrEmpty(id))
            throw new InvalidOperationException("密码框已变化，请重新唤出快捷小窗填写。");
        var matches = target.Document.FindAll(TreeScope.Descendants,
            new AndCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
                new PropertyCondition(AutomationElement.AutomationIdProperty, id)));
        if (matches.Count != 1 || !matches[0].Current.IsPassword || !BrowserTarget.InTopDocument(matches[0], target.Document))
            throw new InvalidOperationException("密码框已变化，请重新唤出快捷小窗填写。");
        return matches[0];
    }

    private static string Description(AutomationElement element)
    {
        var info = element.Current;
        return (info.Name ?? "") + " " + (info.AutomationId ?? "") + " " + (info.HelpText ?? "");
    }
}

internal static class BrowserFiller
{
    internal static async Task Pair(BrowserTarget target, VaultEntry entry, Func<bool> active)
    {
        await Guard(target, active);
        var fields = await BrowserFields.Capture(target, false, active);
        string passwordId = fields.Password == null ? null : await Task.Run(() => fields.Password.Current.AutomationId);
        if (fields.User != null)
        {
            await Write(target, fields.User, entry.User, false, active);
            if (!await WaitForUserValue(target, fields.User, entry.User, active))
                throw new InvalidOperationException("用户名没有完整填入，已停止填写密码。");
        }
        if (fields.Password != null)
        {
            await Guard(target, active);
            var password = await Task.Run(() => BrowserFields.RefreshPassword(target, fields.Password, passwordId));
            await Write(target, password, entry.Password, true, active);
        }
    }

    internal static async Task Password(BrowserTarget target, string password, Func<bool> active)
    {
        await Guard(target, active);
        var fields = await BrowserFields.Capture(target, true, active);
        if (fields.Password == null) throw new InvalidOperationException("请先点选网页中的密码框。");
        await Write(target, fields.Password, password, true, active);
    }

    private static async Task Write(BrowserTarget target, AutomationElement field, string value, bool password, Func<bool> active)
    {
        await Guard(target, active);
        var valuePattern = await Task.Run(() =>
        {
            if (!BrowserTarget.Visible(field) || field.Current.IsPassword != password ||
                !BrowserTarget.InTopDocument(field, target.Document))
                throw new InvalidOperationException("输入框已变化，请重新选择账号填写。");

            object pattern;
            if (!field.TryGetCurrentPattern(ValuePattern.Pattern, out pattern) || ((ValuePattern)pattern).Current.IsReadOnly)
                throw new InvalidOperationException("这个输入框不支持免扩展填写，请手动填写。");

            return (ValuePattern)pattern;
        });
        await Guard(target, active);
        // This action targets the verified accessibility element directly.
        await Task.Run(() =>
        {
            CheckActive(target, active);
            valuePattern.SetValue(value);
        });
    }

    private static async Task<bool> WaitForUserValue(BrowserTarget target, AutomationElement field, string value, Func<bool> active)
    {
        for (int attempt = 0; attempt < 9; attempt++)
        {
            CheckActive(target, active);
            if (await Task.Run(() => BrowserTarget.ReadValue(field)) == value) return true;
            await Task.Delay(60);
        }
        return false;
    }

    private static async Task Guard(BrowserTarget target, Func<bool> active)
    {
        for (int attempt = 0; ; attempt++)
        {
            CheckActive(target, active);
            bool same = false;
            bool retry = false;
            try { same = await Task.Run(() => target.SamePage()); }
            catch (Exception error)
            {
                if (attempt >= 2 || !BrowserTarget.IsRetryableInspectionError(error)) throw;
                retry = true;
            }
            if (!retry)
            {
                CheckActive(target, active);
                if (same) return;
                throw new OperationCanceledException("网页或标签页已变化，已取消填写。");
            }
            await Task.Delay(80);
        }
    }

    private static void CheckActive(BrowserTarget target, Func<bool> active)
    {
        if (!active() || !target.StillForeground())
            throw new OperationCanceledException("前台窗口已切换，已取消填写。");
    }
}
