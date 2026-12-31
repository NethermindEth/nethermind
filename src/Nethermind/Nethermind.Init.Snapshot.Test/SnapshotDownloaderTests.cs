// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Test.IO;
using Nethermind.Logging;
using NUnit.Framework;

namespace Nethermind.Init.Snapshot.Test;

[TestFixture]
public class SnapshotDownloaderTests
{
    private FlakySnapshotServer _server = null!;
    private TempPath _tempDir = null!;
    private string _destinationPath = null!;

    [SetUp]
    public void SetUp()
    {
        _server = new FlakySnapshotServer();
        _tempDir = TempPath.GetTempDirectory();
        Directory.CreateDirectory(_tempDir.Path);
        _destinationPath = Path.Combine(_tempDir.Path, "snapshot.tar.zst");
    }

    [TearDown]
    public void TearDown()
    {
        _server.Dispose();
        _tempDir.Dispose();
    }

    [Test]
    public async Task DownloadAsync_NoFileOnDisk_DownloadsExactContent()
    {
        byte[] content = BuildContent();
        _server.Content = content;
        using SnapshotDownloader downloader = new(LimboLogs.Instance);

        await downloader.DownloadAsync(_server.Url, _destinationPath, CancellationToken.None);

        Assert.That(File.ReadAllBytes(_destinationPath), Is.EqualTo(content),
            "a fresh download must write the exact remote bytes");
    }

    [Test]
    public async Task DownloadAsync_PartialFileOnDisk_ResumesWithoutCorruption()
    {
        byte[] content = BuildContent();
        _server.Content = content;
        File.WriteAllBytes(_destinationPath, content[..30_000]);
        using SnapshotDownloader downloader = new(LimboLogs.Instance);

        await downloader.DownloadAsync(_server.Url, _destinationPath, CancellationToken.None);

        Assert.That(File.ReadAllBytes(_destinationPath), Is.EqualTo(content),
            "a resumed download must append exactly the missing suffix, not replay the full body");
    }

    [TestCase(false, TestName = "DownloadAsync_FileAlreadyComplete_LeavesItUntouched")]
    [TestCase(true, TestName = "DownloadAsync_FileAlreadyCompleteAndNoSizeInThe416_LeavesItUntouched")]
    public async Task DownloadAsync_FileAlreadyComplete_LeavesItUntouched(bool omitContentRange)
    {
        byte[] content = BuildContent();
        _server.Content = content;
        _server.OmitContentRangeOn416 = omitContentRange;
        File.WriteAllBytes(_destinationPath, content);
        using SnapshotDownloader downloader = new(LimboLogs.Instance);

        await downloader.DownloadAsync(_server.Url, _destinationPath, CancellationToken.None);

        Assert.That(File.ReadAllBytes(_destinationPath), Is.EqualTo(content),
            "a complete file must be recognized via 416 and left as is");
    }

    [TestCase(false, TestName = "DownloadAsync_FileLongerThanTheSnapshot_ThrowsInvalidDataException")]
    [TestCase(true, TestName = "DownloadAsync_FileLongerThanTheSnapshotAndNoSizeInThe416_ThrowsInvalidDataException")]
    public async Task DownloadAsync_FileLongerThanTheSnapshot_ThrowsInvalidDataException(bool omitContentRange)
    {
        byte[] content = BuildContent();
        _server.Content = content[..80_000];
        _server.OmitContentRangeOn416 = omitContentRange;
        File.WriteAllBytes(_destinationPath, content);
        using SnapshotDownloader downloader = new(LimboLogs.Instance);

        await Assert.ThrowsAsync<InvalidDataException>(() => downloader.DownloadAsync(_server.Url, _destinationPath, CancellationToken.None),
            "a file of another size than the snapshot is not a complete download of it");
    }

    // As a node that reaches the same archive through a link of its own and empties it when it is done with it, after
    // this download has read the size to continue from. The server answers for that size: with nothing, or with the rest.
    [TestCase(100_000, TestName = "DownloadAsync_CompleteFileEmptiedWhileResuming_ThrowsIOException")]
    [TestCase(30_000, TestName = "DownloadAsync_PartialFileEmptiedWhileResuming_ThrowsIOException")]
    public async Task DownloadAsync_FileEmptiedWhileResuming_ThrowsIOException(int downloaded)
    {
        byte[] content = BuildContent();
        _server.Content = content;
        File.WriteAllBytes(_destinationPath, content[..downloaded]);
        _server.BeforeResponse = _ =>
        {
            File.WriteAllBytes(_destinationPath, []);
            return Task.CompletedTask;
        };
        using SnapshotDownloader downloader = new(LimboLogs.Instance);

        using (Assert.EnterMultipleScope())
        {
            await Assert.ThrowsAsync<IOException>(() => downloader.DownloadAsync(_server.Url, _destinationPath, CancellationToken.None),
                "an emptied file must be reported for a retry, not taken for complete");
            Assert.That(new FileInfo(_destinationPath).Length, Is.Zero, "the rest of the archive must not be written to the start of the file");
        }
    }

    // How many bytes the file behind the link holds; null for a file that is not there yet.
    [TestCase(null, TestName = "DownloadAsync_LinkToAMissingFile_DownloadsExactContent")]
    [TestCase(30_000, TestName = "DownloadAsync_LinkToAPartialFile_ResumesFromItsSize")]
    [Platform(Include = "Linux")] // creating links needs a privilege on Windows
    public async Task DownloadAsync_DestinationIsALink_ContinuesFromTheSizeOfTheFileBehindIt(int? downloaded)
    {
        byte[] content = BuildContent();
        _server.Content = content;
        // The link is reached through a linked directory and leaves it with "..", which the file system applies to
        // the directory the link is really in. Resolving the link from the path as written finds another file.
        string directory = Path.Combine(_tempDir.Path, "disk", "snapshots");
        Directory.CreateDirectory(directory);
        string target = Path.Combine(_tempDir.Path, "disk", "elsewhere.tar.zst");
        File.CreateSymbolicLink(Path.Combine(directory, "snapshot.tar.zst"), Path.Combine("..", "elsewhere.tar.zst"));
        Directory.CreateSymbolicLink(Path.Combine(_tempDir.Path, "linked"), directory);
        // Zeros instead of the content show where the download continued: starting over would replace them.
        byte[] onDisk = new byte[downloaded ?? 0];
        if (downloaded is not null)
            File.WriteAllBytes(target, onDisk);
        using SnapshotDownloader downloader = new(LimboLogs.Instance);

        await downloader.DownloadAsync(_server.Url, Path.Combine(_tempDir.Path, "linked", "snapshot.tar.zst"), CancellationToken.None);

        Assert.That(File.ReadAllBytes(target), Is.EqualTo((byte[])[.. onDisk, .. content[onDisk.Length..]]),
            "the download must continue from the size of the file behind the link, not from the length of the link");
    }

    [Test]
    public async Task DownloadAsync_ServerRedirects_FollowsAndDownloads()
    {
        byte[] content = BuildContent();
        _server.Content = content;
        _server.RedirectFirstRequest = true;
        using SnapshotDownloader downloader = new(LimboLogs.Instance);

        await downloader.DownloadAsync(_server.Url, _destinationPath, CancellationToken.None);

        Assert.That(File.ReadAllBytes(_destinationPath), Is.EqualTo(content),
            "a redirect must be followed manually so the range header survives");
    }

    private static byte[] BuildContent()
    {
        byte[] content = new byte[100_000];
        new Random(42).NextBytes(content);
        return content;
    }
}
