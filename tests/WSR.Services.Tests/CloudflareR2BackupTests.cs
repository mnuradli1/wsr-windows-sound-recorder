using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Amazon.S3;
using Amazon.S3.Model;
using NAudio.Wave;
using WSR.Core.Models;
using WSR.Core.Storage;
using WSR.Services.AI;
using WSR.Services.Audio;
using WSR.Services.Backup;

namespace WSR.Services.Tests;

public sealed class CloudflareR2BackupTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), $"wsr-r2-tests-{Guid.NewGuid():N}");

    [Fact]
    public void BackupEncryption_RoundTripsAndRejectsWrongPassphraseOrTampering()
    {
        var plaintext = Encoding.UTF8.GetBytes("Confidential board meeting notes and audio bytes.");
        var encrypted = BackupEncryption.Encrypt(plaintext, "strong-passphrase-123");

        Assert.NotEqual(plaintext, encrypted);
        Assert.Equal(plaintext, BackupEncryption.Decrypt(encrypted, "strong-passphrase-123"));

        Assert.ThrowsAny<CryptographicException>(() => BackupEncryption.Decrypt(encrypted, "wrong-passphrase"));

        encrypted[^1] ^= 0xFF; // Tamper last byte
        Assert.ThrowsAny<CryptographicException>(() => BackupEncryption.Decrypt(encrypted, "strong-passphrase-123"));
    }

    [Fact]
    public async Task PostStopArchivalService_ArchivesMonoAndDualChannelRecordingsAtomically()
    {
        Directory.CreateDirectory(root);
        var library = new RecordingLibrary(root);
        var tempWav = Path.Combine(root, ".src-dual.wav");
        var format = new WaveFormat(48_000, 16, 2);
        using (var writer = new WaveFileWriter(tempWav, format))
        {
            var buf = new byte[format.AverageBytesPerSecond]; // 1 second stereo
            writer.Write(buf, 0, buf.Length);
        }

        var item = library.FinishRecording(tempWav, "Dual Archive Test", AudioSource.MicAndSystem, DateTimeOffset.UtcNow.AddSeconds(-1), DateTimeOffset.UtcNow, 1, 1);
        item.Metadata.ChannelLayout = RecordingChannelLayout.DualMeRemote;
        item = library.UpdateMetadata(item);

        var archival = await new PostStopArchivalService().ArchiveRecordingAsync(library, item);

        Assert.Equal(ArchivalStatus.Archived, archival.Status);
        Assert.EndsWith(".m4a", archival.Recording.AudioPath, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(archival.Recording.AudioPath));
        Assert.True(archival.ArchivedBytes < archival.OriginalBytes);
        Assert.False(File.Exists(Path.Combine(root, $"{item.StorageKey}.wav")));
    }

    [Fact]
    public async Task CloudflareR2BackupService_BacksUpSkipsAudioOnRenameRespectsAirGapAndRestoresAfterWipe()
    {
        var libraryDir = Path.Combine(root, "library");
        var restoreDir = Path.Combine(root, "restored");
        var stateDir = Path.Combine(root, "backup-state");
        Directory.CreateDirectory(libraryDir);

        var library = new RecordingLibrary(libraryDir);
        var tempWav = Path.Combine(libraryDir, ".tmp-rec.wav");
        using (var writer = new WaveFileWriter(tempWav, new WaveFormat(8000, 16, 1)))
        {
            writer.Write(new byte[3200], 0, 3200);
        }

        var rec = library.FinishRecording(tempWav, "Client Call", AudioSource.Microphone, DateTimeOffset.UtcNow.AddSeconds(-2), DateTimeOffset.UtcNow, 2, 1);
        library.WriteTranscript("Discussed Cloudflare R2 backup.", rec);

        var fakeS3 = new InMemoryS3Client();
        var isLocalOnly = false;
        var isRecording = false;
        var config = new CloudflareR2Configuration(
            AccountId: "test-account",
            BucketName: "wsr-backups",
            AccessKeyId: "ak",
            SecretAccessKey: "sk",
            EncryptBackups: true,
            EncryptionPassphrase: "recovery-secret-pass");

        using var service = new CloudflareR2BackupService(
            config,
            libraryDir,
            isLocalOnlyMode: () => isLocalOnly,
            isRecordingActive: () => isRecording,
            s3Client: fakeS3,
            stateDirectory: stateDir);

        // 1. Pauses automatically while recording or in Air-Gap mode
        isRecording = true;
        var pausedRecording = await service.SyncAllAsync(library);
        Assert.True(pausedRecording.PausedBecauseRecordingOrAirGapped);
        Assert.Equal(0, fakeS3.PutCount);
        isRecording = false;

        isLocalOnly = true;
        await Assert.ThrowsAsync<LocalOnlyPrivacyException>(() => service.TestConnectionAsync());
        var pausedAirGap = await service.SyncAllAsync(library);
        Assert.True(pausedAirGap.PausedBecauseRecordingOrAirGapped);
        isLocalOnly = false;

        // 2. Initial full encrypted backup (audio + metadata + transcript = 3 files)
        var firstSync = await service.SyncAllAsync(library);
        Assert.False(firstSync.PausedBecauseRecordingOrAirGapped);
        Assert.Equal(3, firstSync.FilesUploaded);
        Assert.All(fakeS3.Objects.Keys, key => Assert.EndsWith(".wsrenc", key));

        // 3. Rename recording -> ONLY tiny metadata JSON re-uploads (audio skipped!)
        library.Rename(rec, "Client Call — Renamed");
        var secondSync = await service.SyncAllAsync(library);
        Assert.Equal(1, secondSync.FilesUploaded);
        Assert.Equal(2, secondSync.FilesSkippedUnchanged);

        // 4. Restore onto a fresh machine (empty folder) decrypts all 3 files intact
        var restored = await service.RestoreMissingAsync(restoreDir);
        Assert.Equal(3, restored.FilesRestored);

        var restoredLibrary = new RecordingLibrary(restoreDir);
        var loaded = Assert.Single(restoredLibrary.LoadRecordings());
        Assert.Equal("Client Call — Renamed", loaded.DisplayName);
        Assert.Equal("Discussed Cloudflare R2 backup.", File.ReadAllText(loaded.TranscriptPath));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
        catch
        {
        }
    }

    private sealed class InMemoryS3Client : AmazonS3Client
    {
        public ConcurrentDictionary<string, byte[]> Objects { get; } = new();
        public int PutCount { get; private set; }

        public InMemoryS3Client()
            : base(new Amazon.Runtime.AnonymousAWSCredentials(), new AmazonS3Config { ServiceURL = "https://localhost" })
        {
        }

        public override async Task<PutObjectResponse> PutObjectAsync(PutObjectRequest request, CancellationToken cancellationToken = default)
        {
            using var ms = new MemoryStream();
            await request.InputStream.CopyToAsync(ms, cancellationToken);
            Objects[request.Key] = ms.ToArray();
            PutCount++;
            return new PutObjectResponse { HttpStatusCode = HttpStatusCode.OK, ETag = "\"etag\"" };
        }

        public override Task<ListObjectsV2Response> ListObjectsV2Async(ListObjectsV2Request request, CancellationToken cancellationToken = default)
        {
            var matched = Objects
                .Where(kv => string.IsNullOrEmpty(request.Prefix) || kv.Key.StartsWith(request.Prefix, StringComparison.Ordinal))
                .Select(kv => new S3Object { Key = kv.Key, Size = kv.Value.Length })
                .ToList();
            return Task.FromResult(new ListObjectsV2Response
            {
                HttpStatusCode = HttpStatusCode.OK,
                S3Objects = matched,
                IsTruncated = false
            });
        }

        public override Task<GetObjectResponse> GetObjectAsync(GetObjectRequest request, CancellationToken cancellationToken = default)
        {
            var data = Objects[request.Key];
            return Task.FromResult(new GetObjectResponse
            {
                HttpStatusCode = HttpStatusCode.OK,
                Key = request.Key,
                ResponseStream = new MemoryStream(data, writable: false)
            });
        }
    }
}
