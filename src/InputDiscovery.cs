using System;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Automation;

// Chromium and embedded web views populate their accessibility trees lazily.
// Never turn a partial first snapshot into a decision to type into a field.
internal static class InputDiscovery
{
    private static readonly string[] Excluded = { "captcha", "one-time", "one time", "otp", "verification", "验证码", "校验码", "动态码", "搜索", "search", "first name", "last name", "姓名" };

    internal static string Description(AutomationElement element)
    {
        var info = element.Current;
        return (info.Name ?? "") + " " + (info.AutomationId ?? "") + " " + (info.HelpText ?? "");
    }

    internal static bool IsUsernameCandidate(AutomationElement element)
    {
        string description = Description(element);
        return !Excluded.Any(word => description.IndexOf(word, StringComparison.OrdinalIgnoreCase) >= 0);
    }

    internal static async Task<T> Wait<T>(Func<T> read, Func<T, string> identity,
        Func<T, int> settleMilliseconds, Func<bool> active)
    {
        var clock = Stopwatch.StartNew();
        string previous = null;
        long stableSince = 0;
        Exception lastError = null;
        while (clock.ElapsedMilliseconds < 2200)
        {
            if (!active()) throw new OperationCanceledException();
            try
            {
                var snapshot = await Task.Run(() =>
                {
                    T value = read();
                    return Tuple.Create(value, identity(value), settleMilliseconds(value));
                });
                if (!active()) throw new OperationCanceledException();
                if (snapshot.Item2 != previous)
                {
                    previous = snapshot.Item2;
                    stableSince = clock.ElapsedMilliseconds;
                }
                else if (clock.ElapsedMilliseconds >= snapshot.Item3 &&
                    clock.ElapsedMilliseconds - stableSince >= 120)
                    return snapshot.Item1;
                lastError = null;
            }
            catch (Exception error)
            {
                if (!BrowserTarget.IsRetryableInspectionError(error)) throw;
                lastError = error;
                previous = null;
            }
            await Task.Delay(100);
        }
        if (!active()) throw new OperationCanceledException();
        throw lastError ?? new InvalidOperationException("输入框仍在加载，请稍后重试。");
    }

    internal static string Identity(AutomationElement element)
    {
        return element == null ? "-" : string.Join(",", element.GetRuntimeId().Select(id => id.ToString()));
    }

    internal static Rectangle Bounds(AutomationElement element)
    {
        var rect = element.Current.BoundingRectangle;
        return rect.IsEmpty ? Rectangle.Empty : Rectangle.FromLTRB((int)Math.Floor(rect.Left),
            (int)Math.Floor(rect.Top), (int)Math.Ceiling(rect.Right), (int)Math.Ceiling(rect.Bottom));
    }
}

internal static class PopupPlacement
{
    internal static async Task<Rectangle> Capture(IntPtr window, Func<bool> active, int timeoutMilliseconds)
    {
        // Use the current field when available. A cold provider can require a full
        // enumeration before it exposes focus.
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < timeoutMilliseconds)
        {
            if (!active()) throw new OperationCanceledException();
            try
            {
                var lookup = Task.Run(() => FindInput(window));
                int remaining = Math.Max(1, timeoutMilliseconds - (int)clock.ElapsedMilliseconds);
                if (await Task.WhenAny(lookup, Task.Delay(remaining)) != lookup) return Rectangle.Empty;
                Rectangle bounds = await lookup;
                if (!bounds.IsEmpty) return bounds;
            }
            catch (Exception error)
            {
                if (!BrowserTarget.IsRetryableInspectionError(error)) throw;
            }
            await Task.Delay(100);
        }
        return Rectangle.Empty;
    }

    private static Rectangle FindInput(IntPtr window)
    {
        var root = AutomationElement.FromHandle(window);
        var focused = AutomationElement.FocusedElement;
        if (focused != null && focused.Current.ControlType == ControlType.Edit &&
            focused.Current.ClassName != "OmniboxViewViews" && BrowserTarget.Visible(focused))
        {
            for (var node = focused; node != null; node = TreeWalker.RawViewWalker.GetParent(node))
                if (Automation.Compare(node, root)) return InputDiscovery.Bounds(focused);
        }
        var edits = root.FindAll(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit));
        var fields = edits.Cast<AutomationElement>().Where(element =>
            BrowserTarget.Visible(element) && element.Current.IsKeyboardFocusable &&
            element.Current.ClassName != "OmniboxViewViews").ToList();
        focused = AutomationElement.FocusedElement;
        var selected = fields.FirstOrDefault(element => focused != null && Automation.Compare(element, focused));
        if (selected != null) return InputDiscovery.Bounds(selected);
        var passwords = fields.Where(element => element.Current.IsPassword).ToList();
        var plain = fields.Where(element => !element.Current.IsPassword).ToList();
        if (passwords.Count == 1) return InputDiscovery.Bounds(plain.Count == 1 ? plain[0] : passwords[0]);
        return plain.Count == 1 ? InputDiscovery.Bounds(plain[0]) : Rectangle.Empty;
    }

    internal static Rectangle InWindowCoordinates(IntPtr popup, Rectangle physical)
    {
        if (physical.IsEmpty) return physical;
        var first = new Point(physical.Left, physical.Top);
        var last = new Point(physical.Right, physical.Bottom);
        if (!PhysicalToLogicalPointForPerMonitorDPI(popup, ref first) ||
            !PhysicalToLogicalPointForPerMonitorDPI(popup, ref last)) return physical;
        return Rectangle.FromLTRB(first.X, first.Y, last.X, last.Y);
    }

    internal static Rectangle WindowBounds(IntPtr target)
    {
        WindowRect rect;
        return GetWindowRect(target, out rect) ? Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom) : Rectangle.Empty;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowRect { internal int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out WindowRect rect);
    [DllImport("user32.dll")] private static extern bool PhysicalToLogicalPointForPerMonitorDPI(IntPtr window, ref Point point);

    internal static Point Locate(Rectangle anchor, Size size, Rectangle area)
    {
        const int gap = 8;
        int x = anchor.Left;
        int y = anchor.Bottom + gap;
        if (y + size.Height > area.Bottom)
        {
            if (anchor.Top - gap - size.Height >= area.Top) y = anchor.Top - gap - size.Height;
            else
            {
                // Use a side when neither vertical side can fit without covering the field.
                x = anchor.Right + gap + size.Width <= area.Right ? anchor.Right + gap : anchor.Left - gap - size.Width;
                y = anchor.Top;
            }
        }
        return new Point(Math.Max(area.Left, Math.Min(x, area.Right - size.Width)),
            Math.Max(area.Top, Math.Min(y, area.Bottom - size.Height)));
    }
}
