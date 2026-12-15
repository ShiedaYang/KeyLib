using System;
using System.IO;

internal static class BackupLocation
{
    internal static string DefaultFolder()
    {
        return ChooseFolder(AppDomain.CurrentDomain.BaseDirectory,
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
    }

    internal static string ChooseFolder(string install, string local)
    {
        foreach (string folder in new[] { Path.Combine(install, "Data", "Backups"), Path.Combine(local, "KeyLib", "Backups") })
        {
            try
            {
                Directory.CreateDirectory(folder);
                // An existing folder may be readable but not writable.
                string probe = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp");
                using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
                return folder;
            }
            catch (UnauthorizedAccessException) { }
            catch (IOException) { }
            catch (System.Security.SecurityException) { }
        }
        return null;
    }

    internal static string Suggest(string directory)
    {
        if (directory == null) return null;
        string prefix = Path.Combine(directory, "KeyLib-" + DateTime.Now.ToString("yyyy-MM-dd-HHmmss"));
        string file = prefix + ".softvault";
        for (int index = 2; File.Exists(file) || Directory.Exists(file); index++)
            file = prefix + "-" + index + ".softvault";
        return file;
    }
}
