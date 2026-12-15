using System;
using System.IO;
using System.Security;
using Microsoft.Win32;

// Upgrade cleanup only. No extension registration or communication remains.
internal static class LegacyBrowserCleanup
{
    internal static void Remove(string directory)
    {
        string manifest = Path.GetFullPath(Path.Combine(directory, "browser-host.json"));
        foreach (RegistryView view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
        foreach (string browser in new[] { @"Software\Google\Chrome", @"Software\Microsoft\Edge" })
        {
            try
            {
                using (RegistryKey root = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view))
                using (RegistryKey hosts = root.OpenSubKey(browser + @"\NativeMessagingHosts", true))
                {
                    if (hosts == null) continue;
                    bool owned;
                    using (RegistryKey old = hosts.OpenSubKey("org.softvault.local"))
                    {
                        string registered = old == null ? null : old.GetValue("") as string;
                        owned = !string.IsNullOrEmpty(registered) &&
                            string.Equals(registered, manifest, StringComparison.OrdinalIgnoreCase);
                    }
                    if (owned) hosts.DeleteSubKey("org.softvault.local", false);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (SecurityException) { }
        }
        Delete(manifest);
        Delete(Path.Combine(directory, "browser-options.json"));
    }

    private static void Delete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
