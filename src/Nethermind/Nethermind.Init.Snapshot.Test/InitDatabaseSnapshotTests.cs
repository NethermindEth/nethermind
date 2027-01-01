// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics;
using System.IO.Abstractions;
using System.Net;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Nethermind.Api;
using Nethermind.Api.Steps;
using Nethermind.Core.Test;
using Nethermind.Core.Test.IO;
using Nethermind.Db;
using Nethermind.Db.Rocks;
using Nethermind.Db.Rocks.Config;
using Nethermind.Init.Steps;
using Nethermind.Logging;
using NSubstitute;
using NUnit.Framework;
using Testably.Abstractions;

namespace Nethermind.Init.Snapshot.Test;

public class InitDatabaseSnapshotTests
{
    private const int SnapshotPayloadSize = 100_000;
    private const int LongPathLength = 4080;

    private TempPath _tempDir = null!;
    private string _dbPath = null!;
    private string _snapshotPath = null!;
    private SnapshotConfig _snapshotConfig = null!;
    private INethermindApi _api = null!;

    [SetUp]
    public void SetUp()
    {
        _tempDir = TempPath.GetTempDirectory();
        string snapshotDirectory = Path.Combine(_tempDir.Path, "snapshot");
        Directory.CreateDirectory(snapshotDirectory);
        _dbPath = Path.Combine(_tempDir.Path, "db");
        _snapshotConfig = new SnapshotConfig
        {
            Enabled = true,
            DownloadUrl = "http://127.0.0.1:1/snapshot.tar",
            SnapshotDirectory = snapshotDirectory,
            SnapshotFileName = "snapshot.tar",
            StripComponents = 1
        };
        _snapshotPath = Path.Combine(snapshotDirectory, _snapshotConfig.SnapshotFileName);

        _api = Substitute.For<INethermindApi>();
        _api.Config<ISnapshotConfig>().Returns(_snapshotConfig);
        _api.Config<IInitConfig>().Returns(new InitConfig { BaseDbPath = _dbPath });
        _api.LogManager.Returns(LimboLogs.Instance);
        _api.FileSystem.Returns(new RealFileSystem());
    }

    [TearDown]
    public void TearDown() => _tempDir.Dispose();

    // The flat state validation opens the flat DB and probes the state directory, so it must see the extracted
    // snapshot rather than race the extraction.
    [Test]
    public void Snapshot_is_extracted_before_flat_state_validation() =>
        Assert.That(new StepInfo(typeof(InitDatabaseSnapshot)).Dependents, Does.Contain(typeof(ValidateFlatState)));

    [Test]
    public async Task Execute_FreeSpaceCoversExtractionButNotLegacyMultiplier_ExtractsSnapshot()
    {
        long snapshotSize = WriteSnapshotTar();
        AdvanceCheckpoint(SnapshotStage.Verified);
        long freeSpace = snapshotSize * 2;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(freeSpace, Is.GreaterThanOrEqualTo(SnapshotDiskSpace.GetRequiredSpaceForExtraction(snapshotSize)),
                "precondition: free space must cover the extraction estimate");
            Assert.That(freeSpace, Is.LessThan((long)(snapshotSize * 2.5)),
                "precondition: free space must be below the legacy 2.5x requirement to prove the regression is fixed");
        }
        InitDatabaseSnapshot step = new(_api, DrivesWithFreeSpace(freeSpace));

        await step.Execute(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.Exists(Path.Combine(_dbPath, "state.bin")), Is.True,
                "the snapshot content should be extracted into the database directory");
            Assert.That(File.Exists(_snapshotPath), Is.False,
                "the snapshot archive should be deleted after a successful extraction");
        }
    }

    [TestCase(false, TestName = "Execute_FreeSpaceBelowExtractionEstimate_ThrowsIOException")]
    [TestCase(true, IncludePlatform = "Linux", TestName = "Execute_FreeSpaceBelowExtractionEstimateOfALinkedArchive_ThrowsIOException")] // creating links needs a privilege on Windows
    public async Task Execute_FreeSpaceBelowExtractionEstimate_ThrowsIOException(bool linked)
    {
        long snapshotSize = WriteSnapshotTar();
        // A linked archive goes back through the download. A server that names no size and ignores ranges leaves the
        // extraction's check as the only one.
        using FlakySnapshotServer server = new() { Content = File.ReadAllBytes(_snapshotPath), SupportsRanges = false, OmitContentLength = true };
        if (linked)
        {
            _snapshotConfig.DownloadUrl = server.Url;
            string target = Path.Combine(_tempDir.Path, "elsewhere.tar");
            File.Move(_snapshotPath, target);
            File.CreateSymbolicLink(_snapshotPath, target);
        }

        AdvanceCheckpoint(SnapshotStage.Verified);
        InitDatabaseSnapshot step = new(_api, DrivesWithFreeSpace(snapshotSize));

        IOException exception = (await Assert.ThrowsAsync<IOException>(() => step.Execute(CancellationToken.None)))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception.Message, Does.Contain("Insufficient disk space"),
                "the extraction should be rejected when free space is below the extraction estimate");
            Assert.That(Directory.Exists(_dbPath), Is.False,
                "nothing should be extracted when free space is insufficient");
        }
    }

    [Test]
    public async Task Execute_FreeSpaceBelowDownloadRequirement_ThrowsIOExceptionBeforeDownloading()
    {
        using SnapshotServer server = SnapshotServer.Start(contentLength: 1_000_000);
        _snapshotConfig.DownloadUrl = server.Url;
        InitDatabaseSnapshot step = new(_api, DrivesWithFreeSpace(1_000_000));

        IOException exception = (await Assert.ThrowsAsync<IOException>(() => step.Execute(CancellationToken.None)))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception.Message, Does.Contain("Insufficient disk space"),
                "the download should be rejected when free space cannot fit the snapshot and its extraction");
            Assert.That(exception.Message, Does.Contain("Snapshot.Enabled to false"),
                "the error must name the option that turns the snapshot off");
            Assert.That(File.Exists(_snapshotPath), Is.False,
                "no bytes should be downloaded when free space is insufficient");
        }
    }

    // Free space in multiples of the archive size. A null first argument puts both directories on the same mount.
    [TestCase(1.0, 1.5, null, TestName = "Execute_SnapshotDirectoryOnAnotherDrive_NeedsOnlyTheExtractionOnTheDatabaseDrive")]
    [TestCase(0.9, 3.0, "snapshot", TestName = "Execute_SnapshotDirectoryDriveCannotHoldTheArchive_ThrowsIOExceptionBeforeDownloading")]
    [TestCase(1.0, 1.4, "database", TestName = "Execute_DatabaseDriveCannotHoldTheExtraction_ThrowsIOExceptionBeforeDownloading")]
    [TestCase(2.0, 2.0, "database", TestName = "Execute_SnapshotDirectoryMountSharesTheDatabaseDisk_NeedsTheDownloadAndTheExtractionTogether")]
    [TestCase(null, 2.0, "database", TestName = "Execute_SnapshotDirectoryOnTheDatabaseDrive_NeedsTheDownloadAndTheExtractionTogether")]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task Execute_SnapshotDirectory_ChecksTheDriveEachStageWritesTo(
        double? snapshotDriveFree, double databaseDriveFree, string? refused)
    {
        using FlakySnapshotServer server = new();
        server.Content = TestArchive.BuildTar();
        _snapshotConfig.DownloadUrl = server.Url;
        long size = server.Content.Length;
        string root = Path.GetPathRoot(_snapshotPath)!;
        IDriveInfo databaseDrive = Drive(snapshotDriveFree is null ? root : _dbPath, (long)(size * databaseDriveFree));
        IDriveInfo snapshotDrive = snapshotDriveFree is double free ? Drive(root, (long)(size * free)) : databaseDrive;
        IFileSystem fileSystem = RealFilesOn(snapshotDriveFree is null ? [databaseDrive] : [snapshotDrive, databaseDrive]);
        _api.FileSystem.Returns(fileSystem);
        InitDatabaseSnapshot step = new(_api, [databaseDrive]);

        if (refused is null)
        {
            await step.Execute(CancellationToken.None);

            Assert.That(File.Exists(Path.Combine(_dbPath, "state.bin")), Is.True,
                "each drive holds what is written to it, so the snapshot must be restored");
            return;
        }

        IOException exception = (await Assert.ThrowsAsync<IOException>(() => step.Execute(CancellationToken.None)))!;

        using (Assert.EnterMultipleScope())
        {
            IDriveInfo expected = refused == "snapshot" ? snapshotDrive : databaseDrive;
            Assert.That(exception.Message, Does.Contain($"Insufficient disk space on '{expected.RootDirectory.FullName}'"));
            Assert.That(File.Exists(_snapshotPath), Is.False, "no bytes should be downloaded when free space is insufficient");
        }
    }

    [Test]
    public async Task Execute_ArchiveFileIsALink_DoesNotChargeTheSnapshotDirectoryDrive()
    {
        using FlakySnapshotServer server = new() { Content = TestArchive.BuildTar() };
        _snapshotConfig.DownloadUrl = server.Url;
        long size = server.Content.Length;
        IDriveInfo databaseDrive = Drive(_dbPath, size * 3);
        IDriveInfo snapshotDrive = Drive(Path.GetPathRoot(_snapshotPath)!, size / 2);
        IFileSystem fileSystem = RealFilesOn(snapshotDrive, databaseDrive);
        IFileInfoFactory realFiles = fileSystem.FileInfo;
        // As Windows reports a link to a file that is not there yet. The download writes a plain file in its place.
        IFileInfo link = Substitute.For<IFileInfo>();
        link.LinkTarget.Returns(Path.Combine(_tempDir.Path, "elsewhere.tar"));
        IFileInfoFactory files = Substitute.For<IFileInfoFactory>();
        files.New(Arg.Any<string>()).Returns(call => realFiles.New(call.Arg<string>()));
        files.New(_snapshotPath).Returns(link);
        fileSystem.FileInfo.Returns(files);
        _api.FileSystem.Returns(fileSystem);

        await new InitDatabaseSnapshot(_api, [databaseDrive]).Execute(CancellationToken.None);

        Assert.That(File.Exists(Path.Combine(_dbPath, "state.bin")), Is.True,
            "the download follows the link, so the drive of the snapshot directory need not hold the archive");
    }

    [Test]
    public void CheckDownload_UnknownArchiveDrive_NeedsTheDownloadAndTheExtractionTogether() =>
        Assert.That(() => SnapshotDiskSpace.CheckDownload([Drive("/db", 2_000)], archive: null, totalSize: 1_000, existingSize: 0),
            Throws.TypeOf<IOException>().With.Message.Contains("download and extract"));

    // A FUSE file system without statfs reports no blocks at all, yet takes writes.
    [TestCase(2_500, false)]
    [TestCase(2_499, true)]
    public void CheckDownload_ArchiveDriveReportsNoSize_FallsBackToTheCombinedEstimate(long databaseFree, bool refused)
    {
        IDriveInfo[] database = [Drive("/db", databaseFree)];
        IDriveInfo archive = Drive("/mnt/fuse", freeSpace: 0, totalSize: 0);

        Assert.That(() => SnapshotDiskSpace.CheckDownload(database, archive, totalSize: 1_000, existingSize: 0),
            refused ? Throws.TypeOf<IOException>().With.Message.Contains("'/db' to download and extract") : Throws.Nothing);
    }

    [Test]
    [Platform(Include = "Linux")]
    [SupportedOSPlatform("linux")]
    public async Task Execute_SnapshotDirectoryAllowsWritesButNotListing_RestoresTheDatabase()
    {
        using FlakySnapshotServer server = new() { Content = TestArchive.BuildTar() };
        _snapshotConfig.DownloadUrl = server.Url;
        string directory = _snapshotConfig.SnapshotDirectory;
        UnixFileMode original = File.GetUnixFileMode(directory);
        try
        {
            File.SetUnixFileMode(directory, UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            await new InitDatabaseSnapshot(_api, DrivesWithFreeSpace(long.MaxValue)).Execute(CancellationToken.None);

            Assert.That(File.Exists(Path.Combine(_dbPath, "state.bin")), Is.True);
        }
        finally
        {
            File.SetUnixFileMode(directory, original);
        }
    }

    [Test]
    public async Task Execute_StreamingEnabled_ExtractsSnapshotFromStream()
    {
        using FlakySnapshotServer server = new();
        Dictionary<string, byte[]> files = TestArchive.BuildFiles();
        byte[] archive = TestArchive.BuildTarZst(files);
        server.Content = archive;
        _snapshotConfig.SnapshotFileName = "snapshot.tar.zst";
        _snapshotConfig.DownloadUrl = server.Url;
        _snapshotConfig.Streaming = true;
        _snapshotConfig.Checksum = Convert.ToHexString(SHA256.HashData(archive));
        InitDatabaseSnapshot step = new(_api, DrivesWithFreeSpace(archive.Length * 2L));

        await step.Execute(CancellationToken.None);

        Assert.That(File.Exists(Path.Combine(_dbPath, "state/a42.sst")), Is.True,
            "the streaming path must extract the snapshot into the database directory");
    }

    [TestCase(0, TestName = "Zero")]
    [TestCase(17, TestName = "AboveMaximum")]
    public async Task Execute_StreamingConnectionsOutOfRange_Throws(int connections)
    {
        _snapshotConfig.Streaming = true;
        _snapshotConfig.StreamingConnections = connections;
        InitDatabaseSnapshot step = new(_api, DrivesWithFreeSpace(long.MaxValue));
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(60));

        await Assert.ThrowsAsync<InvalidOperationException>(() => step.Execute(timeout.Token),
            "a connection count outside 1-16 must be rejected before any network activity");
    }

    [Test]
    public async Task Execute_VerifiedCheckpointWithoutArchive_StreamsFromScratch()
    {
        using FlakySnapshotServer server = new();
        Dictionary<string, byte[]> files = TestArchive.BuildFiles();
        byte[] archive = TestArchive.BuildTarZst(files);
        server.Content = archive;
        _snapshotConfig.SnapshotFileName = "snapshot.tar.zst";
        AdvanceCheckpoint(SnapshotStage.Verified);
        _snapshotConfig.DownloadUrl = server.Url;
        _snapshotConfig.Streaming = true;
        _snapshotConfig.Checksum = Convert.ToHexString(SHA256.HashData(archive));
        InitDatabaseSnapshot step = new(_api, DrivesWithFreeSpace(archive.Length * 2L));

        await step.Execute(CancellationToken.None);

        Assert.That(File.Exists(Path.Combine(_dbPath, "state/a42.sst")), Is.True,
            "a checkpoint past Downloaded with no archive on disk must stream instead of skipping the download stage");
    }

    [TestCase(nameof(SnapshotStage.Verified), TestName = "Verified")]
    [TestCase(nameof(SnapshotStage.Extracted), TestName = "Extracted")]
    [TestCase(nameof(SnapshotStage.Completed), TestName = "Completed")]
    // File.Exists is true for a link that leads to no file. An empty file is what removing a linked archive leaves.
    [TestCase(nameof(SnapshotStage.Downloaded), "missing", IncludePlatform = "Linux", TestName = "DownloadedWithALinkToAMissingFile")] // creating links needs a privilege on Windows
    [TestCase(nameof(SnapshotStage.Extracted), "missing", IncludePlatform = "Linux", TestName = "ExtractedWithALinkToAMissingFile")]
    [TestCase(nameof(SnapshotStage.Completed), "empty", IncludePlatform = "Linux", TestName = "CompletedWithALinkToAnEmptyFile")]
    // A node that shares the file emptied it and was stopped while downloading into it again, or this node kept an old
    // partial file that it could not empty before it streamed.
    [TestCase(nameof(SnapshotStage.Downloaded), "partial", IncludePlatform = "Linux", TestName = "DownloadedWithALinkToAPartialFile")]
    [TestCase(nameof(SnapshotStage.Verified), "partial", IncludePlatform = "Linux", TestName = "VerifiedWithALinkToAPartialFile")]
    [TestCase(nameof(SnapshotStage.Completed), "partial", true, IncludePlatform = "Linux", TestName = "CompletedWithALinkToAPartialFileWhenStreaming")]
    public async Task Execute_CheckpointPastDownloadWithoutArchiveOrDatabase_RedownloadsAndExtracts(string stage, string? linkedTo = null, bool streaming = false)
    {
        using FlakySnapshotServer server = new();
        server.Content = TestArchive.BuildTar();
        string? linkTarget = null;
        if (linkedTo is not null)
        {
            (string archive, _) = LinkArchive();
            linkTarget = new FileInfo(_snapshotPath).LinkTarget;
            if (linkedTo == "empty")
                File.WriteAllBytes(archive, []);
            else if (linkedTo == "partial")
                File.WriteAllBytes(archive, server.Content[..1000]);
        }

        AdvanceCheckpoint(Enum.Parse<SnapshotStage>(stage));
        _snapshotConfig.DownloadUrl = server.Url;
        _snapshotConfig.Streaming = streaming;
        InitDatabaseSnapshot step = new(_api, DrivesWithFreeSpace(long.MaxValue));

        await step.Execute(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.Exists(Path.Combine(_dbPath, "state.bin")), Is.True,
                "a checkpoint past the download with neither archive nor database must restart the download instead of failing startup forever");
            Assert.That(new FileInfo(_snapshotPath).LinkTarget, Is.EqualTo(linkTarget), "a link must stay");
        }
    }

    // An archive emptied after its download, as by a node that reaches it through a link of its own, or sent empty.
    [TestCase(false, TestName = "Execute_ArchiveIsEmptyAtExtraction_LeavesNoMarkerAndDownloadsAgainOnRestart")]
    [TestCase(true, TestName = "Execute_ArchiveIsEmptyAtChecksum_FailsAndDownloadsAgainOnRestart")]
    public async Task Execute_ArchiveIsEmptyAfterDownload_FailsAndDownloadsAgainOnRestart(bool checksum)
    {
        byte[] archive = TestArchive.BuildTar();
        using FlakySnapshotServer server = new() { SupportsRanges = false };
        _snapshotConfig.DownloadUrl = server.Url;
        if (checksum)
            _snapshotConfig.Checksum = Convert.ToHexString(SHA256.HashData(archive));
        InitDatabaseSnapshot step = new(_api, DrivesWithFreeSpace(long.MaxValue));

        using (Assert.EnterMultipleScope())
        {
            await Assert.ThrowsAsync<IOException>(() => step.Execute(CancellationToken.None));
            Assert.That(File.Exists(MarkerPath), Is.False, "nothing was extracted, so the database directory must not be claimed");
        }

        server.Content = archive;
        // As another node that downloads into the same file again and has not finished.
        File.WriteAllBytes(_snapshotPath, archive[..1000]);
        await step.Execute(CancellationToken.None);

        Assert.That(File.Exists(Path.Combine(_dbPath, "state.bin")), Is.True, "the restart must complete the download again");
    }

    [TestCase(false, false, TestName = "Execute_LinkedArchiveExtracted_RemovesTheArchiveAndKeepsTheLink")]
    [TestCase(true, false, TestName = "Execute_LinkedArchiveFailsItsChecksum_RemovesTheArchiveAndKeepsTheLink")]
    [TestCase(false, true, TestName = "Execute_LinkedArchiveOpenElsewhere_KeepsItAndCompletes")]
    [Platform(Include = "Linux")] // creating links needs a privilege on Windows
    public async Task Execute_LinkedArchive_RemovesTheArchiveAndKeepsTheLink(bool failsChecksum, bool openElsewhere)
    {
        (string archive, string unrelated) = LinkArchive();
        string? linkTarget = new FileInfo(_snapshotPath).LinkTarget;
        File.WriteAllBytes(archive, TestArchive.BuildTar(SnapshotPayloadSize));
        // As another node that extracts the same archive through a link of its own.
        using FileStream? reader = openElsewhere ? File.OpenRead(archive) : null;
        AdvanceCheckpoint(SnapshotStage.Downloaded);
        if (failsChecksum)
            _snapshotConfig.Checksum = Convert.ToHexString(SHA256.HashData([9, 9, 9]));
        else if (openElsewhere) // the other node only reads, so the checksum must be computed beside it
            _snapshotConfig.Checksum = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(archive)));
        using FlakySnapshotServer server = new() { Content = File.ReadAllBytes(archive) };
        _snapshotConfig.DownloadUrl = server.Url;

        await new InitDatabaseSnapshot(_api, DrivesWithFreeSpace(long.MaxValue)).Execute(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.Exists(Path.Combine(_dbPath, "state.bin")), Is.EqualTo(!failsChecksum));
            Assert.That(ReadCheckpoint(), Is.EqualTo(failsChecksum ? SnapshotStage.Started : SnapshotStage.Completed));
            Assert.That(SnapshotDownloader.GetFileSize(archive), openElsewhere ? Is.Positive : Is.Zero,
                "the archive behind the link must not stay on disk, unless it is in use");
            Assert.That(new FileInfo(_snapshotPath).LinkTarget, Is.EqualTo(linkTarget),
                "the link must stay: the next download goes through it again");
            Assert.That(File.ReadAllBytes(unrelated), Is.EqualTo((byte[])[1, 2, 3]), "a file that the link does not lead to must stay");
        }
    }

    [Test]
    public async Task Execute_StreamingEnabledWithDownloadedArchive_ExtractsWithoutStreaming()
    {
        WriteSnapshotTar();
        AdvanceCheckpoint(SnapshotStage.Verified);
        _snapshotConfig.Streaming = true;
        InitDatabaseSnapshot step = new(_api, DrivesWithFreeSpace(long.MaxValue));

        await step.Execute(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.Exists(Path.Combine(_dbPath, "state.bin")), Is.True,
                "an already downloaded archive must be extracted through the two-phase path instead of being deleted and re-streamed");
            Assert.That(File.Exists(_snapshotPath), Is.False,
                "the archive must be deleted after a successful two-phase extraction");
        }
    }

    [Test]
    public async Task Execute_CompletedCheckpointButEmptyDatabaseDirectory_ReinitializesFromSnapshot()
    {
        using FlakySnapshotServer server = new();
        Dictionary<string, byte[]> files = TestArchive.BuildFiles();
        byte[] archive = TestArchive.BuildTarZst(files);
        server.Content = archive;
        Directory.CreateDirectory(Path.Combine(_dbPath, "lost+found"));
        _snapshotConfig.SnapshotFileName = "snapshot.tar.zst";
        AdvanceCheckpoint(SnapshotStage.Completed);
        _snapshotConfig.DownloadUrl = server.Url;
        _snapshotConfig.Streaming = true;
        _snapshotConfig.Checksum = Convert.ToHexString(SHA256.HashData(archive));
        InitDatabaseSnapshot step = new(_api, DrivesWithFreeSpace(long.MaxValue));

        await step.Execute(CancellationToken.None);

        Assert.That(File.Exists(Path.Combine(_dbPath, "state/a42.sst")), Is.True,
            "a stale completed checkpoint with a missing or empty database must reinitialize instead of skipping and leaving the node to sync from genesis");
    }

    [Test]
    public async Task Execute_ArchiveNotMatchingStripComponents_Throws()
    {
        File.WriteAllBytes(_snapshotPath, TestArchive.BuildTarWithoutTopLevelDirectory());
        AdvanceCheckpoint(SnapshotStage.Verified);
        InitDatabaseSnapshot step = new(_api, DrivesWithFreeSpace(long.MaxValue));

        InvalidOperationException exception = (await Assert.ThrowsAsync<InvalidOperationException>(() => step.Execute(CancellationToken.None)))!;

        Assert.That(exception.Message, Does.Contain("StripComponents"),
            "an extraction that produced no files must point the operator at the strip configuration");
    }

    [Test]
    public async Task Execute_ExtractedCheckpointWithArchivePresentButNoDatabase_ReusesArchive()
    {
        WriteSnapshotTar();
        AdvanceCheckpoint(SnapshotStage.Extracted);
        _snapshotConfig.Streaming = true;
        InitDatabaseSnapshot step = new(_api, DrivesWithFreeSpace(long.MaxValue));

        await step.Execute(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.Exists(Path.Combine(_dbPath, "state.bin")), Is.True,
                "a complete archive left by a crash between extraction and completion must be reused instead of re-downloaded");
            Assert.That(File.Exists(_snapshotPath), Is.False,
                "the archive must be deleted after the successful extraction");
        }
    }

    [Test]
    public async Task Execute_RelativeDatabasePath_ExtractsSnapshot()
    {
        // The default BaseDbPath is relative to the working directory, which is how most nodes run.
        _api.Config<IInitConfig>().Returns(new InitConfig { BaseDbPath = Path.GetRelativePath(Environment.CurrentDirectory, _dbPath) });
        WriteSnapshotTar();
        AdvanceCheckpoint(SnapshotStage.Verified);
        InitDatabaseSnapshot step = new(_api, DrivesWithFreeSpace(long.MaxValue));

        await step.Execute(CancellationToken.None);

        Assert.That(File.Exists(Path.Combine(_dbPath, "state.bin")), Is.True);
    }

    [TestCase(false, TestName = "Execute_EntryEscapingAbsoluteDatabasePath_ThrowsIOException")]
    [TestCase(true, TestName = "Execute_EntryEscapingRelativeDatabasePath_ThrowsIOException")]
    public async Task Execute_EntryEscapingDatabasePath_ThrowsIOException(bool relativeDbPath)
    {
        if (relativeDbPath)
            _api.Config<IInitConfig>().Returns(new InitConfig { BaseDbPath = Path.GetRelativePath(Environment.CurrentDirectory, _dbPath) });
        File.WriteAllBytes(_snapshotPath, TestArchive.BuildTarEscapingDestination());
        AdvanceCheckpoint(SnapshotStage.Verified);
        InitDatabaseSnapshot step = new(_api, DrivesWithFreeSpace(long.MaxValue));

        IOException exception = (await Assert.ThrowsAsync<IOException>(() => step.Execute(CancellationToken.None)))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception.Message, Does.Contain("outside the destination directory"));
            Assert.That(File.Exists(Path.Combine(_tempDir.Path, "escaped.bin")), Is.False);
        }
    }

    [TestCase(null, false, TestName = "Execute_PopulatedWithoutMarkerOrCheckpoint_KeepsItAndWarns")]
    [TestCase(null, true, TestName = "Execute_PopulatedWithoutMarkerOrCheckpointWhenStreaming_KeepsItAndWarns")]
    [TestCase("Started", false, TestName = "Execute_PopulatedWithoutMarkerAtStarted_KeepsItAndWarns")]
    [TestCase("Downloaded", true, TestName = "Execute_PopulatedWithoutMarkerAtDownloaded_KeepsItAndWarns")]
    [TestCase("Verified", false, TestName = "Execute_PopulatedWithoutMarkerAtVerified_KeepsItAndWarns")]
    [TestCase("NotAStage", true, TestName = "Execute_PopulatedWithoutMarkerAndAnUnknownCheckpoint_KeepsItAndWarns")]
    [TestCase("Extracted", false, TestName = "Execute_PopulatedWithoutMarkerAtExtracted_SkipsAsBefore")]
    [TestCase("Completed", true, TestName = "Execute_PopulatedWithoutMarkerAtCompleted_SkipsAsBefore")]
    public async Task Execute_NonEmptyDatabaseWithoutMarker_KeepsItAndSkipsTheSnapshot(string? checkpoint, bool streaming)
    {
        using FlakySnapshotServer server = new();
        byte[] archive = TestArchive.BuildTarZst(TestArchive.BuildFiles());
        server.Content = archive;
        _snapshotConfig.SnapshotFileName = "snapshot.tar.zst";
        _snapshotConfig.DownloadUrl = server.Url;
        _snapshotConfig.Streaming = streaming;
        _snapshotConfig.Checksum = Convert.ToHexString(SHA256.HashData(archive));
        if (checkpoint is not null)
            File.WriteAllText(Path.Combine(_snapshotConfig.SnapshotDirectory, $"checkpoint_{_snapshotConfig.SnapshotFileName}"), checkpoint);
        // A database the node synced itself, or one whose checkpoint went with a changed or lost snapshot directory.
        string synced = Path.Combine(_dbPath, "state", "000001.sst");
        Directory.CreateDirectory(Path.GetDirectoryName(synced)!);
        File.WriteAllBytes(synced, [1, 2, 3]);
        InterfaceLogger logger = Substitute.For<InterfaceLogger>();
        logger.IsInfo.Returns(true);
        logger.IsWarn.Returns(true);
        // Made first: the logger reads the levels of the substitute, which must not happen inside Returns.
        OneLoggerLogManager logManager = new(new(logger));
        _api.LogManager.Returns(logManager);
        bool warns = checkpoint is not ("Extracted" or "Completed");

        await new InitDatabaseSnapshot(_api, DrivesWithFreeSpace(long.MaxValue)).Execute(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.ReadAllBytes(synced), Is.EqualTo(new byte[] { 1, 2, 3 }), "a database without the extraction marker is not the snapshot's to change");
            Assert.That(server.RequestCount, Is.Zero, "the snapshot must be skipped, not downloaded over the kept database");
        }

        // A kept database is a warning with the way to get the snapshot; one the snapshot completed is skipped as before.
        logger.Received(warns ? 1 : 0).Warn(Arg.Is<string>(line => line.Contains("holds content and no snapshot extraction marker")));
        logger.Received(warns ? 0 : 1).Info(Arg.Is<string>(line => line.Contains("Database already exists")));
    }

    [TestCase(false, TestName = "Execute_PopulatedBesideAStagedArchive_TheWarningAdvisesNoDeletionAndTheArchiveStays")]
    [TestCase(true, TestName = "Execute_PopulatedBesideAStagedArchiveWithMaskedPaths_TheWarningAdvisesNoDeletionAndNamesNoPath")]
    public async Task Execute_PopulatedBesideAStagedArchive_TheWarningAdvisesNoDeletionAndTheArchiveStays(bool masked)
    {
        // A two-phase download stopped before the claim, then a database the node synced: the archive stays with the kept
        // database. Comparing paths cannot tell it from a database file reached through an alias of the database directory,
        // so the warning names no archive and advises no deletion.
        AdvanceCheckpoint(SnapshotStage.Verified);
        string archivePath = Path.Combine(_snapshotConfig.SnapshotDirectory, _snapshotConfig.SnapshotFileName);
        File.WriteAllBytes(archivePath, [7, 8, 9]);
        string synced = Path.Combine(_dbPath, "state", "000001.sst");
        Directory.CreateDirectory(Path.GetDirectoryName(synced)!);
        File.WriteAllBytes(synced, [1, 2, 3]);
        TestLogger logger = new();
        _api.LogManager.Returns(new OneLoggerLogManager(new(logger)));
        bool wasMasked = SensitiveLogMasking.Enabled;
        SensitiveLogMasking.Enabled = masked;
        try
        {
            await new InitDatabaseSnapshot(_api, DrivesWithFreeSpace(long.MaxValue)).Execute(CancellationToken.None);
        }
        finally
        {
            SensitiveLogMasking.Enabled = wasMasked;
        }

        string warning = logger.LogList.Single(static line => line.Contains("holds content and no snapshot extraction marker"));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(warning, Does.Not.Contain("snapshot archive").And.Not.Contain("delete it by hand").And.Not.Contain(archivePath),
                "the warning must name no archive and advise no deletion");
            if (masked)
                Assert.That(warning, Does.Not.Contain(_tempDir.Path), "with masked paths the warning must name no path");
            Assert.That(File.ReadAllBytes(archivePath), Is.EqualTo(new byte[] { 7, 8, 9 }), "the archive must be kept");
            Assert.That(File.ReadAllBytes(synced), Is.EqualTo(new byte[] { 1, 2, 3 }), "the database must be kept");
        }
    }

    [TestCase("", TestName = "Execute_PopulatedWithTheSnapshotDirectoryAtTheDatabase_TheWarningNamesNoArchive")]
    [TestCase("state", TestName = "Execute_PopulatedWithTheSnapshotDirectoryInsideTheDatabase_TheWarningNamesNoArchive")]
    public async Task Execute_PopulatedWithTheSnapshotDirectoryInsideIt_TheWarningNamesNoArchive(string child)
    {
        // Such a snapshot directory is refused only when the snapshot is initialized, after the skip: a file at the configured
        // name there is the database's own, such as RocksDB's CURRENT, and must not be named as an archive to delete.
        string snapshotDirectory = Path.Combine(_dbPath, child);
        _snapshotConfig.SnapshotDirectory = snapshotDirectory;
        _snapshotConfig.SnapshotFileName = "CURRENT";
        string live = Path.Combine(snapshotDirectory, "CURRENT");
        Directory.CreateDirectory(snapshotDirectory);
        File.WriteAllBytes(live, [1, 2, 3]);
        TestLogger logger = new();
        _api.LogManager.Returns(new OneLoggerLogManager(new(logger)));

        await new InitDatabaseSnapshot(_api, DrivesWithFreeSpace(long.MaxValue)).Execute(CancellationToken.None);

        string warning = logger.LogList.Single(static line => line.Contains("holds content and no snapshot extraction marker"));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(warning, Does.Not.Contain("snapshot archive").And.Not.Contain("delete it by hand").And.Not.Contain(live),
                "a file in the database directory must not be named as an archive to delete");
            Assert.That(File.ReadAllBytes(live), Is.EqualTo(new byte[] { 1, 2, 3 }), "the database must be kept");
        }
    }

    [Test]
    [Platform(Include = "Linux")] // creating links needs a privilege on Windows
    public async Task Execute_PopulatedWithTheSnapshotDirectoryLinkedIntoTheDatabase_TheWarningAdvisesNoDeletion()
    {
        // A link outside the database directory gives its state directory a second name, which comparing paths cannot see:
        // the file at the configured archive path is the database's own, such as RocksDB's CURRENT.
        string state = Path.Combine(_dbPath, "state");
        Directory.CreateDirectory(state);
        string live = Path.Combine(state, "CURRENT");
        File.WriteAllBytes(live, [1, 2, 3]);
        string link = Path.Combine(_tempDir.Path, "staging");
        Directory.CreateSymbolicLink(link, state);
        _snapshotConfig.SnapshotDirectory = link;
        _snapshotConfig.SnapshotFileName = "CURRENT";
        string aliased = Path.Combine(link, "CURRENT");
        TestLogger logger = new();
        _api.LogManager.Returns(new OneLoggerLogManager(new(logger)));

        await new InitDatabaseSnapshot(_api, DrivesWithFreeSpace(long.MaxValue)).Execute(CancellationToken.None);

        string warning = logger.LogList.Single(static line => line.Contains("holds content and no snapshot extraction marker"));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.Exists(aliased), Is.True, "precondition: the configured archive path reaches the database file");
            Assert.That(warning, Does.Contain("so it is kept and snapshot initialization is skipped"), "the warning must say that the database is kept and the snapshot skipped");
            Assert.That(warning, Does.Not.Contain("snapshot archive").And.Not.Contain("delete it by hand").And.Not.Contain(aliased).And.Not.Contain(live),
                "a database file reached through a link must not be named as an archive to delete");
            Assert.That(File.ReadAllBytes(live), Is.EqualTo(new byte[] { 1, 2, 3 }), "the database must be kept");
            Assert.That(new DirectoryInfo(link).LinkTarget, Is.EqualTo(state), "the link must stay");
        }
    }

    [TestCase("name", TestName = "Execute_PopulatedWithANulInTheSnapshotFileName_TheWarningNamesNoArchive")]
    [TestCase("directory", TestName = "Execute_PopulatedWithANulInTheSnapshotDirectory_TheWarningNamesNoArchive")]
    [TestCase("working directory", TestName = "Execute_PopulatedWithARelativeSnapshotDirectoryAndNoWorkingDirectory_TheWarningNamesNoArchive")]
    public async Task Execute_PopulatedWithAnUnusableArchivePath_TheWarningNamesNoArchive(string unusable)
    {
        // A snapshot path that cannot be resolved does not fail the start: the database is kept and the snapshot skipped, and
        // the warning names no archive.
        if (unusable == "working directory" && !OperatingSystem.IsLinux())
            Assert.Ignore("Only Linux lets a process keep a removed directory as its working directory.");
        switch (unusable)
        {
            case "name":
                _snapshotConfig.SnapshotFileName = "snapshot\0.tar";
                break;
            case "directory":
                _snapshotConfig.SnapshotDirectory = Path.Combine(_tempDir.Path, "snap\0shot");
                break;
            default:
                _snapshotConfig.SnapshotDirectory = "snapshot";
                break;
        }
        string synced = Path.Combine(_dbPath, "state", "000001.sst");
        Directory.CreateDirectory(Path.GetDirectoryName(synced)!);
        File.WriteAllBytes(synced, [1, 2, 3]);
        TestLogger logger = new();
        _api.LogManager.Returns(new OneLoggerLogManager(new(logger)));
        string workingDirectory = Environment.CurrentDirectory;
        try
        {
            if (unusable == "working directory")
            {
                string removed = Path.Combine(_tempDir.Path, "removed");
                Directory.CreateDirectory(removed);
                Environment.CurrentDirectory = removed;
                Directory.Delete(removed);
            }
            await new InitDatabaseSnapshot(_api, DrivesWithFreeSpace(long.MaxValue)).Execute(CancellationToken.None);
        }
        finally
        {
            Environment.CurrentDirectory = workingDirectory;
        }

        string warning = logger.LogList.Single(static line => line.Contains("holds content and no snapshot extraction marker"));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(warning, Does.Not.Contain("snapshot archive"), "an archive path that cannot be resolved must not be named");
            Assert.That(File.ReadAllBytes(synced), Is.EqualTo(new byte[] { 1, 2, 3 }), "the database must be kept");
        }
    }

    [Test]
    public async Task Execute_PopulatedAtARelativePathThatStopsResolving_TheWarningNamesNoArchive()
    {
        // With an existing archive at an absolute path, a relative database path whose working directory is removed after
        // admission, here while the unrecognized checkpoint is reported, does not fail the start, and the warning names no
        // archive.
        if (!OperatingSystem.IsLinux())
            Assert.Ignore("Only Linux lets a process keep a removed directory as its working directory.");
        string work = Path.Combine(_tempDir.Path, "work");
        Directory.CreateDirectory(work);
        string synced = Path.Combine(_dbPath, "state", "000001.sst");
        Directory.CreateDirectory(Path.GetDirectoryName(synced)!);
        File.WriteAllBytes(synced, [1, 2, 3]);
        File.WriteAllBytes(_snapshotPath, [7, 8, 9]);
        File.WriteAllText(Path.Combine(_snapshotConfig.SnapshotDirectory, $"checkpoint_{_snapshotConfig.SnapshotFileName}"), "NotAStage");
        _api.Config<IInitConfig>().Returns(new InitConfig { BaseDbPath = Path.Combine("..", Path.GetFileName(_dbPath)) });
        List<string> warnings = [];
        InterfaceLogger logger = Substitute.For<InterfaceLogger>();
        logger.IsWarn.Returns(true);
        logger.When(l => l.Warn(Arg.Any<string>())).Do(call =>
        {
            string line = call.Arg<string>();
            warnings.Add(line);
            if (line.Contains("Treating the checkpoint as Started"))
                Directory.Delete(work);
        });
        // Made first: the logger reads the levels of the substitute, which must not happen inside Returns.
        OneLoggerLogManager logManager = new(new(logger));
        _api.LogManager.Returns(logManager);
        string workingDirectory = Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory = work;
            await new InitDatabaseSnapshot(_api, DrivesWithFreeSpace(long.MaxValue)).Execute(CancellationToken.None);
        }
        finally
        {
            Environment.CurrentDirectory = workingDirectory;
        }

        string warning = warnings.Single(static line => line.Contains("holds content and no snapshot extraction marker"));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Directory.Exists(work), Is.False, "precondition: the working directory is removed before the warning");
            Assert.That(warning, Does.Not.Contain("snapshot archive").And.Not.Contain("delete it by hand").And.Not.Contain(_snapshotPath), "a database path that cannot be resolved must leave the archive and its path out");
            Assert.That(File.ReadAllBytes(synced), Is.EqualTo(new byte[] { 1, 2, 3 }), "the database must be kept");
            Assert.That(File.ReadAllBytes(_snapshotPath), Is.EqualTo(new byte[] { 7, 8, 9 }), "the archive must be kept");
        }
    }

    [TestCase(nameof(SnapshotStage.Verified), TestName = "Execute_InterruptedExtraction_StopsAndDeletesNothing")]
    [TestCase(nameof(SnapshotStage.Extracted), TestName = "Execute_ExtractionStoppedBeforeRemovingItsMarker_StopsAndDeletesNothing")]
    [TestCase(nameof(SnapshotStage.Completed), TestName = "Execute_ExtractionCompletedBeforeRemovingItsMarker_StopsAndDeletesNothing")]
    public async Task Execute_UnfinishedExtraction_StopsAndDeletesNothing(string checkpointOnRestart)
    {
        TestLogger logger = new();
        _api.LogManager.Returns(new OneLoggerLogManager(new(logger)));
        InitDatabaseSnapshot step = new(_api, DrivesWithFreeSpace(long.MaxValue));
        await FailExtraction(step);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.Exists(MarkerPath), Is.True, "the extraction must mark the database directory before writing to it");
            Assert.That(File.Exists(Path.Combine(_dbPath, "state", "a42.sst")), Is.True, "precondition: the failed extraction left files behind");
            Assert.That(logger.LogList.Any(static line => line.Contains("Snapshot extraction did not finish") && line.Contains("empty the directory by hand")), Is.True,
                "the failed run must say what to do, as it leaves the partial extraction in place");
        }

        File.WriteAllBytes(_snapshotPath, TestArchive.BuildTar(TestArchive.BuildFiles(seed: 43)));
        // Simulate a marker left with a legacy or inconsistent success checkpoint. Marker presence still stops admission.
        AdvanceCheckpoint(Enum.Parse<SnapshotStage>(checkpointOnRestart));
        Dictionary<string, byte[]> content = ContentOf(_dbPath);

        IOException exception = (await Assert.ThrowsAsync<IOException>(() => step.Execute(CancellationToken.None)))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception.Message, Does.Contain("was not completed").And.Contain("empty the directory by hand"),
                "the start must say what the directory holds and what to do");
            Assert.That(ContentOf(_dbPath), Is.EqualTo(content), "nothing in the database directory may be deleted or changed, the marker included");
            Assert.That(ReadCheckpoint(), Is.EqualTo(Enum.Parse<SnapshotStage>(checkpointOnRestart)), "the checkpoint must stay");
        }

        // What the guidance says: the operator empties the directory, the hidden marker included, and the next start
        // initializes from the archive.
        Directory.Delete(_dbPath, recursive: true);
        Directory.CreateDirectory(_dbPath);

        await step.Execute(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.Exists(Path.Combine(_dbPath, "state", "a43.sst")), Is.True, "the emptied directory must be initialized");
            Assert.That(File.Exists(MarkerPath), Is.False, "the marker must be removed after success");
            Assert.That(ReadCheckpoint(), Is.EqualTo(SnapshotStage.Completed), "the checkpoint must complete");
        }
    }

    [TestCase("other content", TestName = "Execute_FileWithMarkerNameButOtherContent_ThrowsAndKeepsTheDatabase")]
    [TestCase("empty", TestName = "Execute_EmptyFileAtTheMarkerPath_ThrowsAndKeepsTheDatabase")]
    [TestCase("directory", TestName = "Execute_DirectoryAtTheMarkerPath_ThrowsAndKeepsTheDatabase")]
    [TestCase("dangling link", TestName = "Execute_DanglingLinkAtTheMarkerPath_ThrowsAndKeepsTheDatabase")]
    [TestCase("fifo", TestName = "Execute_FifoAtTheMarkerPath_ThrowsWithoutOpeningIt")]
    public async Task Execute_AnythingAtTheMarkerPath_ThrowsAndKeepsTheDatabase(string marker)
    {
        if (marker is "dangling link" or "fifo" && !OperatingSystem.IsLinux())
            Assert.Ignore("Links and FIFOs are made here on Linux only.");
        string synced = Path.Combine(_dbPath, "000001.sst");
        Directory.CreateDirectory(_dbPath);
        File.WriteAllBytes(synced, [1, 2, 3]);
        switch (marker)
        {
            case "directory":
                Directory.CreateDirectory(MarkerPath);
                break;
            case "dangling link":
                File.CreateSymbolicLink(MarkerPath, Path.Combine(_tempDir.Path, "missing"));
                break;
            case "fifo":
                Fifo.Make(MarkerPath);
                break;
            default:
                File.WriteAllText(MarkerPath, marker == "empty" ? "" : "not a marker");
                break;
        }

        // Bounded: a FIFO with no writer blocks whoever opens it, and the start must neither open nor read the marker.
        Task run = Task.Run(() => new InitDatabaseSnapshot(_api, DrivesWithFreeSpace(long.MaxValue)).Execute(CancellationToken.None));

        IOException exception = (await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(TimeSpan.FromSeconds(30))))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception.Message, Does.Contain("was not completed"), "anything at the marker path shows an unfinished extraction");
            Assert.That(File.ReadAllBytes(synced), Is.EqualTo(new byte[] { 1, 2, 3 }), "nothing may be deleted");
            Assert.That(Directory.EnumerateFileSystemEntries(_dbPath).Count(), Is.EqualTo(2), "the marker path must stay as it was");
        }
    }

    [TestCase(false, false, TestName = "Execute_LoneMarker_StopsBeforeStagingOrAnyRequest")]
    [TestCase(false, true, TestName = "Execute_LoneMarkerBesideAPartialDownload_StopsWithoutTouchingIt")]
    [TestCase(true, false, TestName = "Execute_LoneMarkerWhenStreaming_StopsBeforeStagingOrAnyRequest")]
    [TestCase(true, true, TestName = "Execute_LoneMarkerBesideAStaleArchiveWhenStreaming_StopsWithoutTouchingIt")]
    public async Task Execute_LoneMarker_StopsBeforeStagingOrAnyRequest(bool streaming, bool staged)
    {
        // What a stop between the marker and the first file leaves. The database directory holds nothing else, so it
        // counts as empty, and only the marker lookup at admission stops the start before it stages or requests anything.
        using FlakySnapshotServer server = StreamingServer();
        _snapshotConfig.Streaming = streaming;
        if (staged)
            File.WriteAllBytes(Path.Combine(_snapshotConfig.SnapshotDirectory, _snapshotConfig.SnapshotFileName), [1, 2, 3]);
        else
            _snapshotConfig.SnapshotDirectory = Path.Combine(_tempDir.Path, "staging");
        Dictionary<string, byte[]>? staging = staged ? ContentOf(_snapshotConfig.SnapshotDirectory) : null;
        Directory.CreateDirectory(_dbPath);
        File.WriteAllBytes(MarkerPath, []);
        // Bounded: a start that went on would download the archive before the claim stopped it.
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));

        IOException exception = (await Assert.ThrowsAsync<IOException>(
            () => new InitDatabaseSnapshot(_api, DrivesWithFreeSpace(long.MaxValue)).Execute(timeout.Token)))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception.Message, Does.Contain("was not completed"), "a lone marker shows an unfinished extraction");
            Assert.That(server.RequestCount, Is.Zero, "nothing may be requested");
            if (staged)
                Assert.That(ContentOf(_snapshotConfig.SnapshotDirectory), Is.EqualTo(staging), "the snapshot directory must stay as it was");
            else
                Assert.That(Path.Exists(_snapshotConfig.SnapshotDirectory), Is.False, "the snapshot directory must not be created");
            Assert.That(Directory.GetFileSystemEntries(_dbPath), Is.EquivalentTo(new[] { MarkerPath }), "the marker must stay, alone");
            Assert.That(File.ReadAllBytes(MarkerPath), Is.Empty, "the marker must stay as it was");
        }
    }

    [Test]
    public async Task Execute_AfterStreamedExtractionWasInterrupted_StopsAndDeletesNothing()
    {
        using FlakySnapshotServer server = new();
        // Uncompressed, so every chunk reaches the extractor as soon as it arrives.
        byte[] archive = TestArchive.BuildTar(TestArchive.BuildFiles(seed: 42));
        server.Content = archive;
        _snapshotConfig.DownloadUrl = server.Url;
        _snapshotConfig.Streaming = true;
        const int chunkSize = 4096;
        // The probe, then one request per chunk. With one connection the last chunk is requested only after all chunks
        // but the last two were consumed, so the first file is extracted by then.
        int lastChunkRequest = 1 + (archive.Length + chunkSize - 1) / chunkSize;
        TaskCompletionSource lastChunkRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int requests = 0;
        server.BeforeResponse = async token =>
        {
            if (Interlocked.Increment(ref requests) != lastChunkRequest)
                return;
            lastChunkRequested.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token); // held until the server stops
        };
        StreamingSnapshotInitializer initializer = new(_snapshotConfig, server.Url, _dbPath, [],
            new SnapshotStreamSettings(1, chunkSize, TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(30)),
            LimboLogs.Instance);
        using CancellationTokenSource stop = new();

        Task interrupted = initializer.InitializeAsync(new SnapshotCheckpoint(_snapshotConfig, LimboLogs.Instance), stop.Token);
        try
        {
            await lastChunkRequested.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            stop.Cancel(); // As Ctrl+C would; it also ends the stream when the request never came.
        }

        await Assert.CatchAsync<OperationCanceledException>(() => interrupted.WaitAsync(TimeSpan.FromSeconds(30)),
            "precondition: the stream must stop when the node stops");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.Exists(MarkerPath), Is.True, "the stream must mark the database directory before writing to it");
            Assert.That(File.Exists(Path.Combine(_dbPath, "state", "a42.sst")), Is.True, "precondition: the interrupted stream left files behind");
        }

        Dictionary<string, byte[]> content = ContentOf(_dbPath);
        int requestsBefore = server.RequestCount;
        using CancellationTokenSource restartTimeout = new(TimeSpan.FromSeconds(60));

        IOException exception = (await Assert.ThrowsAsync<IOException>(
            () => new InitDatabaseSnapshot(_api, DrivesWithFreeSpace(long.MaxValue)).Execute(restartTimeout.Token)))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception.Message, Does.Contain("empty the directory by hand"), "the start must say what to do");
            Assert.That(ContentOf(_dbPath), Is.EqualTo(content), "nothing the interrupted stream wrote may be deleted or written over");
            Assert.That(server.RequestCount, Is.EqualTo(requestsBefore), "the snapshot must not be streamed again over the partial extraction");
        }
    }

    [Test]
    public async Task Execute_StreamedSnapshotFailsItsChecksum_StopsThisStartAndTheNext()
    {
        using FlakySnapshotServer server = new();
        server.Content = TestArchive.BuildTarZst(TestArchive.BuildFiles());
        _snapshotConfig.SnapshotFileName = "snapshot.tar.zst";
        _snapshotConfig.DownloadUrl = server.Url;
        _snapshotConfig.Streaming = true;
        _snapshotConfig.Checksum = Convert.ToHexString(SHA256.HashData([9, 9, 9]));
        InitDatabaseSnapshot step = new(_api, DrivesWithFreeSpace(long.MaxValue));

        IOException failed = (await Assert.ThrowsAsync<IOException>(() => step.Execute(CancellationToken.None)))!;
        Dictionary<string, byte[]> content = ContentOf(_dbPath);
        int requests = server.RequestCount;
        IOException next = (await Assert.ThrowsAsync<IOException>(() => step.Execute(CancellationToken.None)))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(failed.Message, Does.Contain("did not pass its checksum verification").And.Contain("empty the directory by hand"),
                "a stream that fails its checksum must stop the start, as the node must not start on it");
            Assert.That(File.Exists(Path.Combine(_dbPath, "state", "a42.sst")), Is.True, "what the stream extracted must stay for the operator");
            Assert.That(File.Exists(MarkerPath), Is.True, "the marker must stay");
            Assert.That(ReadCheckpoint(), Is.EqualTo(SnapshotStage.Started), "the checkpoint must not advance when the checksum fails");
            Assert.That(next.Message, Does.Contain("empty the directory by hand"), "the next start must stop too");
            Assert.That(ContentOf(_dbPath), Is.EqualTo(content), "the next start must delete nothing");
            Assert.That(server.RequestCount, Is.EqualTo(requests), "the next start must not stream again");
        }
    }

    [Test]
    public async Task Execute_StreamedSnapshotFailsItsChecksum_ARestartWithSnapshotDisabledOpensNoDatabase()
    {
        using FlakySnapshotServer server = new();
        server.Content = TestArchive.BuildTarZst(TestArchive.BuildFiles());
        _snapshotConfig.SnapshotFileName = "snapshot.tar.zst";
        _snapshotConfig.DownloadUrl = server.Url;
        _snapshotConfig.Streaming = true;
        _snapshotConfig.Checksum = Convert.ToHexString(SHA256.HashData([9, 9, 9]));
        await Assert.ThrowsAsync<IOException>(() => new InitDatabaseSnapshot(_api, DrivesWithFreeSpace(long.MaxValue)).Execute(CancellationToken.None));
        Dictionary<string, byte[]> content = ContentOf(_dbPath);

        // The restart: the snapshot step is not registered, so only the database factory stands before the extracted files.
        _snapshotConfig.Enabled = false;
        DbConfig dbConfig = new();
        RocksDbFactory factory = new(
            new RocksDbConfigFactory(dbConfig, new TestHardwareInfo(), LimboLogs.Instance, validateConfig: false),
            dbConfig, new InitConfig { BaseDbPath = _dbPath }, new HyperClockCacheWrapper(), new RealFileSystem(), LimboLogs.Instance);
        IOException exception = Assert.Throws<IOException>(() => factory.CreateDb(new DbSettings(DbNames.State, DbNames.State)))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(new SnapshotPlugin(_snapshotConfig).Enabled, Is.False, "precondition: the snapshot plugin must not load");
            Assert.That(exception.Message, Does.Contain(".nethermind-snapshot-extracting").And.Contain("empty the directory by hand"),
                "the database must not open the files of an extraction that did not pass its checksum");
            Assert.That(ContentOf(_dbPath), Is.EqualTo(content), "the refused start must change nothing in the directory");
        }
    }

    [TestCase(false, TestName = "Execute_MarkerAppearsDuringTheDownload_TheClaimReportsTheOtherExtraction")]
    [TestCase(true, TestName = "Execute_MarkerAndDataAppearDuringTheDownload_TheClaimReportsTheOtherExtraction")]
    public async Task Execute_ExtractionAppearsDuringTheDownload_TheClaimReportsIt(bool withData)
    {
        using FlakySnapshotServer server = StreamingServer();
        _snapshotConfig.Streaming = false;
        _snapshotPath = Path.Combine(_snapshotConfig.SnapshotDirectory, _snapshotConfig.SnapshotFileName);
        string data = Path.Combine(_dbPath, "state", "000001.sst");
        // The probe, then the download: while it runs, an extraction the lock does not keep out marks the database directory.
        int requests = 0;
        server.BeforeResponse = _ =>
        {
            if (Interlocked.Increment(ref requests) == 2)
            {
                Directory.CreateDirectory(_dbPath);
                File.WriteAllBytes(MarkerPath, [4, 5, 6]);
                if (withData)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(data)!);
                    File.WriteAllBytes(data, [1, 2, 3]);
                }
            }

            return Task.CompletedTask;
        };

        IOException exception = (await Assert.ThrowsAsync<IOException>(
            () => new InitDatabaseSnapshot(_api, DrivesWithFreeSpace(long.MaxValue)).Execute(CancellationToken.None)))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception.Message, Does.Contain("was not completed, or is still running in another process").And.Contain("empty the directory by hand"),
                "the claim must say that another extraction marked the directory");
            Assert.That(File.ReadAllBytes(MarkerPath), Is.EqualTo(new byte[] { 4, 5, 6 }), "the other extraction's marker must stay as it was");
            if (withData)
                Assert.That(File.ReadAllBytes(data), Is.EqualTo(new byte[] { 1, 2, 3 }), "the other extraction's file must stay as it was");
            Assert.That(Directory.GetFileSystemEntries(_dbPath, "*", SearchOption.AllDirectories).Length, Is.EqualTo(withData ? 3 : 1), "nothing may be extracted");
        }
    }

    [TestCase(false, TestName = "ConfirmClaim_ContentBesideTheNewMarker_RemovesTheMarkerAndThrows")]
    [TestCase(true, TestName = "ConfirmClaim_ContentBesideTheNewMarkerWithMaskedPaths_RemovesTheMarkerAndRedactsThePath")]
    public void ConfirmClaim_ContentBesideTheNewMarker_RemovesTheMarkerAndThrows(bool masked)
    {
        // What the claim finds when another initializer, which the lock did not keep out, completed its extraction between
        // the check before the create and the create. A test cannot time that, so the claim's last step is called on its
        // own: after a claim of the empty directory, with that database written beside the new marker.
        SnapshotDatabase.BeginExtraction(_dbPath);
        string completed = Path.Combine(_dbPath, "state", "000001.sst");
        Directory.CreateDirectory(Path.GetDirectoryName(completed)!);
        File.WriteAllBytes(completed, [1, 2, 3]);
        bool wasMasked = SensitiveLogMasking.Enabled;
        SensitiveLogMasking.Enabled = masked;
        IOException exception;
        try
        {
            exception = Assert.Throws<IOException>(() => SnapshotDatabase.ConfirmClaim(_dbPath))!;
        }
        finally
        {
            SensitiveLogMasking.Enabled = wasMasked;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception.Message, Does.Contain("holds content when the snapshot extraction would begin"), "the claim must report the content, as the check before the create does");
            Assert.That(exception.Message, masked ? Does.Not.Contain(_dbPath) : Does.Contain(_dbPath), "the error names the directory unless paths are masked");
            Assert.That(File.Exists(MarkerPath), Is.False, "the claim must remove the marker it created, as it extracts nothing");
            Assert.That(Directory.GetFileSystemEntries(_dbPath), Is.EquivalentTo(new[] { Path.GetDirectoryName(completed) }), "only the content may stay");
            Assert.That(File.ReadAllBytes(completed), Is.EqualTo(new byte[] { 1, 2, 3 }), "the content must keep its bytes");
        }
    }

    [Test]
    public void ConfirmClaim_NothingBesideTheNewMarker_KeepsTheMarker()
    {
        // A fresh volume: lost+found is skipped by name, as at admission.
        Directory.CreateDirectory(Path.Combine(_dbPath, "lost+found"));
        SnapshotDatabase.BeginExtraction(_dbPath);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => SnapshotDatabase.ConfirmClaim(_dbPath), Throws.Nothing, "a directory that holds only the marker and lost+found is the claim's");
            Assert.That(File.ReadAllText(MarkerPath), Is.EqualTo("Nethermind snapshot extraction in progress"), "the marker must stay");
        }
    }

    [Test]
    public void BeginExtraction_FileAtTheDatabasePath_ReportsItAsContent()
    {
        // A file that took the database path after admission. The check before the create reports it as content; without
        // that check, creating the directory would fail on the file with a bare I/O error.
        File.WriteAllBytes(_dbPath, [1, 2, 3]);

        IOException exception = Assert.Throws<IOException>(() => SnapshotDatabase.BeginExtraction(_dbPath))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception.Message, Does.Contain("holds content when the snapshot extraction would begin"), "the check before the create must report the file as content");
            Assert.That(File.ReadAllBytes(_dbPath), Is.EqualTo(new byte[] { 1, 2, 3 }), "the file must keep its bytes");
        }
    }

    [TestCase(false, TestName = "Execute_DatabaseDirectoryThatCannotBeSearched_StopsWithoutTakingItForADatabase")]
    [TestCase(true, TestName = "Execute_DatabaseDirectoryThatCannotBeSearchedWithMaskedPaths_StopsAndRedactsTheWholeChain")]
    [Platform(Include = "Linux")] // Unix permissions
    [SupportedOSPlatform("linux")]
    public async Task Execute_DatabaseDirectoryThatCannotBeSearched_StopsWithoutTakingItForADatabase(bool masked)
    {
        // As another user than root the marker cannot be looked up; as root it is found. Either way the start must stop,
        // and only a marker that was found may be reported as one.
        WriteSnapshotTar();
        AdvanceCheckpoint(SnapshotStage.Verified);
        string data = Path.Combine(_dbPath, "000001.sst");
        Directory.CreateDirectory(_dbPath);
        File.WriteAllBytes(MarkerPath, []);
        File.WriteAllBytes(data, [1, 2, 3]);
        UnixFileMode mode = File.GetUnixFileMode(_dbPath);
        File.SetUnixFileMode(_dbPath, UnixFileMode.None);
        bool wasMasked = SensitiveLogMasking.Enabled;
        SensitiveLogMasking.Enabled = masked;
        bool denied = !CanSearch(_dbPath);
        IOException exception;
        try
        {
            exception = (await Assert.ThrowsAsync<IOException>(
                () => new InitDatabaseSnapshot(_api, DrivesWithFreeSpace(long.MaxValue)).Execute(CancellationToken.None)))!;
        }
        finally
        {
            SensitiveLogMasking.Enabled = wasMasked;
            File.SetUnixFileMode(_dbPath, mode);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception.Message, Does.Contain(".nethermind-snapshot-extracting"), "the error must name what could not be checked or was found");
            Assert.That(exception.Message, denied
                ? Does.Contain("Could not check").And.Not.Contain("was not completed")
                : Does.Contain("was not completed").And.Not.Contain("Could not check"),
                "a marker that could not be looked up must not be reported as found, and one that was found must be");
            if (masked)
            {
                Assert.That(exception.InnerException, Is.Null, "the cause names the path, so it is dropped when paths are masked");
                for (Exception? link = exception; link is not null; link = link.InnerException)
                    Assert.That(link.Message, Does.Not.Contain(_dbPath), "no message in the chain may name the path");
            }
            else
            {
                Assert.That(exception.Message, Does.Contain(_dbPath), "the error must name the directory");
            }

            Assert.That(File.ReadAllBytes(data), Is.EqualTo(new byte[] { 1, 2, 3 }), "nothing may be changed");
            Assert.That(File.Exists(MarkerPath), Is.True, "the marker must stay");
            Assert.That(File.Exists(_snapshotPath), Is.True, "nothing may be extracted");
        }
    }

    [Test]
    [Platform(Include = "Linux")] // Unix permissions
    [SupportedOSPlatform("linux")]
    public async Task Execute_DatabaseDirectoryThatCannotBeListed_KeepsItAndSkipsTheSnapshot()
    {
        // Mode 0111: the marker can be looked up, but the directory cannot be listed, so what it holds is unknown and it
        // counts as holding content. As root it can be listed anyway, the file is found, and the outcome is the same.
        using FlakySnapshotServer server = StreamingServer();
        _snapshotConfig.Streaming = false;
        string synced = Path.Combine(_dbPath, "000001.sst");
        Directory.CreateDirectory(_dbPath);
        File.WriteAllBytes(synced, [1, 2, 3]);
        UnixFileMode mode = File.GetUnixFileMode(_dbPath);
        File.SetUnixFileMode(_dbPath, UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
        // Bounded: a start that took the directory for empty would download the archive first.
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
        try
        {
            await new InitDatabaseSnapshot(_api, DrivesWithFreeSpace(long.MaxValue)).Execute(timeout.Token);
        }
        finally
        {
            File.SetUnixFileMode(_dbPath, mode);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.ReadAllBytes(synced), Is.EqualTo(new byte[] { 1, 2, 3 }), "the file must keep its bytes");
            Assert.That(Directory.GetFileSystemEntries(_dbPath), Is.EquivalentTo(new[] { synced }), "nothing may be extracted, and the directory must not be marked");
            Assert.That(server.RequestCount, Is.Zero, "the snapshot must be skipped");
        }
    }

    [Test]
    [Platform(Include = "Linux")] // the 4,096-byte path limit
    public async Task Execute_FileAtALongDatabasePath_KeepsItWithoutLookingBelowIt()
    {
        string dbPath = LongDatabasePath();
        File.WriteAllBytes(dbPath, [1, 2, 3]);
        _api.Config<IInitConfig>().Returns(new InitConfig { BaseDbPath = dbPath });
        WriteSnapshotTar();
        AdvanceCheckpoint(SnapshotStage.Verified);

        await new InitDatabaseSnapshot(_api, DrivesWithFreeSpace(long.MaxValue)).Execute(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.ReadAllBytes(dbPath), Is.EqualTo(new byte[] { 1, 2, 3 }), "a regular file at the database path counts as content: it is kept and the snapshot skipped");
            Assert.That(File.Exists(_snapshotPath), Is.True, "the snapshot must be skipped");
        }
    }

    [Test]
    [Platform(Include = "Linux")] // the 4,096-byte path limit
    public async Task Execute_LinkToAFileAtALongDatabasePath_StopsWhenTheMarkerCannotBeLookedUp()
    {
        // A link is looked up below, as a linked database directory is; here the marker's path exceeds the limit, so the
        // lookup fails and the start stops instead of taking the link for content.
        string target = Path.Combine(_tempDir.Path, "target");
        File.WriteAllBytes(target, [1, 2, 3]);
        string dbPath = LongDatabasePath();
        File.CreateSymbolicLink(dbPath, target);
        _api.Config<IInitConfig>().Returns(new InitConfig { BaseDbPath = dbPath });
        WriteSnapshotTar();
        AdvanceCheckpoint(SnapshotStage.Verified);
        byte[] archive = File.ReadAllBytes(_snapshotPath);

        IOException exception = (await Assert.ThrowsAsync<IOException>(
            () => new InitDatabaseSnapshot(_api, DrivesWithFreeSpace(long.MaxValue)).Execute(CancellationToken.None)))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception.Message, Does.Contain("Could not check"), "the start must stop with the inspection error");
            Assert.That(new FileInfo(dbPath).LinkTarget, Is.EqualTo(target), "the link must stay");
            Assert.That(File.ReadAllBytes(target), Is.EqualTo(new byte[] { 1, 2, 3 }), "the link's target must stay as it was");
            Assert.That(File.ReadAllBytes(_snapshotPath), Is.EqualTo(archive), "the staged archive must stay");
        }
    }

    // Build a 4,080-byte UTF-8 path using 200-byte ASCII parent components and a final name of at most 220 bytes. The
    // sibling lock path fits and the marker path exceeds the Linux limit.
    private string LongDatabasePath()
    {
        string parent = _tempDir.Path;
        while (LongPathLength - Encoding.UTF8.GetByteCount(parent) - 1 > 220)
            parent = Path.Combine(parent, new string('p', 200));
        string dbPath = Path.Combine(parent, new string('d', LongPathLength - Encoding.UTF8.GetByteCount(parent) - 1));
        Directory.CreateDirectory(parent);
        Assert.That(Encoding.UTF8.GetByteCount(dbPath), Is.EqualTo(LongPathLength), "precondition: the path has its length in bytes");
        return dbPath;
    }

    [Test]
    public async Task Execute_FileAtTheDatabasePath_KeepsItAndSkipsTheSnapshot()
    {
        WriteSnapshotTar();
        AdvanceCheckpoint(SnapshotStage.Verified);
        File.WriteAllBytes(_dbPath, [1, 2, 3]);

        await new InitDatabaseSnapshot(_api, DrivesWithFreeSpace(long.MaxValue)).Execute(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.ReadAllBytes(_dbPath), Is.EqualTo(new byte[] { 1, 2, 3 }), "a regular file at the database path counts as content: it is kept and the snapshot skipped");
            Assert.That(File.Exists(_snapshotPath), Is.True, "the snapshot must be skipped");
        }
    }

    [TestCase(false, TestName = "Execute_EmptyLinkedSubdirectoryWithoutMarker_KeepsItAndSkipsTheSnapshot")]
    [TestCase(true, TestName = "Execute_ContentOnlyInLinkedSubdirectoryWithoutMarker_KeepsItAndSkipsTheSnapshot")]
    [Platform(Include = "Linux")] // creating links needs a privilege on Windows
    public async Task Execute_LinkedSubdirectoryWithoutMarker_KeepsItAndSkipsTheSnapshot(bool targetHoldsFiles)
    {
        WriteSnapshotTar();
        AdvanceCheckpoint(SnapshotStage.Verified);
        // Another disk: a link is content, so nothing is written through it and it is not removed.
        string target = Path.Combine(_tempDir.Path, "other", "state");
        Directory.CreateDirectory(target);
        if (targetHoldsFiles)
            File.WriteAllBytes(Path.Combine(target, "000001.sst"), [1, 2, 3]);
        string link = Path.Combine(_dbPath, "state");
        Directory.CreateDirectory(_dbPath);
        Directory.CreateSymbolicLink(link, target);

        await new InitDatabaseSnapshot(_api, DrivesWithFreeSpace(long.MaxValue)).Execute(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(new DirectoryInfo(link).LinkTarget, Is.EqualTo(target), "the link must stay");
            Assert.That(Directory.EnumerateFileSystemEntries(target).Count(), Is.EqualTo(targetHoldsFiles ? 1 : 0), "the linked disk must stay as it was");
            Assert.That(File.Exists(Path.Combine(_dbPath, "state.bin")), Is.False, "nothing may be extracted next to the link");
            Assert.That(File.Exists(_snapshotPath), Is.True, "the snapshot must be skipped");
        }
    }

    [Test]
    [Platform(Include = "Linux")] // creating links needs a privilege on Windows
    public async Task Execute_EmptyDatabaseDirectoryThatIsALink_InitializesItsTarget()
    {
        WriteSnapshotTar();
        AdvanceCheckpoint(SnapshotStage.Verified);
        string target = Path.Combine(_tempDir.Path, "other", "db");
        Directory.CreateDirectory(target);
        Directory.CreateSymbolicLink(_dbPath, target);

        await new InitDatabaseSnapshot(_api, DrivesWithFreeSpace(long.MaxValue)).Execute(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(new DirectoryInfo(_dbPath).LinkTarget, Is.EqualTo(target), "the link must stay");
            Assert.That(File.Exists(Path.Combine(target, "state.bin")), Is.True, "an empty linked database directory is initialized through the link");
            Assert.That(File.Exists(Path.Combine(target, ".nethermind-snapshot-extracting")), Is.False, "the marker must be removed after success");
        }
    }

    [TestCase("file in it", TestName = "Execute_LostAndFoundHoldingAFile_InitializesAroundIt")]
    [TestCase("file", TestName = "Execute_FileNamedLostAndFound_InitializesAroundIt")]
    [TestCase("link", TestName = "Execute_LinkNamedLostAndFound_InitializesAroundIt")]
    public async Task Execute_LostAndFoundOfAnyKind_InitializesAroundIt(string lostAndFound)
    {
        if (lostAndFound == "link" && !OperatingSystem.IsLinux())
            Assert.Ignore("Links are made here on Linux only.");
        WriteSnapshotTar();
        AdvanceCheckpoint(SnapshotStage.Verified);
        string path = Path.Combine(_dbPath, "lost+found");
        Directory.CreateDirectory(_dbPath);
        switch (lostAndFound)
        {
            case "file in it":
                Directory.CreateDirectory(path);
                File.WriteAllBytes(Path.Combine(path, "#1234"), [1]);
                break;
            case "file":
                File.WriteAllBytes(path, [1]);
                break;
            default:
                Directory.CreateSymbolicLink(path, Directory.CreateDirectory(Path.Combine(_tempDir.Path, "other")).FullName);
                break;
        }

        Dictionary<string, byte[]> content = ContentOf(_dbPath);

        await new InitDatabaseSnapshot(_api, DrivesWithFreeSpace(long.MaxValue)).Execute(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.Exists(Path.Combine(_dbPath, "state.bin")), Is.True, "lost+found is skipped by name, whatever it is, as on master");
            Assert.That(ContentOf(_dbPath).Where(entry => content.ContainsKey(entry.Key)).ToDictionary(), Is.EqualTo(content), "lost+found must stay as it was");
        }
    }

    [TestCase(false, TestName = "Execute_TarEntryInLostAndFound_StopsWithoutWritingIntoIt")]
    [TestCase(true, TestName = "Execute_ZipEntryInLostAndFound_StopsWithoutWritingIntoIt")]
    public async Task Execute_ArchiveEntryInLostAndFound_StopsWithoutWritingIntoIt(bool zip)
    {
        // What a filesystem check saved: the database directory still counts as empty, and the file must keep its bytes.
        // The archive aims at another, absent file there, so only the refusal can keep it out.
        string recovered = Path.Combine(_dbPath, "lost+found", "#1234");
        Directory.CreateDirectory(Path.GetDirectoryName(recovered)!);
        File.WriteAllBytes(recovered, [7, 7, 7]);
        Dictionary<string, byte[]> files = new() { ["state/a.sst"] = [1], ["lost+found/#5678"] = [2] };
        if (zip)
        {
            _snapshotConfig.SnapshotFileName = "snapshot.zip";
            _snapshotPath = Path.Combine(_snapshotConfig.SnapshotDirectory, _snapshotConfig.SnapshotFileName);
        }

        File.WriteAllBytes(_snapshotPath, zip ? TestArchive.BuildZip(files) : TestArchive.BuildTar(files));
        AdvanceCheckpoint(SnapshotStage.Verified);

        IOException exception = (await Assert.ThrowsAsync<IOException>(
            () => new InitDatabaseSnapshot(_api, DrivesWithFreeSpace(long.MaxValue)).Execute(CancellationToken.None)))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception.Message, Does.Contain("lost+found"), "the error must name what the archive would write into");
            Assert.That(File.ReadAllBytes(recovered), Is.EqualTo(new byte[] { 7, 7, 7 }), "a recovered file must keep its bytes");
            Assert.That(Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(recovered)!).Count(), Is.EqualTo(1), "nothing may be written into lost+found");
            Assert.That(File.Exists(Path.Combine(_dbPath, "state", "a.sst")), Is.EqualTo(!zip),
                "a tar entry is refused when the extraction reaches it; a ZIP archive is checked whole before its first entry is written");
            Assert.That(File.Exists(MarkerPath), Is.True, "the extraction that stopped must stay marked for the operator");
        }
    }

    [TestCase("lost+found", TestName = "Execute_TarFileEntryNamedLostAndFound_StopsWithoutCreatingIt")]
    [TestCase(".nethermind-snapshot-extracting", TestName = "Execute_TarEntryAtTheMarkerPath_StopsAndKeepsTheMarker")]
    public async Task Execute_TarEntryAtAReservedPath_StopsWithoutWritingThere(string name)
    {
        File.WriteAllBytes(_snapshotPath, TestArchive.BuildTar(new Dictionary<string, byte[]> { ["state/a.sst"] = [1], [name] = [2] }));
        AdvanceCheckpoint(SnapshotStage.Verified);

        IOException exception = (await Assert.ThrowsAsync<IOException>(
            () => new InitDatabaseSnapshot(_api, DrivesWithFreeSpace(long.MaxValue)).Execute(CancellationToken.None)))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception.Message, Does.Contain("would extract into lost+found"), "the archive entry must be refused");
            Assert.That(File.Exists(Path.Combine(_dbPath, "state", "a.sst")), Is.True, "precondition: the extraction wrote files before the entry");
            Assert.That(Path.Exists(Path.Combine(_dbPath, "lost+found")), Is.False, "no file may be created at lost+found");
            Assert.That(File.ReadAllText(MarkerPath), Is.EqualTo("Nethermind snapshot extraction in progress"),
                "the marker must stay as the extraction wrote it, or a later start would take the partial extraction for a database");
        }
    }

    [TestCase(false, "directory", TestName = "Execute_TarWithTheDirectoryEntryOfLostAndFound_ExtractsAroundAnEmptyOne")]
    [TestCase(false, "absent", TestName = "Execute_TarWithTheDirectoryEntryOfLostAndFound_DoesNotCreateIt")]
    [TestCase(false, "file", TestName = "Execute_TarWithTheDirectoryEntryOfLostAndFound_ExtractsAroundAFileByThatName")]
    [TestCase(true, "directory", TestName = "Execute_ZipWithTheDirectoryEntryOfLostAndFound_ExtractsAroundAnEmptyOne")]
    [TestCase(true, "absent", TestName = "Execute_ZipWithTheDirectoryEntryOfLostAndFound_DoesNotCreateIt")]
    [TestCase(true, "file", TestName = "Execute_ZipWithTheDirectoryEntryOfLostAndFound_ExtractsAroundAFileByThatName")]
    public async Task Execute_ArchiveWithTheDirectoryEntryOfLostAndFound_SkipsIt(bool zip, string onDisk)
    {
        // The archive of a database at a mount root holds the directory entry of its lost+found, which the extraction skips.
        string lostAndFound = Path.Combine(_dbPath, "lost+found");
        Directory.CreateDirectory(_dbPath);
        if (onDisk == "directory")
            Directory.CreateDirectory(lostAndFound);
        else if (onDisk == "file")
            File.WriteAllBytes(lostAndFound, [7, 7, 7]);
        UseArchiveWithTheDirectoryEntryOfLostAndFound(zip, TestArchive.BuildFiles());

        await new InitDatabaseSnapshot(_api, DrivesWithFreeSpace(long.MaxValue)).Execute(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.ReadAllBytes(Path.Combine(_dbPath, "state", "a42.sst")), Is.EqualTo(TestArchive.BuildFiles()["state/a42.sst"]), "the snapshot must be extracted");
            Assert.That(File.Exists(MarkerPath), Is.False, "the marker must be removed after success");
            switch (onDisk)
            {
                case "directory":
                    Assert.That(Directory.EnumerateFileSystemEntries(lostAndFound), Is.Empty, "lost+found must stay empty");
                    break;
                case "absent":
                    Assert.That(Path.Exists(lostAndFound), Is.False, "the extraction must not create lost+found");
                    break;
                default:
                    Assert.That(File.ReadAllBytes(lostAndFound), Is.EqualTo(new byte[] { 7, 7, 7 }), "a file named lost+found must stay as it was");
                    break;
            }
        }
    }

    [TestCase(false, TestName = "Execute_TarWithOnlyTheDirectoryEntryOfLostAndFound_FailsTheEmptyOutputCheck")]
    [TestCase(true, TestName = "Execute_ZipWithOnlyTheDirectoryEntryOfLostAndFound_FailsTheEmptyOutputCheck")]
    public async Task Execute_ArchiveWithOnlyTheDirectoryEntryOfLostAndFound_FailsTheEmptyOutputCheck(bool zip)
    {
        UseArchiveWithTheDirectoryEntryOfLostAndFound(zip, []);

        InvalidOperationException exception = (await Assert.ThrowsAsync<InvalidOperationException>(
            () => new InitDatabaseSnapshot(_api, DrivesWithFreeSpace(long.MaxValue)).Execute(CancellationToken.None)))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception.Message, Does.Contain("produced no files"), "an archive with nothing but the recovery directory is empty");
            Assert.That(Path.Exists(Path.Combine(_dbPath, "lost+found")), Is.False, "the extraction must not create lost+found");
            Assert.That(File.Exists(MarkerPath), Is.True, "the extraction that stopped must stay marked for the operator");
        }
    }

    [TestCase("state", false, TestName = "Execute_ZipDirectoryEntryThatHoldsData_StopsBeforeWritingAnything")]
    [TestCase("lost+found", false, TestName = "Execute_ZipLostAndFoundEntryThatHoldsData_StopsBeforeWritingAnything")]
    [TestCase("state", true, TestName = "Execute_ZipDirectoryEntryThatHoldsDataAfterAGoodFile_StopsBeforeWritingAnything")]
    public async Task Execute_ZipDirectoryEntryThatHoldsData_StopsBeforeWritingAnything(string directory, bool directoryLast)
    {
        // Alone, before a good file, or after one: the runtime refuses such an entry, and an extraction that skipped or
        // created it would drop its bytes and could complete. After a good file, only a check of every entry before the
        // first is written keeps that file out.
        Dictionary<string, byte[]> files = directory == "state" && !directoryLast ? [] : new() { [directoryLast ? "headers/b.sst" : "state/a.sst"] = [1] };
        _snapshotConfig.SnapshotFileName = "snapshot.zip";
        _snapshotPath = Path.Combine(_snapshotConfig.SnapshotDirectory, _snapshotConfig.SnapshotFileName);
        byte[] archive = TestArchive.BuildZipWithDataInADirectoryEntry(directory, files, directoryLast);
        File.WriteAllBytes(_snapshotPath, archive);
        AdvanceCheckpoint(SnapshotStage.Verified);

        IOException exception = (await Assert.ThrowsAsync<IOException>(
            () => new InitDatabaseSnapshot(_api, DrivesWithFreeSpace(long.MaxValue)).Execute(CancellationToken.None)))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception.Message, Does.Contain("is a directory entry that holds data"), "the entry must be refused");
            Assert.That(Directory.GetFileSystemEntries(_dbPath), Is.EquivalentTo(new[] { MarkerPath }), "nothing may be extracted, and the extraction stays marked");
            Assert.That(File.ReadAllBytes(_snapshotPath), Is.EqualTo(archive), "the archive must stay");
            Assert.That(ReadCheckpoint(), Is.EqualTo(SnapshotStage.Verified), "the checkpoint must not advance");
        }
    }

    [Test]
    public async Task Execute_ZipEntryNamedByAnAbsolutePathOutside_StopsBeforeWritingAnything()
    {
        // On Windows a drive-absolute name, which the runtime's renaming would turn into a relative one.
        string outside = Path.Combine(_tempDir.Path, "outside.bin");
        _snapshotConfig.SnapshotFileName = "snapshot.zip";
        _snapshotPath = Path.Combine(_snapshotConfig.SnapshotDirectory, _snapshotConfig.SnapshotFileName);
        File.WriteAllBytes(_snapshotPath, TestArchive.BuildZip(new Dictionary<string, byte[]> { ["state/a.sst"] = [1], [outside.Replace('\\', '/')] = [2] }));
        AdvanceCheckpoint(SnapshotStage.Verified);

        IOException exception = (await Assert.ThrowsAsync<IOException>(
            () => new InitDatabaseSnapshot(_api, DrivesWithFreeSpace(long.MaxValue)).Execute(CancellationToken.None)))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception.Message, Does.Contain("outside the destination directory"), "the entry must be refused");
            Assert.That(Path.Exists(outside), Is.False, "nothing may be written outside");
            Assert.That(Directory.GetFileSystemEntries(_dbPath), Is.EquivalentTo(new[] { MarkerPath }), "a ZIP archive is checked whole before its first entry is written");
        }
    }

    [Test]
    public async Task Execute_ZipWithTwoEntriesOfOneName_StopsWithoutOverwritingTheFirst()
    {
        string first = Path.Combine(_dbPath, "state", "a.sst");
        _snapshotConfig.SnapshotFileName = "snapshot.zip";
        _snapshotPath = Path.Combine(_snapshotConfig.SnapshotDirectory, _snapshotConfig.SnapshotFileName);
        File.WriteAllBytes(_snapshotPath, TestArchive.BuildZipOfEntries(("state/a.sst", [1]), ("state/a.sst", [2, 2])));
        AdvanceCheckpoint(SnapshotStage.Verified);

        IOException exception = (await Assert.ThrowsAsync<IOException>(
            () => new InitDatabaseSnapshot(_api, DrivesWithFreeSpace(long.MaxValue)).Execute(CancellationToken.None)))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception.Message, Does.Contain("already exists"), "the second entry must not overwrite the first");
            Assert.That(File.ReadAllBytes(first), Is.EqualTo(new byte[] { 1 }), "the first entry must keep its bytes");
            Assert.That(File.ReadAllText(MarkerPath), Is.EqualTo("Nethermind snapshot extraction in progress"), "the extraction that stopped must stay marked for the operator");
            Assert.That(ReadCheckpoint(), Is.EqualTo(SnapshotStage.Verified), "the checkpoint must not advance");
        }
    }

    private void UseArchiveWithTheDirectoryEntryOfLostAndFound(bool zip, Dictionary<string, byte[]> files)
    {
        if (zip)
        {
            _snapshotConfig.SnapshotFileName = "snapshot.zip";
            _snapshotPath = Path.Combine(_snapshotConfig.SnapshotDirectory, _snapshotConfig.SnapshotFileName);
        }

        File.WriteAllBytes(_snapshotPath, zip ? TestArchive.BuildZip(files, emptyDirectory: "lost+found") : TestArchive.BuildTar(files, emptyDirectory: "lost+found"));
        AdvanceCheckpoint(SnapshotStage.Verified);
    }

    [Test]
    [Platform(Include = "Linux")] // Unix permissions
    [SupportedOSPlatform("linux")]
    public async Task Execute_LostAndFoundThatCannotBeListed_Initializes()
    {
        // A fresh ext4 volume as a node that does not run as root sees it: lost+found is root's, mode 0700. As root every
        // directory stays readable, so the case is a real one only as another user.
        WriteSnapshotTar();
        AdvanceCheckpoint(SnapshotStage.Verified);
        string lostAndFound = Path.Combine(_dbPath, "lost+found");
        Directory.CreateDirectory(lostAndFound);
        UnixFileMode mode = File.GetUnixFileMode(lostAndFound);
        File.SetUnixFileMode(lostAndFound, UnixFileMode.None);
        try
        {
            await new InitDatabaseSnapshot(_api, DrivesWithFreeSpace(long.MaxValue)).Execute(CancellationToken.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(File.Exists(Path.Combine(_dbPath, "state.bin")), Is.True, "lost+found is skipped by name and never listed");
                Assert.That(File.Exists(MarkerPath), Is.False, "the marker must be removed after success");
            }
        }
        finally
        {
            File.SetUnixFileMode(lostAndFound, mode);
        }
    }

    [TestCase("", false, TestName = "Execute_SnapshotDirectoryIsTheDatabaseDirectory_StopsBeforeAnyRequest")]
    [TestCase("", true, TestName = "Execute_StreamingWithTheDatabaseDirectoryAsSnapshotDirectory_StopsBeforeAnyRequest")]
    [TestCase("snapshot", false, TestName = "Execute_SnapshotDirectoryInsideTheDatabaseDirectory_StopsBeforeAnyRequest")]
    [TestCase("other/../snapshot/", true, TestName = "Execute_StreamingWithASnapshotDirectoryInsideTheDatabaseDirectory_StopsBeforeAnyRequest")]
    public async Task Execute_SnapshotDirectoryInTheDatabase_StopsBeforeAnyRequest(string inside, bool streaming)
    {
        using FlakySnapshotServer server = StreamingServer();
        _snapshotConfig.Streaming = streaming;
        _snapshotConfig.SnapshotDirectory = Path.Combine(_dbPath, inside);
        // Bounded: a start that went on would keep retrying its download into a snapshot directory it did not create.
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));

        InvalidOperationException exception = (await Assert.ThrowsAsync<InvalidOperationException>(
            () => new InitDatabaseSnapshot(_api, DrivesWithFreeSpace(long.MaxValue)).Execute(timeout.Token)))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception.Message, Does.Contain("Snapshot.SnapshotDirectory"), "the start must name the setting to change");
            Assert.That(server.RequestCount, Is.Zero, "nothing may be downloaded");
            Assert.That(Directory.Exists(_dbPath), Is.False, "nothing may be created in the database directory, the snapshot directory included");
        }
    }

    [TestCase("sub/snapshot.tar.zst", TestName = "Execute_SnapshotFileNameWithADirectory_StopsBeforeAnyRequest")]
    [TestCase("../snapshot.tar.zst", TestName = "Execute_SnapshotFileNameOutsideTheSnapshotDirectory_StopsBeforeAnyRequest")]
    [TestCase("in the database", TestName = "Execute_RootedSnapshotFileName_StopsBeforeAnyRequest")]
    [TestCase("..", TestName = "Execute_SnapshotFileNameOfTheParentDirectory_StopsBeforeAnyRequest")]
    public async Task Execute_SnapshotFileNameThatIsNoPlainName_StopsBeforeAnyRequest(string name)
    {
        using FlakySnapshotServer server = StreamingServer();
        _snapshotConfig.Streaming = false;
        _snapshotConfig.SnapshotFileName = name == "in the database" ? Path.Combine(_dbPath, "snapshot.tar.zst") : name;
        string[] staging = Directory.GetFileSystemEntries(_snapshotConfig.SnapshotDirectory);
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));

        InvalidOperationException exception = (await Assert.ThrowsAsync<InvalidOperationException>(
            () => new InitDatabaseSnapshot(_api, DrivesWithFreeSpace(long.MaxValue)).Execute(timeout.Token)))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception.Message, Does.Contain("Snapshot.SnapshotFileName"), "the start must name the setting to change");
            Assert.That(server.RequestCount, Is.Zero, "nothing may be downloaded");
            Assert.That(Directory.Exists(_dbPath), Is.False, "nothing may be written into the database directory");
            Assert.That(Directory.GetFileSystemEntries(_snapshotConfig.SnapshotDirectory), Is.EquivalentTo(staging), "nothing may be written into the snapshot directory");
        }
    }

    [TestCase(false, TestName = "Execute_SnapshotDirectoryBesideTheDatabaseWithTheSameStart_Initializes")]
    [TestCase(true, TestName = "Execute_DatabaseThatHoldsContentAndTheSnapshotDirectorySetting_KeepsItWhateverTheSetting")]
    public async Task Execute_SnapshotDirectoryThatNeedsNoCheck_GoesOn(bool populated)
    {
        using FlakySnapshotServer server = StreamingServer();
        // Beside: whole path components count, so db-snapshot is not inside db.
        _snapshotConfig.SnapshotDirectory = populated ? Path.Combine(_dbPath, "snapshot") : _dbPath + "-snapshot";
        string synced = Path.Combine(_dbPath, "state", "000001.sst");
        if (populated)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(synced)!);
            File.WriteAllBytes(synced, [1, 2, 3]);
        }

        await new InitDatabaseSnapshot(_api, DrivesWithFreeSpace(long.MaxValue)).Execute(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            if (populated)
            {
                Assert.That(File.Exists(synced), Is.True, "a database that holds data is kept, whatever the setting");
                Assert.That(server.RequestCount, Is.Zero, "the snapshot must be skipped");
                Assert.That(Directory.Exists(_snapshotConfig.SnapshotDirectory), Is.False, "nothing may be created in the database directory");
            }
            else
            {
                Assert.That(File.Exists(Path.Combine(_dbPath, "state", "a42.sst")), Is.True, "a directory beside the database is a valid setting");
            }
        }
    }

    [TestCase(false, TestName = "Execute_CheckpointWriteFailsAfterTheExtraction_StopsAndTheNextStartKeepsTheDatabase")]
    [TestCase(true, TestName = "Execute_CheckpointWriteFailsAfterTheStreamedExtraction_StopsAndTheNextStartKeepsTheDatabase")]
    public async Task Execute_CheckpointWriteFailsAfterTheExtraction_StopsAndTheNextStartKeepsTheDatabase(bool streaming)
    {
        using FlakySnapshotServer server = StreamingServer();
        _snapshotConfig.Streaming = streaming;
        if (!streaming)
        {
            _snapshotPath = Path.Combine(_snapshotConfig.SnapshotDirectory, _snapshotConfig.SnapshotFileName);
            File.WriteAllBytes(_snapshotPath, server.Content);
            AdvanceCheckpoint(SnapshotStage.Verified);
        }

        SnapshotStage before = ReadCheckpoint();
        // A directory where the checkpoint writes its temporary file: the success checkpoint cannot be written.
        Directory.CreateDirectory(Path.Combine(_snapshotConfig.SnapshotDirectory, $"checkpoint_{_snapshotConfig.SnapshotFileName}.tmp"));
        TestLogger logger = new();
        _api.LogManager.Returns(new OneLoggerLogManager(new(logger)));
        InitDatabaseSnapshot step = new(_api, DrivesWithFreeSpace(long.MaxValue));

        Exception? failed = await Assert.CatchAsync(() => step.Execute(CancellationToken.None));
        Dictionary<string, byte[]> content = ContentOf(_dbPath);
        int requests = server.RequestCount;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(failed, Is.InstanceOf<IOException>().Or.InstanceOf<UnauthorizedAccessException>(), "the failed write must stop the start");
            Assert.That(failed!.Message, Does.Contain($"checkpoint_{_snapshotConfig.SnapshotFileName}.tmp"), "the error must name the path that failed");
            Assert.That(File.Exists(MarkerPath), Is.False, "the marker goes before the checkpoint once the extraction succeeded");
            Assert.That(File.ReadAllBytes(Path.Combine(_dbPath, "state", "a42.sst")), Is.EqualTo(TestArchive.BuildFiles()["state/a42.sst"]), "the database must be complete");
            Assert.That(ReadCheckpoint(), Is.EqualTo(before), "precondition: the checkpoint did not advance");
            Assert.That(logger.LogList.Any(static line => line.Contains("successfully initialized")), Is.False, "a start that fails must not report success");
            if (!streaming)
                Assert.That(File.ReadAllBytes(_snapshotPath), Is.EqualTo(server.Content), "the archive must stay until the extraction is recorded");
        }

        await step.Execute(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ContentOf(_dbPath), Is.EqualTo(content), "the next start must keep the complete database as it is");
            Assert.That(server.RequestCount, Is.EqualTo(requests), "the next start must not download again");
        }
    }

    [Test]
    public async Task Execute_SnapshotDirectoryInTheDatabaseByLetterCase_StopsWhereTheCaseIsIgnored()
    {
        using FlakySnapshotServer server = StreamingServer();
        // The database directory spelled in other letter case: the same directory on Windows and macOS, another one on Linux.
        _snapshotConfig.SnapshotDirectory = Path.Combine(Path.GetDirectoryName(_dbPath)!, "DB", "snapshot");
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
        Task run = new InitDatabaseSnapshot(_api, DrivesWithFreeSpace(long.MaxValue)).Execute(timeout.Token);

        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
        {
            InvalidOperationException exception = (await Assert.ThrowsAsync<InvalidOperationException>(() => run))!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(exception.Message, Does.Contain("Snapshot.SnapshotDirectory"), "the start must name the setting to change");
                Assert.That(server.RequestCount, Is.Zero, "nothing may be downloaded");
            }
        }
        else
        {
            await run;
            Assert.That(File.Exists(Path.Combine(_dbPath, "state", "a42.sst")), Is.True, "on Linux letter case tells two directories apart");
        }
    }

    // Whether this user may look up names in the directory: as root, permissions do not apply.
    private static bool CanSearch(string directory)
    {
        try
        {
            _ = File.GetAttributes(Path.Combine(directory, "probe"));
            return true;
        }
        catch (FileNotFoundException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    // Streaming from a server that counts the requests it gets.
    private FlakySnapshotServer StreamingServer()
    {
        FlakySnapshotServer server = new();
        byte[] archive = TestArchive.BuildTarZst(TestArchive.BuildFiles());
        server.Content = archive;
        _snapshotConfig.SnapshotFileName = "snapshot.tar.zst";
        _snapshotConfig.DownloadUrl = server.Url;
        _snapshotConfig.Streaming = true;
        _snapshotConfig.Checksum = Convert.ToHexString(SHA256.HashData(archive));
        return server;
    }

    [TestCase(true, TestName = "Execute_SecondStartDuringAStreamedExtraction_StopsAtOnceAndLetsTheFirstFinish")]
    [TestCase(false, TestName = "Execute_SecondStartDuringADownloadBeforeAnyMarker_StopsAtOnceAndLetsTheFirstFinish")]
    public async Task Execute_SecondStartDuringAnInitialization_StopsAtOnceAndLetsTheFirstFinish(bool streaming)
    {
        using FlakySnapshotServer server = StreamingServer();
        _snapshotConfig.Streaming = streaming;
        // The probe, then the archive: the first start is held at the archive request. Streaming, it has marked the
        // database by then; two-phase, it is downloading, before any marker, into the archive the second would share.
        TaskCompletionSource held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int requests = 0;
        server.BeforeResponse = async token =>
        {
            if (Interlocked.Increment(ref requests) != 2)
                return;
            held.TrySetResult();
            await resume.Task.WaitAsync(token);
        };
        string checkpointPath = Path.Combine(_snapshotConfig.SnapshotDirectory, $"checkpoint_{_snapshotConfig.SnapshotFileName}");
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(60));
        Task first = new InitDatabaseSnapshot(_api, DrivesWithFreeSpace(long.MaxValue)).Execute(timeout.Token);
        try
        {
            await held.Task.WaitAsync(TimeSpan.FromSeconds(30));
            string[] entries = Directory.GetFileSystemEntries(_tempDir.Path, "*", SearchOption.AllDirectories);
            SnapshotStage checkpoint = ReadCheckpoint();
            Stopwatch elapsed = Stopwatch.StartNew();

            IOException exception = (await Assert.ThrowsAsync<IOException>(
                () => new InitDatabaseSnapshot(_api, DrivesWithFreeSpace(long.MaxValue)).Execute(timeout.Token)))!;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(elapsed.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)), "the second start must stop at once");
                Assert.That(exception.Message, Does.Contain("Another process is initializing the database").And.Contain(LockPath),
                    "the second start must say that the first holds the lock, also while the first one's marker is there, and name the lock file");
                Assert.That(server.RequestCount, Is.EqualTo(2), "the second start must not request anything");
                Assert.That(File.Exists(MarkerPath), Is.EqualTo(streaming), "precondition: the first start is held where expected");
                Assert.That(Directory.GetFileSystemEntries(_tempDir.Path, "*", SearchOption.AllDirectories), Is.EquivalentTo(entries),
                    "the second start must leave the database, the archive, the checkpoint and the marker alone");
                Assert.That(ReadCheckpoint(), Is.EqualTo(checkpoint), "the second start must leave the checkpoint alone");
            }
        }
        finally
        {
            resume.TrySetResult();
        }

        await first;
        int requestsByTheFirst = server.RequestCount;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.ReadAllBytes(Path.Combine(_dbPath, "state", "a42.sst")), Is.EqualTo(TestArchive.BuildFiles()["state/a42.sst"]), "the first start must finish");
            Assert.That(File.Exists(MarkerPath), Is.False, "the first start must remove its marker when it finishes");
            Assert.That(File.ReadAllText(checkpointPath), Is.EqualTo(nameof(SnapshotStage.Completed)), "the first start must complete its checkpoint");
        }

        // The lock is free again: a later start takes it and skips the initialized database as before.
        await new InitDatabaseSnapshot(_api, DrivesWithFreeSpace(long.MaxValue)).Execute(timeout.Token);
        Assert.That(server.RequestCount, Is.EqualTo(requestsByTheFirst), "a later start must skip the initialized database");
    }

    [TestCase(false, TestName = "Execute_AfterFailedRun_ReleasesTheLock")]
    [TestCase(true, TestName = "Execute_AfterCancelledRun_ReleasesTheLock")]
    public async Task Execute_AfterFailedOrCancelledRun_ReleasesTheLock(bool cancel)
    {
        InitDatabaseSnapshot step = new(_api, DrivesWithFreeSpace(long.MaxValue));
        if (cancel)
        {
            // Stopped before the extraction begins, as Ctrl+C would.
            WriteSnapshotTar();
            AdvanceCheckpoint(SnapshotStage.Verified);
            using CancellationTokenSource stopped = new();
            stopped.Cancel();
            await Assert.CatchAsync<OperationCanceledException>(() => step.Execute(stopped.Token), "precondition: the run must be cancelled");
        }
        else
        {
            await FailExtraction(step);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.Exists(LockPath), Is.True, "the step must lock the database path with a file next to it");
            Assert.That(() => HoldLock().Dispose(), Throws.Nothing, "a run that failed or was cancelled must release its lock");
        }
    }

    [TestCase(false, TestName = "Execute_StopRequestedBeforeTheClaim_LeavesNoMarkerAndTheNextStartInitializes")]
    [TestCase(true, TestName = "Execute_StopRequestedBeforeTheClaimOnAnEmptyDatabaseDirectory_LeavesNoMarkerAndTheNextStartInitializes")]
    public async Task Execute_StopRequestedBeforeTheClaim_LeavesNoMarkerAndTheNextStartInitializes(bool emptyDirectory)
    {
        // The archive is staged and verified, so the stop is first looked at just before the claim. A marker there would
        // send the operator to empty a directory that this start never wrote into.
        WriteSnapshotTar();
        AdvanceCheckpoint(SnapshotStage.Verified);
        byte[] archive = File.ReadAllBytes(_snapshotPath);
        if (emptyDirectory)
            Directory.CreateDirectory(_dbPath);
        InitDatabaseSnapshot step = new(_api, DrivesWithFreeSpace(long.MaxValue));
        using CancellationTokenSource stopped = new();
        stopped.Cancel();

        await Assert.CatchAsync<OperationCanceledException>(() => step.Execute(stopped.Token), "the stop must end the start");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.Exists(MarkerPath), Is.False, "a stop requested before the claim must leave no marker");
            if (emptyDirectory)
                Assert.That(Directory.EnumerateFileSystemEntries(_dbPath), Is.Empty, "the database directory must stay empty");
            else
                Assert.That(Path.Exists(_dbPath), Is.False, "the database directory must not be created");
            Assert.That(File.ReadAllBytes(_snapshotPath), Is.EqualTo(archive), "the staged archive must stay");
            Assert.That(ReadCheckpoint(), Is.EqualTo(SnapshotStage.Verified), "the checkpoint must stay");
        }

        await step.Execute(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.Exists(Path.Combine(_dbPath, "state.bin")), Is.True, "the next start must initialize the database");
            Assert.That(File.Exists(MarkerPath), Is.False, "the marker must be removed after success");
            Assert.That(ReadCheckpoint(), Is.EqualTo(SnapshotStage.Completed), "the checkpoint must complete");
        }
    }

    [Test]
    public async Task Execute_StopRequestedDuringTheExtraction_KeepsTheMarkerAndReleasesTheLock()
    {
        // After the claim: the stop is requested at the extraction's first log line, so the extraction itself observes it.
        // The marker must stay for the operator.
        WriteSnapshotTar();
        AdvanceCheckpoint(SnapshotStage.Verified);
        byte[] archive = File.ReadAllBytes(_snapshotPath);
        using CancellationTokenSource stop = new();
        InterfaceLogger logger = Substitute.For<InterfaceLogger>();
        logger.IsInfo.Returns(true);
        logger.When(l => l.Info(Arg.Is<string>(line => line.Contains("Extracting snapshot to")))).Do(_ => stop.Cancel());
        // Made first: the logger reads the levels of the substitute, which must not happen inside Returns.
        OneLoggerLogManager logManager = new(new(logger));
        _api.LogManager.Returns(logManager);
        InitDatabaseSnapshot step = new(_api, DrivesWithFreeSpace(long.MaxValue));

        await Assert.CatchAsync<OperationCanceledException>(() => step.Execute(stop.Token), "the stop must end the start");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.ReadAllText(MarkerPath), Is.EqualTo("Nethermind snapshot extraction in progress"), "a stop after the claim must keep the marker");
            Assert.That(File.ReadAllBytes(_snapshotPath), Is.EqualTo(archive), "the staged archive must stay");
            Assert.That(ReadCheckpoint(), Is.EqualTo(SnapshotStage.Verified), "the checkpoint must not advance");
            Assert.That(() => HoldLock().Dispose(), Throws.Nothing, "a run stopped during the extraction must release its lock");
        }

        IOException exception = (await Assert.ThrowsAsync<IOException>(() => step.Execute(CancellationToken.None)))!;
        Assert.That(exception.Message, Does.Contain("was not completed"), "the next start must stop on the marker");
    }

    [Test]
    public async Task Execute_DatabasePathWithTrailingSeparator_KeepsTheLockNextToTheDirectory()
    {
        _api.Config<IInitConfig>().Returns(new InitConfig { BaseDbPath = _dbPath + Path.DirectorySeparatorChar });
        WriteSnapshotTar();
        AdvanceCheckpoint(SnapshotStage.Verified);

        await new InitDatabaseSnapshot(_api, DrivesWithFreeSpace(long.MaxValue)).Execute(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.Exists(LockPath), Is.True, "db/ and db must share the lock file next to the directory");
            Assert.That(File.Exists(Path.Combine(_dbPath, "state.bin")), Is.True, "a lock file inside would make a fresh database look non-empty");
        }
    }

    [TestCase(false, TestName = "Execute_LockPathIsADirectory_WarnsAndInitializes")]
    [TestCase(true, TestName = "Execute_LockFileNameTooLong_WarnsAndInitializes")]
    public async Task Execute_LockFileCannotBeOpened_WarnsAndInitializes(bool nameTooLong)
    {
        if (nameTooLong)
        {
            // With the suffix, the name exceeds the 255-byte limit: an IOException that is not a sharing violation.
            _dbPath = Path.Combine(_tempDir.Path, new string('d', 250));
            _api.Config<IInitConfig>().Returns(new InitConfig { BaseDbPath = _dbPath });
        }
        else
        {
            // Opening a directory as a file fails as a permission error does, with an UnauthorizedAccessException, also as root.
            Directory.CreateDirectory(LockPath);
        }

        WriteSnapshotTar();
        AdvanceCheckpoint(SnapshotStage.Verified);
        TestLogger logger = new();
        _api.LogManager.Returns(new OneLoggerLogManager(new(logger)));

        await new InitDatabaseSnapshot(_api, DrivesWithFreeSpace(long.MaxValue)).Execute(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.Exists(Path.Combine(_dbPath, "state.bin")), Is.True,
                "a lock file that cannot be opened is not another process's lock, and must not stop a start that worked before the lock existed");
            Assert.That(logger.LogList.Any(static line => line.Contains("Could not take the lock file")), Is.True, "the start must say it runs without the lock");
        }
    }

    [Test]
    [Platform(Include = "Linux")] // creating links needs a privilege on Windows
    public async Task Execute_LockPathIsALink_NeitherFollowsItNorStops()
    {
        // A dangling link that, followed, would create a file in the empty database directory and make it look populated.
        string target = Path.Combine(_dbPath, "lock-target");
        Directory.CreateDirectory(_dbPath);
        File.CreateSymbolicLink(LockPath, target);
        WriteSnapshotTar();
        AdvanceCheckpoint(SnapshotStage.Verified);
        TestLogger logger = new();
        _api.LogManager.Returns(new OneLoggerLogManager(new(logger)));

        await new InitDatabaseSnapshot(_api, DrivesWithFreeSpace(long.MaxValue)).Execute(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Path.Exists(target), Is.False, "the link must not be followed");
            Assert.That(new FileInfo(LockPath).LinkTarget, Is.EqualTo(target), "the link must stay");
            Assert.That(File.Exists(Path.Combine(_dbPath, "state.bin")), Is.True, "the start goes on without the lock, as when the lock file cannot be opened");
            Assert.That(logger.LogList.Any(static line => line.Contains("is a link, which the step does not follow")), Is.True, "the start must say it runs without the lock");
        }
    }

    [TestCase(1_000, 0, 2_500, TestName = "FreshDownload")]
    [TestCase(1_000, 400, 2_100, TestName = "ResumedDownload")]
    public void GetRequiredSpaceForDownload_ForGivenSizes_AddsRemainingBytesToExtractionEstimate(
        long totalSize, long existingSize, long expected) =>
        Assert.That(SnapshotDiskSpace.GetRequiredSpaceForDownload(totalSize, existingSize), Is.EqualTo(expected),
            "the pre-download requirement should be the remaining bytes plus the extraction estimate of the full snapshot");

    [TestCase(99, 1_000, true, TestName = "Check_DatabaseDriveShort_ThrowsIOException")]
    [TestCase(100, 99, false, TestName = "Check_OnlyLinkedDriveShort_DoesNotThrow")]
    public void Check_HoldsOnlyTheDatabaseDriveToTheWholeSize(long databaseDriveFree, long linkedDriveFree, bool throws)
    {
        IDriveInfo[] drives = [.. DrivesWithFreeSpace(databaseDriveFree), .. DrivesWithFreeSpace(linkedDriveFree)];

        Assert.That(() => SnapshotDiskSpace.Check(drives, 100, "extract"),
            throws ? Throws.TypeOf<IOException>() : Throws.Nothing,
            "only the database directory's drive must hold the whole snapshot; a linked disk holds only part of the database");
    }

    private long WriteSnapshotTar()
    {
        File.WriteAllBytes(_snapshotPath, TestArchive.BuildTar(SnapshotPayloadSize));
        return new FileInfo(_snapshotPath).Length;
    }

    // Makes the archive path a link to a file that is not there yet. The link is reached through a linked snapshot
    // directory and leaves it with "..", which the file system applies to the directory the link is really in.
    // Resolving the link from the path as written finds the unrelated file instead.
    private (string Archive, string Unrelated) LinkArchive()
    {
        string directory = Path.Combine(_tempDir.Path, "disk", "snapshots");
        Directory.CreateDirectory(directory);
        File.CreateSymbolicLink(Path.Combine(directory, _snapshotConfig.SnapshotFileName), Path.Combine("..", "elsewhere.tar"));
        _snapshotConfig.SnapshotDirectory = Path.Combine(_tempDir.Path, "linked");
        Directory.CreateSymbolicLink(_snapshotConfig.SnapshotDirectory, directory);
        _snapshotPath = Path.Combine(_snapshotConfig.SnapshotDirectory, _snapshotConfig.SnapshotFileName);
        string unrelated = Path.Combine(_tempDir.Path, "elsewhere.tar");
        File.WriteAllBytes(unrelated, [1, 2, 3]);
        return (Path.Combine(_tempDir.Path, "disk", "elsewhere.tar"), unrelated);
    }

    // Spelled out rather than taken from the production code: the name is an on-disk format.
    private string MarkerPath => Path.Combine(_dbPath, ".nethermind-snapshot-extracting");

    private string LockPath => _dbPath + ".snapshot.lock";

    private FileStream HoldLock() => new(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    private void AdvanceCheckpoint(SnapshotStage stage) =>
        new SnapshotCheckpoint(_snapshotConfig, LimboLogs.Instance).Advance(stage);

    private SnapshotStage ReadCheckpoint() => new SnapshotCheckpoint(_snapshotConfig, LimboLogs.Instance).Read();

    // Every entry below the directory with its bytes (none for a directory), to show that nothing was deleted or changed.
    private static Dictionary<string, byte[]> ContentOf(string directory) =>
        Directory.GetFileSystemEntries(directory, "*", SearchOption.AllDirectories).ToDictionary(
            entry => Path.GetRelativePath(directory, entry), entry => Directory.Exists(entry) ? Array.Empty<byte>() : File.ReadAllBytes(entry));

    // An extraction that writes the files of seed 42 and then fails, as one cut short does.
    private async Task FailExtraction(InitDatabaseSnapshot step)
    {
        File.WriteAllBytes(_snapshotPath, TestArchive.BuildTar(TestArchive.BuildFiles(seed: 42), endWithLink: true));
        AdvanceCheckpoint(SnapshotStage.Verified);
        await Assert.ThrowsAsync<IOException>(() => step.Execute(CancellationToken.None),
            "precondition: the extraction must fail after writing the files");
    }

    private static IDriveInfo[] DrivesWithFreeSpace(long freeSpace) => [Drive("/", freeSpace)];

    private static IFileSystem RealFilesOn(params IDriveInfo[] mounts)
    {
        IFileSystem real = new RealFileSystem();
        IFileSystem fileSystem = Substitute.For<IFileSystem>();
        fileSystem.FileInfo.Returns(real.FileInfo);
        fileSystem.DirectoryInfo.Returns(real.DirectoryInfo);
        fileSystem.DriveInfo.GetDrives().Returns(mounts);
        return fileSystem;
    }

    private static IDriveInfo Drive(string root, long freeSpace, long totalSize = long.MaxValue)
    {
        IDriveInfo drive = Substitute.For<IDriveInfo>();
        drive.AvailableFreeSpace.Returns(freeSpace);
        drive.TotalSize.Returns(totalSize);
        drive.RootDirectory.FullName.Returns(root);
        return drive;
    }

    private sealed class SnapshotServer : IDisposable
    {
        private readonly HttpListener _listener;

        public string Url { get; }

        private SnapshotServer(HttpListener listener, string url)
        {
            _listener = listener;
            Url = url;
        }

        public static SnapshotServer Start(long contentLength)
        {
            (HttpListener listener, int port) = TestHttpListener.Start();

            _ = Task.Run(async () =>
            {
                while (listener.IsListening)
                {
                    try
                    {
                        HttpListenerContext context = await listener.GetContextAsync();
                        context.Response.ContentLength64 = contentLength;
                        byte[] chunk = new byte[1024];
                        await context.Response.OutputStream.WriteAsync(chunk);
                        context.Response.OutputStream.Flush();
                    }
                    catch (Exception)
                    {
                        return;
                    }
                }
            });

            return new SnapshotServer(listener, $"http://127.0.0.1:{port}/snapshot.tar");
        }

        public void Dispose()
        {
            _listener.Stop();
            _listener.Close();
        }
    }
}
