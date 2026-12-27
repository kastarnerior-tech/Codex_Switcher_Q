using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using ChatGPT.SwitcherQ.Core;
using ChatGPT.SwitcherQ.Storage;
using Microsoft.Win32.SafeHandles;

namespace ChatGPT.SwitcherQ.Launcher;

/// <summary>
/// Builds a lightweight, branded per-profile executable (&lt;AccountName&gt;.exe) with the profile's
/// custom .ico embedded directly in its PE RT_GROUP_ICON resource.
/// Flat runtime DLLs/PAKs are mirrored once into a shared user-owned cache and hardlinked into
/// each profile launcher (0 extra bytes per profile), while subdirectories use NTFS Directory
/// Junctions pointing into the official OpenAI.Codex package (0 extra bytes, no admin needed).
/// This makes Refract, stock Windows 11 Taskbar, Alt-Tab, Task Manager, and Volume Mixer all
/// display the profile's unique icon and account name natively.
/// </summary>
public static class ProfileExecutableBuilder
{
    private const uint LOAD_LIBRARY_AS_DATAFILE = 0x00000002;
    private const int RT_ICON = 3;
    private const int RT_GROUP_ICON = 14;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;
    private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
    private const uint FSCTL_SET_REPARSE_POINT = 0x000900A4;
    private const uint IO_REPARSE_TAG_MOUNT_POINT = 0xA0000003;

    private static readonly object RuntimeGate = new();

    private delegate bool EnumResNameProc(IntPtr hModule, IntPtr lpszType, IntPtr lpszName, IntPtr lParam);
    private delegate bool EnumResLangProc(IntPtr hModule, IntPtr lpszType, IntPtr lpszName, ushort wIDLanguage, IntPtr lParam);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadLibraryEx(string lpFileName, IntPtr hFile, uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FreeLibrary(IntPtr hModule);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool EnumResourceNames(IntPtr hModule, IntPtr lpszType, EnumResNameProc lpEnumFunc, IntPtr lParam);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool EnumResourceLanguages(IntPtr hModule, IntPtr lpszType, IntPtr lpszName, EnumResLangProc lpEnumFunc, IntPtr lParam);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr BeginUpdateResource(string pFileName, bool bDeleteExistingResources);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool UpdateResource(IntPtr hUpdate, IntPtr lpType, IntPtr lpName, ushort wLanguage, byte[]? lpData, uint cbData);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool UpdateResource(IntPtr hUpdate, IntPtr lpType, string lpName, ushort wLanguage, byte[]? lpData, uint cbData);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool EndUpdateResource(IntPtr hUpdate, bool fDiscard);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateHardLink(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes,
        uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice, uint dwIoControlCode, byte[] lpInBuffer, uint nInBufferSize,
        IntPtr lpOutBuffer, uint nOutBufferSize, out uint lpBytesReturned, IntPtr lpOverlapped);

    public static string? EnsureProfileExecutable(
        AppLayout layout,
        ChatGptInstallation install,
        ProfileRecord profile,
        string iconIcoPath,
        SwitcherLogger logger)
    {
        if (string.IsNullOrWhiteSpace(install.DirectChatGptExePath) || !File.Exists(install.DirectChatGptExePath))
            return null;
        if (string.IsNullOrWhiteSpace(iconIcoPath) || !File.Exists(iconIcoPath))
            return null;

        var appDir = Path.GetDirectoryName(install.DirectChatGptExePath)!;
        var versionKey = !string.IsNullOrWhiteSpace(install.Version) ? install.Version : "current";
        var pkgId = install.PackageFullName ?? install.DirectChatGptExePath;

        string cacheDir;
        string exeFileName;
        string binHash;
        string launcherRoot;
        string launcherDir;
        string exePath;

        lock (RuntimeGate)
        {
            cacheDir = EnsureSharedRuntimeCache(layout, appDir, versionKey, pkgId, logger);

            exeFileName = AppLayout.SanitizeExeFileName(profile.DisplayName, profile.Id);
            var iconTicks = 0L;
            try { iconTicks = File.GetLastWriteTimeUtc(iconIcoPath).Ticks; } catch { }
            binHash = ComputeShortHash($"{pkgId}|{exeFileName}|{Path.GetFileName(iconIcoPath)}|{iconTicks}");

            launcherRoot = layout.GetProfileLauncherRoot(profile.Id);
            launcherDir = Path.Combine(launcherRoot, binHash);
            exePath = Path.Combine(launcherDir, exeFileName);
            var readyPath = Path.Combine(launcherDir, ".ready");

            if (File.Exists(exePath) && File.Exists(readyPath))
            {
                PruneOldSiblingDirs(launcherRoot, binHash);
                return exePath;
            }

            Directory.CreateDirectory(launcherDir);

            // Hardlink shared flat runtime DLLs/PAKs (fallback to copy if cross-volume).
            foreach (var srcFile in Directory.GetFiles(cacheDir))
            {
                var name = Path.GetFileName(srcFile);
                if (string.Equals(name, ".ready", StringComparison.OrdinalIgnoreCase)) continue;
                var dstFile = Path.Combine(launcherDir, name);
                if (File.Exists(dstFile)) continue;
                if (!CreateHardLink(dstFile, srcFile, IntPtr.Zero))
                    File.Copy(srcFile, dstFile, overwrite: true);
            }

            // NTFS Directory Junctions for subdirectories (resources, locales, gen, etc.).
            foreach (var srcSubDir in Directory.GetDirectories(appDir))
            {
                var dirName = Path.GetFileName(srcSubDir);
                var dstSubDir = Path.Combine(launcherDir, dirName);
                if (Directory.Exists(dstSubDir)) continue;
                CreateJunction(dstSubDir, srcSubDir);
            }

            var tmpExe = exePath + ".tmp";
            File.Copy(install.DirectChatGptExePath, tmpExe, overwrite: true);
            PatchExeIcon(tmpExe, iconIcoPath);
            File.Move(tmpExe, exePath, overwrite: true);
            File.WriteAllText(readyPath, binHash);

            PruneOldSiblingDirs(launcherRoot, binHash);
            logger.Info($"Prepared branded executable for {profile.Id}: {exeFileName} ({binHash})");
            return exePath;
        }
    }

    private static string EnsureSharedRuntimeCache(
        AppLayout layout,
        string appDir,
        string versionKey,
        string pkgId,
        SwitcherLogger logger)
    {
        Directory.CreateDirectory(layout.RuntimeCacheDirectory);
        var cacheDir = layout.GetRuntimeVersionDir(versionKey);
        var readyPath = Path.Combine(cacheDir, ".ready");

        if (File.Exists(readyPath))
        {
            try
            {
                if (string.Equals(File.ReadAllText(readyPath).Trim(), pkgId, StringComparison.OrdinalIgnoreCase))
                {
                    PruneOldSiblingDirs(layout.RuntimeCacheDirectory, Path.GetFileName(cacheDir));
                    return cacheDir;
                }
            }
            catch { }
        }

        Directory.CreateDirectory(cacheDir);
        foreach (var srcFile in Directory.GetFiles(appDir))
        {
            var name = Path.GetFileName(srcFile);
            if (string.Equals(name, "ChatGPT.exe", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "Codex.exe", StringComparison.OrdinalIgnoreCase))
                continue;

            var dstFile = Path.Combine(cacheDir, name);
            var srcInfo = new FileInfo(srcFile);
            if (File.Exists(dstFile))
            {
                var dstInfo = new FileInfo(dstFile);
                if (dstInfo.Length == srcInfo.Length && dstInfo.LastWriteTimeUtc == srcInfo.LastWriteTimeUtc)
                    continue;
            }
            File.Copy(srcFile, dstFile, overwrite: true);
            try { File.SetLastWriteTimeUtc(dstFile, srcInfo.LastWriteTimeUtc); } catch { }
        }

        File.WriteAllText(readyPath, pkgId);
        PruneOldSiblingDirs(layout.RuntimeCacheDirectory, Path.GetFileName(cacheDir));
        logger.Info($"Prepared shared runtime cache for {versionKey}");
        return cacheDir;
    }

    public static void PatchExeIcon(string exePath, string icoPath)
    {
        var strGroups = new List<(string Name, ushort Lang)>();
        var intGroups = new List<(ushort Id, ushort Lang)>();
        var intIcons = new List<(ushort Id, ushort Lang)>();

        var hMod = LoadLibraryEx(exePath, IntPtr.Zero, LOAD_LIBRARY_AS_DATAFILE);
        if (hMod == IntPtr.Zero)
            throw new InvalidOperationException($"LoadLibraryEx failed for {exePath} (err={Marshal.GetLastWin32Error()})");
        try
        {
            EnumResourceNames(hMod, (IntPtr)RT_GROUP_ICON, (m, t, name, _) =>
            {
                var isInt = (name.ToInt64() >> 16) == 0;
                if (isInt)
                {
                    var id = (ushort)name.ToInt64();
                    EnumResourceLanguages(m, t, name, (_, _, _, lang, _) => { intGroups.Add((id, lang)); return true; }, IntPtr.Zero);
                }
                else
                {
                    var s = Marshal.PtrToStringUni(name);
                    if (!string.IsNullOrEmpty(s))
                        EnumResourceLanguages(m, t, name, (_, _, _, lang, _) => { strGroups.Add((s, lang)); return true; }, IntPtr.Zero);
                }
                return true;
            }, IntPtr.Zero);

            EnumResourceNames(hMod, (IntPtr)RT_ICON, (m, t, name, _) =>
            {
                if ((name.ToInt64() >> 16) == 0)
                {
                    var id = (ushort)name.ToInt64();
                    EnumResourceLanguages(m, t, name, (_, _, _, lang, _) => { intIcons.Add((id, lang)); return true; }, IntPtr.Zero);
                }
                return true;
            }, IntPtr.Zero);
        }
        finally
        {
            FreeLibrary(hMod);
        }

        var icoBytes = File.ReadAllBytes(icoPath);
        if (icoBytes.Length < 6)
            throw new InvalidOperationException("Invalid ICO file (too short).");
        var count = BitConverter.ToUInt16(icoBytes, 4);
        if (count == 0 || icoBytes.Length < 6 + count * 16)
            throw new InvalidOperationException("Invalid ICO file directory.");

        var hUpd = BeginUpdateResource(exePath, false);
        if (hUpd == IntPtr.Zero)
            throw new InvalidOperationException($"BeginUpdateResource failed (err={Marshal.GetLastWin32Error()})");

        var committed = false;
        try
        {
            foreach (var (name, lang) in strGroups)
                UpdateResource(hUpd, (IntPtr)RT_GROUP_ICON, name, lang, null, 0);
            foreach (var (id, lang) in intGroups)
                UpdateResource(hUpd, (IntPtr)RT_GROUP_ICON, (IntPtr)id, lang, null, 0);
            foreach (var (id, lang) in intIcons)
                UpdateResource(hUpd, (IntPtr)RT_ICON, (IntPtr)id, lang, null, 0);

            var targetLang = strGroups.Count > 0 ? strGroups[0].Lang : (intGroups.Count > 0 ? intGroups[0].Lang : (ushort)1033);

            using var ms = new MemoryStream();
            using (var bw = new BinaryWriter(ms, Encoding.Default, leaveOpen: true))
            {
                bw.Write((ushort)0);
                bw.Write((ushort)1);
                bw.Write(count);

                for (var i = 0; i < count; i++)
                {
                    var off = 6 + i * 16;
                    var iconId = (ushort)(i + 1);
                    var bytesInRes = BitConverter.ToUInt32(icoBytes, off + 8);
                    var imgOff = BitConverter.ToUInt32(icoBytes, off + 12);
                    if (imgOff + bytesInRes > icoBytes.Length)
                        throw new InvalidOperationException("Corrupted ICO image offset.");

                    var imgData = new byte[bytesInRes];
                    Buffer.BlockCopy(icoBytes, (int)imgOff, imgData, 0, (int)bytesInRes);

                    if (!UpdateResource(hUpd, (IntPtr)RT_ICON, (IntPtr)iconId, targetLang, imgData, bytesInRes))
                        throw new InvalidOperationException($"UpdateResource RT_ICON failed (err={Marshal.GetLastWin32Error()})");

                    bw.Write(icoBytes[off + 0]);
                    bw.Write(icoBytes[off + 1]);
                    bw.Write(icoBytes[off + 2]);
                    bw.Write(icoBytes[off + 3]);
                    bw.Write(BitConverter.ToUInt16(icoBytes, off + 4));
                    bw.Write(BitConverter.ToUInt16(icoBytes, off + 6));
                    bw.Write(bytesInRes);
                    bw.Write(iconId);
                }
            }

            var grpBytes = ms.ToArray();
            bool ok;
            if (intGroups.Count > 0)
                ok = UpdateResource(hUpd, (IntPtr)RT_GROUP_ICON, (IntPtr)intGroups[0].Id, targetLang, grpBytes, (uint)grpBytes.Length);
            else if (strGroups.Count > 0)
                ok = UpdateResource(hUpd, (IntPtr)RT_GROUP_ICON, strGroups[0].Name, targetLang, grpBytes, (uint)grpBytes.Length);
            else
                ok = UpdateResource(hUpd, (IntPtr)RT_GROUP_ICON, "IDR_MAINFRAME", targetLang, grpBytes, (uint)grpBytes.Length);

            if (!ok)
                throw new InvalidOperationException($"UpdateResource RT_GROUP_ICON failed (err={Marshal.GetLastWin32Error()})");

            if (!EndUpdateResource(hUpd, false))
                throw new InvalidOperationException($"EndUpdateResource failed (err={Marshal.GetLastWin32Error()})");
            committed = true;
        }
        finally
        {
            if (!committed)
            {
                try { EndUpdateResource(hUpd, true); } catch { }
            }
        }
    }

    public static void CreateJunction(string junctionPath, string targetDir)
    {
        var fullTarget = Path.GetFullPath(targetDir).TrimEnd('\\');
        if (Directory.Exists(junctionPath))
        {
            var attrs = File.GetAttributes(junctionPath);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
                Directory.Delete(junctionPath, recursive: false);
            else
                throw new InvalidOperationException($"Cannot create junction; non-reparse directory already exists: {junctionPath}");
        }

        Directory.CreateDirectory(junctionPath);
        var created = false;
        try
        {
            var substituteName = fullTarget.StartsWith(@"\??\", StringComparison.Ordinal)
                ? fullTarget
                : @"\??\" + fullTarget;
            var substituteBytes = Encoding.Unicode.GetBytes(substituteName);
            var printBytes = Encoding.Unicode.GetBytes(fullTarget);

            var pathBufferLen = substituteBytes.Length + 2 + printBytes.Length + 2;
            var reparseDataLen = 8 + pathBufferLen;
            var totalLen = 8 + reparseDataLen;
            var buffer = new byte[totalLen];

            BitConverter.GetBytes(IO_REPARSE_TAG_MOUNT_POINT).CopyTo(buffer, 0);
            BitConverter.GetBytes((ushort)reparseDataLen).CopyTo(buffer, 4);
            // Reserved at offset 6 = 0
            BitConverter.GetBytes((ushort)0).CopyTo(buffer, 8); // SubstituteNameOffset
            BitConverter.GetBytes((ushort)substituteBytes.Length).CopyTo(buffer, 10); // SubstituteNameLength
            BitConverter.GetBytes((ushort)(substituteBytes.Length + 2)).CopyTo(buffer, 12); // PrintNameOffset
            BitConverter.GetBytes((ushort)printBytes.Length).CopyTo(buffer, 14); // PrintNameLength

            Buffer.BlockCopy(substituteBytes, 0, buffer, 16, substituteBytes.Length);
            Buffer.BlockCopy(printBytes, 0, buffer, 16 + substituteBytes.Length + 2, printBytes.Length);

            using var handle = CreateFile(
                junctionPath,
                GENERIC_WRITE,
                0,
                IntPtr.Zero,
                OPEN_EXISTING,
                FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT,
                IntPtr.Zero);

            if (handle.IsInvalid)
                throw new InvalidOperationException($"CreateFile failed for junction {junctionPath} (err={Marshal.GetLastWin32Error()})");

            if (!DeviceIoControl(handle, FSCTL_SET_REPARSE_POINT, buffer, (uint)buffer.Length, IntPtr.Zero, 0, out _, IntPtr.Zero))
                throw new InvalidOperationException($"DeviceIoControl FSCTL_SET_REPARSE_POINT failed (err={Marshal.GetLastWin32Error()})");

            created = true;
        }
        finally
        {
            if (!created)
            {
                try { Directory.Delete(junctionPath, recursive: false); } catch { }
            }
        }
    }

    /// <summary>
    /// Safely deletes a launcher directory containing NTFS junctions WITHOUT ever recursing into junction targets.
    /// </summary>
    public static void SafeDeleteDirectory(string directoryPath)
    {
        if (!Directory.Exists(directoryPath)) return;

        var rootAttrs = File.GetAttributes(directoryPath);
        if ((rootAttrs & FileAttributes.ReparsePoint) != 0)
        {
            Directory.Delete(directoryPath, recursive: false);
            return;
        }

        // Iterative post-order traversal skipping recursion into reparse points.
        var toVisit = new Stack<string>();
        var normalDirs = new Stack<string>();
        toVisit.Push(directoryPath);

        while (toVisit.Count > 0)
        {
            var cur = toVisit.Pop();
            normalDirs.Push(cur);

            foreach (var entry in Directory.EnumerateFileSystemEntries(cur))
            {
                var attrs = File.GetAttributes(entry);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    if ((attrs & FileAttributes.Directory) != 0)
                        Directory.Delete(entry, recursive: false);
                    else
                        File.Delete(entry);
                    continue;
                }

                if ((attrs & FileAttributes.Directory) != 0)
                {
                    toVisit.Push(entry);
                }
                else
                {
                    if ((attrs & FileAttributes.ReadOnly) != 0)
                        File.SetAttributes(entry, attrs & ~FileAttributes.ReadOnly);
                    File.Delete(entry);
                }
            }
        }

        while (normalDirs.Count > 0)
        {
            var dir = normalDirs.Pop();
            var attrs = File.GetAttributes(dir);
            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(dir, attrs & ~FileAttributes.ReadOnly);
            Directory.Delete(dir, recursive: false);
        }
    }

    public static void SafeDeleteProfileLaunchers(AppLayout layout, string profileId)
    {
        try
        {
            SafeDeleteDirectory(layout.GetProfileLauncherRoot(profileId));
        }
        catch { }
    }

    private static void PruneOldSiblingDirs(string parentDir, string keepDirName)
    {
        try
        {
            if (!Directory.Exists(parentDir)) return;
            foreach (var dir in Directory.GetDirectories(parentDir))
            {
                var name = Path.GetFileName(dir);
                if (string.Equals(name, keepDirName, StringComparison.OrdinalIgnoreCase)) continue;
                try { SafeDeleteDirectory(dir); } catch { }
            }
        }
        catch { }
    }

    private static string ComputeShortHash(string input)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input ?? string.Empty));
        return Convert.ToHexStringLower(bytes)[..8];
    }
}
