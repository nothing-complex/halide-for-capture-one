using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

// An approval shares the ordered asset digests while the corresponding files
// remain open for reading. Interrupted jobs make a new fingerprint on retry.
internal sealed class ExportRuntimeFingerprint(string root) : IDisposable
{
    private readonly List<(OutputPathGuard.OriginalFile File, FileStream Lease)> assets = new();
    private byte[] digests = Array.Empty<byte>();

    internal ReadOnlyMemory<byte> Digests => digests;
    internal string CombinedSha256 { get; private set; } = "";
    internal long BytesHashed { get; private set; }

    internal static async Task<ExportRuntimeFingerprint> CaptureAsync(string root, IReadOnlyList<string> files, CancellationToken token)
    {
        var fingerprint = new ExportRuntimeFingerprint(Path.GetFullPath(root));
        try
        {
            using var orderedDigests = new MemoryStream(files.Count * SHA256.HashSizeInBytes);
            foreach (var relative in files)
            {
                token.ThrowIfCancellationRequested();
                var file = new OutputPathGuard.OriginalFile(Path.Combine(root, relative));
                var lease = file.OpenRead();
                fingerprint.assets.Add((file, lease));
                fingerprint.BytesHashed += lease.Length;
                orderedDigests.Write(await SHA256.HashDataAsync(lease, token).ConfigureAwait(false));
            }
            fingerprint.digests = orderedDigests.ToArray();
            fingerprint.CombinedSha256 = Convert.ToHexString(SHA256.HashData(fingerprint.digests));
            return fingerprint;
        }
        catch
        {
            fingerprint.Dispose();
            throw;
        }
    }

    internal void VerifyPaths(string? currentRoot, CancellationToken token)
    {
        if (currentRoot is null || !StringComparer.OrdinalIgnoreCase.Equals(root, Path.GetFullPath(currentRoot)))
            throw new IOException("The Spektrafilm renderer folder changed. Start Export again.");
        foreach (var (file, _) in assets)
        {
            token.ThrowIfCancellationRequested();
            file.ReadCurrent();
        }
    }

    public void Dispose()
    {
        foreach (var (_, lease) in assets) lease.Dispose();
        assets.Clear();
    }
}
