// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.IO.Abstractions;
using Nethermind.Core.Crypto;
using Nethermind.Era1.Exceptions;

namespace Nethermind.Era1;

/// <summary>
/// Rebuilds or checks the <see cref="EraExporter.AccumulatorFileName"/> and <see cref="EraExporter.ChecksumsFileName"/>
/// manifests of existing era1 files without access to the chain that produced them.
/// </summary>
/// <remarks>
/// Era1 contents are read from physical disk. The supplied file system handles discovery and manifest files only.
/// </remarks>
public static class EraManifestGenerator
{
    /// <summary>
    /// Writes the accumulator and checksum manifests for the given era1 files to <paramref name="outputDirectory"/>.
    /// </summary>
    /// <param name="eraPath">A single era1 file, or a directory whose top-level era1 files of <paramref name="network"/> are processed.</param>
    /// <param name="network">The era1 filename prefix.</param>
    /// <param name="outputDirectory">The directory to write the manifests to. Existing manifests are overwritten.</param>
    /// <exception cref="EraException">
    /// No era1 files were found, the files do not cover contiguous epochs and block ranges, a file cannot be read,
    /// or a file's stored accumulator does not match its content or its name.
    /// </exception>
    public static async Task GenerateAsync(string eraPath, string network, string outputDirectory, IFileSystem fileSystem, CancellationToken cancellation = default)
    {
        string[] eraFiles = fileSystem.File.Exists(eraPath)
            ? [eraPath]
            : EraPathUtils.GetAllEraFiles(eraPath, network, fileSystem).ToArray();
        (string[] accumulators, string[] checksums) = await CalculateLines(eraPath, eraFiles, network, cancellation);

        fileSystem.Directory.CreateDirectory(outputDirectory);
        string accumulatorPath = Path.Combine(outputDirectory, EraExporter.AccumulatorFileName);
        string checksumPath = Path.Combine(outputDirectory, EraExporter.ChecksumsFileName);

        // Finish both writes before replacing either manifest, so a failed write leaves the existing ones as they were.
        string suffix = $".{Guid.NewGuid():N}.tmp";
        string pendingAccumulatorPath = accumulatorPath + suffix;
        string pendingChecksumPath = checksumPath + suffix;
        try
        {
            await fileSystem.File.WriteAllLinesAsync(pendingAccumulatorPath, accumulators, cancellation);
            await fileSystem.File.WriteAllLinesAsync(pendingChecksumPath, checksums, cancellation);
            fileSystem.File.Move(pendingAccumulatorPath, accumulatorPath, overwrite: true);
            fileSystem.File.Move(pendingChecksumPath, checksumPath, overwrite: true);
        }
        catch
        {
            fileSystem.File.Delete(pendingAccumulatorPath);
            fileSystem.File.Delete(pendingChecksumPath);
            throw;
        }
    }

    /// <summary>
    /// Checks that the manifests in <paramref name="directory"/> list the accumulator and checksum of each era1 file of <paramref name="network"/>, one line per epoch in epoch order.
    /// </summary>
    /// <returns>A description of each missing, extra or mismatched manifest line; empty when the manifests match.</returns>
    /// <remarks>
    /// Lines are compared by position because geth reads checksums.txt that way, and <see cref="EraStore"/> does for lines without a file name.
    /// Only the hash column is compared, matching the importer; older exports can contain stale file names or just hashes.
    /// The accumulator manifest is optional, as it is for import. The checksum manifest is required.
    /// </remarks>
    /// <exception cref="EraException">The era1 files cannot be processed; see <see cref="GenerateAsync"/>.</exception>
    public static async Task<IReadOnlyList<string>> VerifyAsync(string directory, string network, IFileSystem fileSystem, CancellationToken cancellation = default)
    {
        string[] eraFiles = EraPathUtils.GetAllEraFiles(directory, network, fileSystem).ToArray();
        (string[] accumulators, string[] checksums) = await CalculateLines(directory, eraFiles, network, cancellation);

        List<string> mismatches = [];
        if (fileSystem.File.Exists(Path.Combine(directory, EraExporter.AccumulatorFileName)))
            await CompareLines(EraExporter.AccumulatorFileName, accumulators);
        await CompareLines(EraExporter.ChecksumsFileName, checksums);
        return mismatches;

        async Task CompareLines(string manifestFileName, string[] expectedLines)
        {
            string manifestPath = Path.Combine(directory, manifestFileName);
            if (!fileSystem.File.Exists(manifestPath))
            {
                mismatches.Add($"{manifestPath} does not exist");
                return;
            }

            string[] actualLines = await fileSystem.File.ReadAllLinesAsync(manifestPath, cancellation);
            int lineCount = Math.Max(expectedLines.Length, actualLines.Length);
            for (int i = 0; i < lineCount; i++)
            {
                string? expected = i < expectedLines.Length ? expectedLines[i] : null;
                string? actual = i < actualLines.Length ? actualLines[i] : null;
                if (!HasSameHash(expected, actual))
                {
                    mismatches.Add($"{manifestFileName} line {i + 1}: expected \"{expected ?? "<none>"}\", found \"{actual ?? "<none>"}\"");
                }
            }
        }
    }

    private static bool HasSameHash(string? expected, string? actual)
    {
        if (expected is null || actual is null) return false;
        try
        {
            return EraPathUtils.ExtractHashFromAccumulatorAndCheckSumEntry(expected)
                == EraPathUtils.ExtractHashFromAccumulatorAndCheckSumEntry(actual);
        }
        catch (Exception e) when (e is FormatException or ArgumentException)
        {
            return false;
        }
    }

    private static async Task<(string[] Accumulators, string[] Checksums)> CalculateLines(string eraPath, string[] eraFiles, string network, CancellationToken cancellation)
    {
        if (eraFiles.Length == 0) throw new EraException($"No {network} era1 files found at {eraPath}.");

        ulong[] epochs = new ulong[eraFiles.Length];
        for (int i = 0; i < eraFiles.Length; i++)
        {
            string[] parts = Path.GetFileName(eraFiles[i]).Split('-');
            if (parts.Length != 3 || !network.Equals(parts[0], StringComparison.OrdinalIgnoreCase) || !ulong.TryParse(parts[1], out epochs[i]))
                throw new EraException($"{Path.GetFileName(eraFiles[i])} is not named as a {network} era1 file.");
        }

        Array.Sort(epochs, eraFiles);
        for (int i = 1; i < epochs.Length; i++)
        {
            if (epochs[i] == epochs[i - 1])
                throw new EraException($"Epoch {epochs[i]} has more than one era1 file: {Path.GetFileName(eraFiles[i - 1])}, {Path.GetFileName(eraFiles[i])}.");
            if (epochs[i] != epochs[i - 1] + 1)
                throw new EraException($"Epoch {epochs[i - 1] + 1} is missing. The era1 files must cover contiguous epochs.");
        }

        string[] accumulators = new string[eraFiles.Length];
        string[] checksums = new string[eraFiles.Length];
        (ulong FirstBlock, ulong LastBlock)[] blockRanges = new (ulong, ulong)[eraFiles.Length];
        await Parallel.ForAsync(0, eraFiles.Length, cancellation, async (i, cancel) =>
        {
            string fileName = Path.GetFileName(eraFiles[i]);
            (ValueHash256 accumulator, ValueHash256 calculatedAccumulator, ValueHash256 checksum, ulong firstBlock, ulong lastBlock) = await ReadEraFile(eraFiles[i], cancel);
            if (accumulator != calculatedAccumulator)
                throw new EraVerificationException($"Computed accumulator does not match stored accumulator in {fileName}.");

            // An interrupted export leaves its file under a temporary name with a zero root.
            string expectedFileName = EraPathUtils.Filename(network, epochs[i], new Hash256(accumulator));
            if (!expectedFileName.Equals(fileName, StringComparison.OrdinalIgnoreCase))
                throw new EraVerificationException($"{fileName} does not match its accumulator {accumulator}. Expected the name {expectedFileName}.");

            accumulators[i] = $"{accumulator} {fileName}";
            checksums[i] = $"{checksum} {fileName}";
            blockRanges[i] = (firstBlock, lastBlock);
        });

        for (int i = 1; i < blockRanges.Length; i++)
        {
            if (blockRanges[i - 1].LastBlock == ulong.MaxValue || blockRanges[i].FirstBlock != blockRanges[i - 1].LastBlock + 1)
                throw new EraVerificationException($"{Path.GetFileName(eraFiles[i - 1])} covers blocks {blockRanges[i - 1].FirstBlock}-{blockRanges[i - 1].LastBlock}, but {Path.GetFileName(eraFiles[i])} covers blocks {blockRanges[i].FirstBlock}-{blockRanges[i].LastBlock}. The era1 files must cover contiguous block ranges in epoch order.");
        }

        return (accumulators, checksums);
    }

    private static async Task<(ValueHash256 Accumulator, ValueHash256 CalculatedAccumulator, ValueHash256 Checksum, ulong FirstBlock, ulong LastBlock)> ReadEraFile(string eraFile, CancellationToken cancellation)
    {
        try
        {
            using EraReader reader = new(eraFile);
            return (reader.ReadAccumulator(), await reader.CalculateAccumulator(cancellation), reader.CalculateChecksum(), reader.FirstBlock, reader.LastBlock);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw new EraException($"Unable to read {Path.GetFileName(eraFile)}: {e.Message}", e);
        }
    }
}
