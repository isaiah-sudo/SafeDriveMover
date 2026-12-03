using System.Buffers;
using System.Security.Cryptography;
using SafeDriveMover.Core.Models;
using SafeDriveMover.Core.Native;

namespace SafeDriveMover.Core.Services;

public sealed record VerificationResult(bool Success, int FilesChecked, long BytesChecked, string? FailureReason);

public static class IntegrityVerifier
{
    public static async Task<VerificationResult> VerifyFileAsync(
        string sourceFile,
        string targetFile,
        bool verifySha256,
        CancellationToken ct)
    {
        if (!File.Exists(sourceFile))
            return new VerificationResult(false, 0, 0, $"Source file missing: {sourceFile}");
        if (!File.Exists(targetFile))
            return new VerificationResult(false, 0, 0, $"Target file missing: {targetFile}");

        var srcInfo = new FileInfo(sourceFile);
        var dstInfo = new FileInfo(targetFile);
        if (srcInfo.Length != dstInfo.Length)
        {
            return new VerificationResult(false, 1, srcInfo.Length,
                $"Size mismatch on '{Path.GetFileName(sourceFile)}': source={srcInfo.Length}, target={dstInfo.Length}");
        }

        if (verifySha256)
        {
            byte[] srcHash = await ComputeSha256Async(sourceFile, ct);
            byte[] dstHash = await ComputeSha256Async(targetFile, ct);
            if (!srcHash.AsSpan().SequenceEqual(dstHash))
            {
                return new VerificationResult(false, 1, srcInfo.Length,
                    $"SHA-256 checksum mismatch on '{Path.GetFileName(sourceFile)}'.");
            }
        }

        return new VerificationResult(true, 1, srcInfo.Length, null);
    }

    public static async Task<VerificationResult> VerifyDirectoryAsync(
        string sourceDir,
        string targetDir,
        bool verifySha256,
        string itemName,
        IProgress<MoveProgress>? progress,
        CancellationToken ct)
    {
        var sourceFiles = EnumerateRelativeFiles(sourceDir);
        var targetFiles = EnumerateRelativeFiles(targetDir);

        if (sourceFiles.Count != targetFiles.Count)
        {
            return new VerificationResult(false, 0, 0,
                $"File count mismatch: source has {sourceFiles.Count} files, target has {targetFiles.Count}.");
        }

        long totalBytes = sourceFiles.Values.Sum();
        long verifiedBytes = 0;
        int verifiedCount = 0;
        int totalFiles = sourceFiles.Count;

        foreach (var kvp in sourceFiles)
        {
            ct.ThrowIfCancellationRequested();
            string relPath = kvp.Key;
            long expectedSize = kvp.Value;

            if (!targetFiles.TryGetValue(relPath, out long actualSize))
            {
                return new VerificationResult(false, verifiedCount, verifiedBytes,
                    $"Missing file at destination: {relPath}");
            }

            if (expectedSize != actualSize)
            {
                return new VerificationResult(false, verifiedCount, verifiedBytes,
                    $"Size mismatch on '{relPath}': expected {expectedSize} bytes, got {actualSize} bytes.");
            }

            if (verifySha256)
            {
                string srcPath = Path.Combine(sourceDir, relPath);
                string dstPath = Path.Combine(targetDir, relPath);
                byte[] srcHash = await ComputeSha256Async(srcPath, ct);
                byte[] dstHash = await ComputeSha256Async(dstPath, ct);
                if (!srcHash.AsSpan().SequenceEqual(dstHash))
                {
                    return new VerificationResult(false, verifiedCount, verifiedBytes,
                        $"SHA-256 verification failed on '{relPath}'.");
                }
            }

            verifiedCount++;
            verifiedBytes += expectedSize;

            if (progress is not null && (verifiedCount % 10 == 0 || verifiedCount == totalFiles || expectedSize > 8 * 1024 * 1024))
            {
                double pct = totalBytes > 0 ? (double)verifiedBytes / totalBytes * 100.0 : 100.0;
                progress.Report(new MoveProgress
                {
                    ItemName = itemName,
                    Stage = verifySha256 ? "Verifying SHA-256" : "Verifying Files",
                    StagePercent = pct,
                    OverallPercent = 45.0 + (pct * 0.35),
                    CurrentFile = relPath,
                    FilesProcessed = verifiedCount,
                    TotalFiles = totalFiles,
                    BytesProcessed = verifiedBytes,
                    TotalBytes = totalBytes,
                    Message = $"Verified {verifiedCount}/{totalFiles} files"
                });
            }
        }

        return new VerificationResult(true, verifiedCount, verifiedBytes, null);
    }

    private static Dictionary<string, long> EnumerateRelativeFiles(string rootDir)
    {
        var map = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<string>();
        stack.Push(rootDir);

        while (stack.Count > 0)
        {
            string current = stack.Pop();
            var di = new DirectoryInfo(current);
            foreach (var fi in di.EnumerateFiles())
            {
                // Skip file symlinks during content hash check (they are verified by link presence)
                if ((fi.Attributes & FileAttributes.ReparsePoint) != 0)
                    continue;
                string rel = Path.GetRelativePath(rootDir, fi.FullName);
                map[rel] = fi.Length;
            }

            foreach (var sub in di.EnumerateDirectories())
            {
                if (ReparsePointHelper.IsReparsePoint(sub.FullName))
                    continue;
                stack.Push(sub.FullName);
            }
        }

        return map;
    }

    private static async Task<byte[]> ComputeSha256Async(string filePath, CancellationToken ct)
    {
        const int bufferSize = 1024 * 1024;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        try
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize, useAsync: true);
            int read;
            while ((read = await fs.ReadAsync(buffer.AsMemory(0, bufferSize), ct)) > 0)
            {
                sha.AppendData(buffer, 0, read);
            }
            return sha.GetHashAndReset();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
