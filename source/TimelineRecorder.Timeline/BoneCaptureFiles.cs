using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using Microsoft.Win32.SafeHandles;

namespace TimelineRecorder.Timeline;

internal static class BoneCaptureFiles
{
    internal static FileStream OpenForDeletion(string path) =>
        new FileInfo(path).Create(FileMode.Open, FileSystemRights.Read | FileSystemRights.Delete,
            FileShare.Read, 64 * 1024, FileOptions.SequentialScan, null);

    internal static FileStream CreateTemporaryArchive(string path)
    {
        if (!OperatingSystem.IsWindows())
            return new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        var file = new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Read | FileSystemRights.Write | FileSystemRights.Delete,
            FileShare.None, 64 * 1024, FileOptions.SequentialScan, null);
        try
        {
            // An interrupted Windows process closes the handle and discards its unpublished archive.
            SetDeleteOnClose(file.SafeFileHandle, true);
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    internal static void SetDeleteOnClose(SafeFileHandle file, bool delete)
    {
        // FILE_DISPOSITION_INFO.DeleteFile is a one-byte BOOLEAN. The same handle owns the checked file.
        const int FileDispositionInfo = 4;
        byte disposition = delete ? (byte)1 : (byte)0;
        if (!SetFileInformationByHandle(file, FileDispositionInfo, ref disposition, sizeof(byte)))
            throw new IOException("无法更新骨骼缓存文件的删除状态。", new Win32Exception(Marshal.GetLastWin32Error()));
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int informationClass, ref byte value, uint size);
}
