using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading;
using Microsoft.Win32.SafeHandles;

internal static class OutputPathGuard
{
    private const int FileIdInfo = 18;
    private const int FileBasicInfo = 0;
    private const uint OpenExisting = 3;
    private const uint ShareReadWriteDelete = 7;
    private const uint BackupSemantics = 0x02000000;
    private const string OriginalMessage = "Choose a different filename. Spektrafilm cannot replace the original image.";

    internal static string Validate(string destination, string original) => Approve(destination, original).Path;

    internal static ApprovedDestination Approve(string destination, string original) =>
        new OriginalFile(original).Approve(destination);

    internal static bool AtOrBelow(string directory, string root)
    {
        var path = System.IO.Path.TrimEndingDirectorySeparator(directory);
        var basePath = System.IO.Path.TrimEndingDirectorySeparator(root);
        if (SamePath(path, basePath)) return true;
        var prefix = System.IO.Path.EndsInDirectorySeparator(basePath) ? basePath : basePath + System.IO.Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    internal sealed record DirectoryIdentity(string FinalName, FileIdentity? FileId);
    internal sealed record FileStamp(FileIdentity Identity, ulong Length, ulong LastWrite, long ChangeTime,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Sha256 = null);
    internal sealed record OverwriteApproval(DirectoryIdentity Folder, FileStamp? Prior);

    internal static bool IsDirectDirectory(string path, DirectoryIdentity identity)
    {
        var finalName = identity.FinalName;
        if (finalName.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            finalName = @"\\" + finalName[8..];
        else if (finalName.StartsWith(@"\\?\", StringComparison.Ordinal))
            finalName = finalName[4..];
        return SamePath(Path.TrimEndingDirectorySeparator(path), Path.TrimEndingDirectorySeparator(finalName));
    }

    internal static DirectoryIdentity CaptureDirectory(string path)
    {
        var info = Describe(path)!;
        if (!info.IsDirectory) throw new IOException("Choose an existing output folder.");
        return new(info.FinalName, info.Identity);
    }

    internal static DirectoryIdentity PrepareRecipeRoot(string root, bool create, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        if (!create) return CaptureDirectory(root);

        // Pin the nearest existing ancestor before applying the same component
        // checks used for a recipe's relative subfolders.
        var ancestor = root;
        while (Describe(ancestor, allowMissing: true) is null)
        {
            stop.ThrowIfCancellationRequested();
            ancestor = Path.GetDirectoryName(ancestor)
                ?? throw new IOException("Choose a recipe folder below an available drive or share.");
        }
        var identity = CaptureDirectory(ancestor);
        if (!IsDirectDirectory(ancestor, identity))
            throw new IOException("The missing recipe folder is reached through a redirected path. Choose another output folder.");
        if (!SamePath(ancestor, root))
            PrepareRecipeSubfolder(ancestor, identity, Path.GetRelativePath(ancestor, root), stop);
        VerifyDirectory(ancestor, identity);
        var prepared = CaptureDirectory(root);
        if (!IsDirectDirectory(root, prepared))
            throw new IOException("The recipe output folder redirects outside its expected location.");
        return prepared;
    }

    internal static void PrepareRecipeSubfolder(string root, DirectoryIdentity identity, string relative, CancellationToken stop)
    {
        if (SpektraExport.RecipeSubfolder(relative) != relative)
            throw new IOException("The Export Recipe returned an invalid output subfolder.");
        var approved = VerifyDirectory(root, identity);
        var current = approved.FinalName;
        foreach (var component in relative.Split(System.IO.Path.DirectorySeparatorChar))
        {
            stop.ThrowIfCancellationRequested();
            var candidate = System.IO.Path.Combine(current, component);
            var folder = Describe(candidate, allowMissing: true);
            if (folder is null)
            {
                Directory.CreateDirectory(candidate);
                folder = Describe(candidate)!;
            }
            if (!folder.IsDirectory || !SamePath(candidate, folder.FinalName))
                throw new IOException("A recipe subfolder redirects outside its expected location. Choose another output folder.");
            current = folder.FinalName;
        }
    }

    private static DirectoryIdentity VerifyDirectory(string current, DirectoryIdentity approved)
    {
        var observed = CaptureDirectory(current);
        if (!SamePath(observed.FinalName, approved.FinalName) || observed.FileId != approved.FileId)
            throw new IOException("The approved output folder has changed.");
        return observed;
    }

    internal static void VerifyBatchFolder(string folder, string root, DirectoryIdentity identity) =>
        VerifyBatchFolder(folder, root, identity, CaptureDirectory(folder).FinalName);

    private static void VerifyBatchFolder(string folder, string root, DirectoryIdentity identity, string finalFolder)
    {
        var approved = VerifyDirectory(root, identity);
        var relative = System.IO.Path.GetRelativePath(root, folder);
        var expected = relative == "." ? approved.FinalName : System.IO.Path.Combine(approved.FinalName, relative);
        if (!AtOrBelow(folder, root) || !AtOrBelow(finalFolder, approved.FinalName) || !SamePath(finalFolder, expected))
            throw new IOException("The output folder changed or contains a redirected recipe subfolder.");
    }

    internal sealed class OriginalFile
    {
        private readonly PathInfo captured;

        internal OriginalFile(string path)
        {
            Path = System.IO.Path.GetFullPath(path);
            captured = Describe(Path, readChangeTime: true)!;
            if (captured.IsDirectory) throw new IOException("Capture One’s original image is a folder.");
        }

        internal string Path { get; }
        internal FileIdentity? Identity => captured.Identity;
        internal ApprovedDestination Approve(string destination) => new(destination, this);
        internal ApprovedDestination ApproveInBatch(string destination, string root, DirectoryIdentity identity) =>
            new(destination, this, (root, identity));

        internal FileStream OpenRead()
        {
            var stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read,
                128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            try
            {
                ReadCurrent();
                return stream;
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        internal PathInfo ReadCurrent()
        {
            var current = Describe(Path, allowMissing: true, readChangeTime: true);
            if (current is null || current.IsDirectory || !SameObject(current, captured)
                || !SamePath(current.FinalName, captured.FinalName) || current.Length != captured.Length
                || current.LastWrite != captured.LastWrite || current.ChangeTime != captured.ChangeTime)
                throw new IOException("The original image file changed. Reopen Export to check the new source.");
            return current;
        }
    }

    internal sealed class ApprovedDestination
    {
        private readonly OriginalFile original;
        private readonly string selectedDirectory;
        private readonly string resolvedDestination;
        private readonly PathInfo directory;
        private readonly PathInfo? existing;
        private readonly string? existingDigest;

        internal ApprovedDestination(string destination, OriginalFile original, (string Path, DirectoryIdentity Identity)? approvedRoot = null)
        {
            Path = System.IO.Path.GetFullPath(destination);
            this.original = original;
            if (SamePath(Path, original.Path)) throw new IOException(OriginalMessage);

            selectedDirectory = System.IO.Path.GetDirectoryName(Path) ?? throw new IOException("The output folder is unavailable.");
            var source = original.ReadCurrent();
            directory = Describe(selectedDirectory)!;
            if (!directory.IsDirectory)
                throw new IOException("Choose a file in an existing output folder.");
            if (approvedRoot is { } batch)
                VerifyBatchFolder(selectedDirectory, batch.Path, batch.Identity, directory.FinalName);
            resolvedDestination = System.IO.Path.Combine(directory.FinalName, System.IO.Path.GetFileName(Path));
            existing = Describe(Path, allowMissing: true, readChangeTime: true);
            CheckOriginal(source, existing);
            if (existing is not null)
                existingDigest = ReadExistingDigest(existing, CancellationToken.None);
        }

        internal string Path { get; }
        internal bool AlreadyExists => existing is not null;
        internal bool IsDirectExistingFile => existing?.Identity is not null
            && IsDirectDirectory(selectedDirectory, new(directory.FinalName, directory.Identity))
            && SamePath(existing.FinalName, resolvedDestination);

        internal OverwriteApproval CaptureOverwrite(IReadOnlySet<FileIdentity>? originals = null)
        {
            var parent = new DirectoryIdentity(directory.FinalName, directory.Identity);
            if (parent.FileId is null || !IsDirectDirectory(selectedDirectory, parent))
                throw new IOException("Choose a directly accessible folder for recipe Overwrite.");
            if (existing is null) return new(parent, null);
            if (!IsDirectExistingFile || existing.Identity is not { } id || existing.ChangeTime is not { } change)
                throw new IOException("The existing recipe output cannot be verified for Overwrite.");
            if (originals?.Contains(id) == true)
                throw new IOException(OriginalMessage);
            return new(parent, new(id, existing.Length, existing.LastWrite, change, existingDigest));
        }

        internal void VerifyOverwrite(OverwriteApproval approval, ExportPublication? predecessor, CancellationToken stop)
        {
            stop.ThrowIfCancellationRequested();
            var observed = CaptureOverwrite();
            if (!SamePath(observed.Folder.FinalName, approval.Folder.FinalName) || observed.Folder.FileId != approval.Folder.FileId)
                throw new IOException("The approved Overwrite folder changed.");
            var prior = observed.Prior;
            // Preserve the metadata comparison for plans saved before receipts carried content digests.
            if (predecessor is null && approval.Prior?.Sha256 is null && prior is not null)
                prior = prior with { Sha256 = null };
            if (predecessor is null ? prior == approval.Prior : MatchesPredecessor(predecessor, prior))
                return;
            throw new IOException("The approved Overwrite output changed. Its current file was preserved.");
        }

        private static bool MatchesPredecessor(ExportPublication publication, FileStamp? observed) =>
            observed is not null && observed.Identity == publication.OutputIdentity
            && observed.Length == (ulong)publication.Length
            && StringComparer.OrdinalIgnoreCase.Equals(observed.Sha256, publication.Sha256);

        internal void Write(Action<Stream> write, CancellationToken stop = default, Action<FileStream, string>? readyToPublish = null)
        {
            stop.ThrowIfCancellationRequested();
            // Keep the original readable and deny writers and renames until publication.
            // A filesystem may report identical timestamps for rapid rewrites.
            using var originalLease = original.OpenRead();
            Verify();
            // Use the resolved folder for the sibling temporary file. For a new name,
            // the final rename itself refuses an intervening destination creation.
            PanelFiles.WriteAtomically(resolvedDestination, write, beforeCommit: () =>
            {
                stop.ThrowIfCancellationRequested();
                Verify();
                // An in-place rewrite can preserve the file's identity, length and timestamps.
                if (existing is not null && ReadExistingDigest(existing, stop) != existingDigest)
                    throw new IOException("The approved output changed. Its current file was preserved.");
            }, overwrite: existing is not null, discardOnProcessExit: true, readyToPublish: readyToPublish);
        }

        private string ReadExistingDigest(PathInfo approved, CancellationToken stop)
        {
            using var file = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.SequentialScan);
            if (!SameDestination(Describe(Path, readChangeTime: true), approved)
                || approved.Identity is { } id && ReadIdentity(file) != id)
                throw new IOException("The approved output changed. Its current file was preserved.");
            return ExportPublication.Read(file, stop).Sha256;
        }

        private void Verify()
        {
            var source = original.ReadCurrent();
            var folder = Describe(selectedDirectory)!;
            var destination = Describe(Path, allowMissing: true, readChangeTime: existing is not null);
            CheckOriginal(source, destination);
            if (!SameObject(folder, directory)
                || !SamePath(folder.FinalName, directory.FinalName) || !SameDestination(destination, existing))
                throw new IOException("The output folder or destination changed. Choose the output again.");
        }

        private void CheckOriginal(PathInfo source, PathInfo? destination)
        {
            if (SamePath(resolvedDestination, source.FinalName)
                || destination is not null && (SamePath(destination.FinalName, source.FinalName) || SameObject(destination, source)))
                throw new IOException(OriginalMessage);
            if (destination?.IsDirectory == true)
                throw new IOException("An output file cannot replace a folder.");
        }
    }

    private static bool SameDestination(PathInfo? first, PathInfo? second) => first is null || second is null
        ? first is null && second is null
        : SameObject(first, second) && SamePath(first.FinalName, second.FinalName)
            && first.Length == second.Length && first.LastWrite == second.LastWrite && first.ChangeTime == second.ChangeTime;

    private static bool SameObject(PathInfo first, PathInfo second) => first.Identity is { } a && second.Identity is { } b
        ? a.Equals(b)
        : SamePath(first.FinalName, second.FinalName);

    private static bool SamePath(string first, string second) => StringComparer.OrdinalIgnoreCase.Equals(first, second);

    private static PathInfo? Describe(string path, bool allowMissing = false, bool readChangeTime = false)
    {
        if (!OperatingSystem.IsWindows())
        {
            if (Directory.Exists(path)) return new(System.IO.Path.GetFullPath(path), null, true, 0, 0, null);
            var file = new FileInfo(path);
            if (file.Exists) return new(file.FullName, null, false, (ulong)file.Length, (ulong)file.LastWriteTimeUtc.Ticks, null);
            if (allowMissing) return null;
            throw new IOException("Could not verify the original and output paths.");
        }

        using var handle = CreateFile(path, 0, ShareReadWriteDelete, IntPtr.Zero, OpenExisting, BackupSemantics, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            if (allowMissing && (error is 2 or 3)) return null;
            throw new IOException("Could not verify the original and output paths.", new Win32Exception(error));
        }
        var name = new StringBuilder(1024);
        var length = GetFinalPathNameByHandle(handle, name, (uint)name.Capacity, 0);
        if (length >= name.Capacity)
        {
            name.EnsureCapacity(checked((int)length + 1));
            length = GetFinalPathNameByHandle(handle, name, (uint)name.Capacity, 0);
        }
        if (length == 0 || length >= name.Capacity)
            throw new IOException("Could not resolve the original and output paths.", new Win32Exception(Marshal.GetLastWin32Error()));
        if (!GetFileInformationByHandle(handle, out var info))
            throw new IOException("Could not verify the output file information.", new Win32Exception(Marshal.GetLastWin32Error()));
        var identity = ReadIdentity(handle, info);
        var changeTime = readChangeTime && GetFileInformationByHandleEx(handle, FileBasicInfo,
            out BasicFileInfo basic, (uint)Marshal.SizeOf<BasicFileInfo>()) ? (long?)basic.ChangeTime : null;
        return new(name.ToString(), identity, (info.Attributes & FileAttributes.Directory) != 0,
            Join(info.SizeHigh, info.SizeLow), Join(info.LastWriteHigh, info.LastWriteLow), changeTime);
    }

    internal static FileIdentity ReadIdentity(FileStream stream) => ReadIdentity(stream.SafeFileHandle);

    internal static bool DiscardVerifiedStage(string path, ExportPublication publication, CancellationToken stop) =>
        PanelFiles.DeleteIfVerified(path, file =>
        {
            // Verify and delete the same handle. A link at the recorded name
            // must never redirect cleanup to another name or an actual output.
            if (!GetFileInformationByHandle(file.SafeFileHandle, out var info))
                throw new IOException("Could not verify the interrupted export stage.", new Win32Exception(Marshal.GetLastWin32Error()));
            return info.LinkCount == 1 && (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0
                && publication.Matches(file, stop);
        }, openReparsePoint: true);

    private static FileIdentity ReadIdentity(SafeFileHandle handle, FileInfoByHandle? info = null)
    {
        if (GetFileInformationByHandleEx(handle, FileIdInfo, out FileIdentity identity, (uint)Marshal.SizeOf<FileIdentity>()))
            return identity;
        var error = Marshal.GetLastWin32Error();
        if (error is 1 or 50 or 87)
        {
            if (info is null && GetFileInformationByHandle(handle, out var fallback)) info = fallback;
            if (info is { } file && Join(file.IndexHigh, file.IndexLow) != 0)
                return new(file.VolumeSerial, Join(file.IndexHigh, file.IndexLow), 0);
        }
        throw new IOException("Could not verify the output file identity.", new Win32Exception(error));
    }

    private static ulong Join(uint high, uint low) => ((ulong)high << 32) | low;

    internal sealed record PathInfo(string FinalName, FileIdentity? Identity, bool IsDirectory, ulong Length, ulong LastWrite, long? ChangeTime);

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct FileIdentity(ulong Volume, ulong Low, ulong High);

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicFileInfo
    {
        internal long CreationTime, LastAccessTime, LastWriteTime, ChangeTime;
        internal FileAttributes Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfoByHandle
    {
        internal FileAttributes Attributes;
        internal uint CreationLow, CreationHigh, LastAccessLow, LastAccessHigh, LastWriteLow, LastWriteHigh;
        internal uint VolumeSerial, SizeHigh, SizeLow, LinkCount, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint length, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfoByHandle info);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, out FileIdentity info, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, out BasicFileInfo info, uint size);
}
