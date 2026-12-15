using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

// Only the digest of an unchanged executable in this process instance is reusable.
// Never cache credentials, input elements, foreground state or browser origins.
internal sealed class ApplicationIdentityCache
{
    private readonly Dictionary<uint, Record> records = new Dictionary<uint, Record>();

    private sealed class Record
    {
        internal long Started;
        internal string Path;
        internal Stamp Version;
        internal readonly object Gate = new object();
        internal string Digest;
    }

    // Both structures are read from the very handle used for SHA-256. FileIdInfo
    // distinguishes replacement files even with equal size and write time.
    [StructLayout(LayoutKind.Sequential)]
    private struct FileId { internal ulong Volume, Low, High; }
    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInfo { internal long Created, Accessed, Written, Changed; internal uint Attributes; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Stamp
    {
        internal FileId Id;
        internal long Written, Changed, Length;
        internal static bool Read(FileStream input, out Stamp stamp)
        {
            BasicInfo info;
            stamp = new Stamp();
            if (!ReadId(input.SafeFileHandle, 18, out stamp.Id, Marshal.SizeOf(typeof(FileId))) ||
                !ReadBasic(input.SafeFileHandle, 0, out info, Marshal.SizeOf(typeof(BasicInfo))) ||
                info.Changed == 0 || (stamp.Id.Low == 0 && stamp.Id.High == 0)) return false;
            stamp.Written = info.Written;
            stamp.Changed = info.Changed;
            stamp.Length = input.Length;
            return true;
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
    private static extern bool ReadId(SafeFileHandle handle, int kind, out FileId value, int size);
    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
    private static extern bool ReadBasic(SafeFileHandle handle, int kind, out BasicInfo value, int size);

    internal string Fingerprint(DesktopTarget target)
    {
        Record record;
        lock (records)
        {
            if (!records.TryGetValue(target.ProcessId, out record) || record.Started != target.StartedTicks ||
                !string.Equals(record.Path, target.Path, StringComparison.OrdinalIgnoreCase))
            {
                if (records.Count >= 64) records.Clear();
                records[target.ProcessId] = record = new Record { Started = target.StartedTicks, Path = target.Path };
            }
        }
        // Automatic and manual popups may race. Only one needs to hash the file.
        lock (record.Gate)
        using (var input = DesktopTarget.OpenExecutable(target.Path))
        {
            Stamp version;
            bool known = Stamp.Read(input, out version);
            if (known && record.Digest != null && version.Equals(record.Version)) return record.Digest;
            record.Digest = null;
            string digest = DesktopTarget.Fingerprint(input);
            if (known)
            {
                record.Version = version;
                record.Digest = digest;
            }
            return digest;
        }
    }

    internal void Clear() { lock (records) records.Clear(); }
}
