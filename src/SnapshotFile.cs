using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace RogxPowerDaemon;

// One service writer, many readers. An open stream keeps its own complete revision.
internal static class SnapshotFile
{
    private const FileShare ReadSharing = FileShare.ReadWrite | FileShare.Delete;
    private const FileAttributes Ordinary = FileAttributes.Normal | FileAttributes.Archive | FileAttributes.NotContentIndexed;
    private const AccessControlSections Security = AccessControlSections.Access | AccessControlSections.Owner | AccessControlSections.Group;

    public static FileStream OpenRead(string path) => File.Open(path, FileMode.Open, FileAccess.Read, ReadSharing);

    public static void Publish(string path, byte[] snapshot)
    {
        string temporary = path + ".tmp";
        File.WriteAllBytes(temporary, snapshot);
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                if (!File.Exists(path)) File.Move(temporary, path);
                else if (!TryRename(temporary, path)) File.Replace(temporary, path, null);
                return;
            }
            catch (IOException error) when (attempt < 2 && (error.HResult & 0xffff) is 32 or 33 or 1175 && File.Exists(temporary))
            {
                // An older reader may have opened without delete sharing. Retry only the commit.
                Thread.Sleep(2);
            }
        }
    }

    // ReplaceFile can briefly remove the target name. Use one NTFS rename for ordinary
    // snapshots. Retain ReplaceFile's metadata merge for customized files or older systems.
    private static bool TryRename(string temporary, string path)
    {
        var current = new FileInfo(path);
        var staged = new FileInfo(temporary);
        if ((current.Attributes & ~Ordinary) != 0 || current.Attributes != staged.Attributes) return false;
        var security = current.GetAccessControl(Security);
        if (security.AreAccessRulesProtected || !security.GetSecurityDescriptorBinaryForm().AsSpan()
            .SequenceEqual(staged.GetAccessControl(Security).GetSecurityDescriptorBinaryForm())) return false;

        const int deleteAccess = 0x10000, openExisting = 3, fileRenameInfoEx = 22;
        const int replaceIfExists = 1, posixSemantics = 2;
        using var handle = CreateFileW(temporary, deleteAccess, ReadSharing, IntPtr.Zero, openExisting, 0, IntPtr.Zero);
        if (handle.IsInvalid) throw new IOException("Open staged snapshot", Marshal.GetHRForLastWin32Error());

        // FILE_RENAME_INFO: DWORD flags, aligned null HANDLE, DWORD byte count, UTF-16 absolute path.
        string target = current.FullName;
        int lengthOffset = 2 * IntPtr.Size;
        int nameOffset = lengthOffset + sizeof(int);
        int bytes = Encoding.Unicode.GetByteCount(target);
        var buffer = new byte[nameOffset + bytes + sizeof(char)];
        BitConverter.TryWriteBytes(buffer, replaceIfExists | posixSemantics);
        BitConverter.TryWriteBytes(buffer.AsSpan(lengthOffset), bytes);
        Encoding.Unicode.GetBytes(target, buffer.AsSpan(nameOffset));
        if (SetFileInformationByHandle(handle, fileRenameInfoEx, buffer, buffer.Length)) return true;
        int hr = Marshal.GetHRForLastWin32Error();
        if ((hr & 0xffff) is 1 or 50 or 87 or 120) return false;
        throw new IOException("Rename staged snapshot", hr);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, int access, FileShare share,
        IntPtr attributes, int disposition, int flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int kind, byte[] info, int length);
}
