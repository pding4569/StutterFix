using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace StutterFix
{
    // A timestamp and length alone cannot tell a same-size replacement
    // from the file we read. Limit the no-reread path to local NTFS handles.
    internal readonly struct LevelFileStamp
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct BasicInfo
        {
            internal long Created, Accessed, Written, Changed;
            internal uint Attributes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FileId
        {
            internal ulong Volume, Low, High;
        }

        private readonly BasicInfo basic;
        private readonly FileId id;
        private readonly long length;

        private LevelFileStamp(BasicInfo basic, FileId id, long length)
        { this.basic = basic; this.id = id; this.length = length; }

        internal bool Valid => basic.Changed != 0;

        internal bool Matches(LevelFileStamp other) => Valid && other.Valid
            && id.Volume == other.id.Volume && id.Low == other.id.Low && id.High == other.id.High
            && basic.Created == other.basic.Created && basic.Written == other.basic.Written
            && basic.Changed == other.basic.Changed && length == other.length;

        internal static LevelFileStamp ReadPath(string path, bool checkVolume)
        {
            try
            {
                using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1))
                    return Read(file, checkVolume);
            }
            catch { return default; }
        }

        internal static LevelFileStamp Read(FileStream stream, bool checkVolume)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return default;
            try
            {
                var handle = stream.SafeFileHandle;
                if (checkVolume)
                {
                    var fs = new StringBuilder(16);
                    const uint volumeNameGuid = 1;
                    if (GetFinalPathNameByHandle(handle, IntPtr.Zero, 0, volumeNameGuid) == 0
                        || !GetVolumeInformationByHandle(handle, IntPtr.Zero, 0, out _, out _, out _, fs, (uint)fs.Capacity)
                        || !fs.ToString().Equals("NTFS", StringComparison.OrdinalIgnoreCase)) return default;
                }

                if (!GetBasicInfo(handle, 0, out var basic, (uint)Marshal.SizeOf<BasicInfo>())
                    || !GetFileId(handle, 18, out var id, (uint)Marshal.SizeOf<FileId>())) return default;
                return new LevelFileStamp(basic, id, stream.Length);
            }
            catch { return default; }
        }

        [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetBasicInfo(SafeFileHandle handle, int infoClass, out BasicInfo info, uint size);
        [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileId(SafeFileHandle handle, int infoClass, out FileId id, uint size);
        [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", ExactSpelling = true)]
        private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, IntPtr path, uint length, uint flags);
        [DllImport("kernel32.dll", EntryPoint = "GetVolumeInformationByHandleW", CharSet = CharSet.Unicode, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetVolumeInformationByHandle(SafeFileHandle handle, IntPtr volumeName, uint volumeNameSize,
            out uint serial, out uint maxName, out uint flags, StringBuilder fs, uint fsSize);
    }
}
