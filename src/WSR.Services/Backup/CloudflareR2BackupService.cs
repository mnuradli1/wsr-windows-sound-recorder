using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using WSR.Core.Models;
using WSR.Core.Storage;
using WSR.Services.AI;

namespace WSR.Services.Backup;

public sealed record CloudflareR2Configuration(
    string AccountId,
    string BucketName,
    string AccessKeyId,
    string SecretAccessKey,
    bool EncryptBackups = true,
    string? EncryptionPassphrase = null,
    string KeyPrefix = "wsr/")
{
    public Uri ServiceUri => new($"https://{AccountId.Trim()}.r2.cloudflarestorage.com");
}

public sealed record BackupSyncSummary(
    int RecordingsScanned,
    int FilesUploaded,
    int FilesSkippedUnchanged,
    long BytesUploaded,
    bool PausedBecauseRecordingOrAirGapped);

public sealed record BackupRestoreSummary(
    int FilesRestored,
    int FilesSkippedAlreadyLocal,
    long BytesRestored);

public sealed record BackupOffloadSummary(
    int RecordingsOffloaded,
    long BytesFreed,
    int RecordingsSkipped);

/// <summary>
/// Opt-in 1-way Auto-Backup and On-Demand Restore engine for Cloudflare R2
/// (S3-compatible, zero egress fees). Uses incremental SHA-256 change tracking
/// stored strictly in %LocalAppData%\WSR\Backup, S3 Multipart Uploads for large
/// audio files, optional client-side AES-256-GCM encryption, and automatic
/// pausing during active capture or Local-Only / Air-Gap Mode.
/// </summary>
public sealed class CloudflareR2BackupService : IDisposable
{
    private const int MultipartThresholdBytes = 8 * 1024 * 1024;
    private const int MultipartPartSizeBytes = 8 * 1024 * 1024;
    private const string EncryptedSuffix = ".wsrenc";

    private readonly IAmazonS3 s3Client;
    private readonly bool ownsClient;
    private readonly CloudflareR2Configuration config;
    private readonly string stateFilePath;
    private readonly Func<bool> isLocalOnlyMode;
    private readonly Func<bool> isRecordingActive;
    private bool disposed;

    public CloudflareR2BackupService(
        CloudflareR2Configuration config,
        string libraryFolderPath,
        Func<bool>? isLocalOnlyMode = null,
        Func<bool>? isRecordingActive = null,
        IAmazonS3? s3Client = null,
        string? stateDirectory = null)
    {
        this.config = config ?? throw new ArgumentNullException(nameof(config));
        ArgumentException.ThrowIfNullOrWhiteSpace(config.AccountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(config.BucketName);
        if (config.EncryptBackups && string.IsNullOrWhiteSpace(config.EncryptionPassphrase))
        {
            throw new InvalidOperationException("An encryption passphrase is required when Encrypted Backup is enabled.");
        }

        this.isLocalOnlyMode = isLocalOnlyMode ?? (() => false);
        this.isRecordingActive = isRecordingActive ?? (() => false);

        var normalizedFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(libraryFolderPath));
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedFolder.ToLowerInvariant()))).ToLowerInvariant();
        var root = string.IsNullOrWhiteSpace(stateDirectory) ? DefaultBackupStateDirectory() : Path.GetFullPath(stateDirectory);
        Directory.CreateDirectory(root);
        stateFilePath = Path.Combine(root, $"r2-state-{hash[..24]}.json");

        if (s3Client is not null)
        {
            this.s3Client = s3Client;
            ownsClient = false;
        }
        else
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(config.AccessKeyId);
            ArgumentException.ThrowIfNullOrWhiteSpace(config.SecretAccessKey);
            var s3Config = new AmazonS3Config
            {
                ServiceURL = config.ServiceUri.AbsoluteUri,
                ForcePathStyle = true,
                AuthenticationRegion = "auto"
            };
            this.s3Client = new AmazonS3Client(
                new BasicAWSCredentials(config.AccessKeyId.Trim(), config.SecretAccessKey.Trim()),
                s3Config);
            ownsClient = true;
        }
    }

    public static string DefaultBackupStateDirectory()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrWhiteSpace(localAppData)
            ? Path.Combine(Path.GetTempPath(), "WSR", "Backup")
            : Path.Combine(localAppData, "WSR", "Backup");
    }

    public async Task TestConnectionAsync(CancellationToken cancellationToken = default)
    {
        EnsureCloudAllowed();
        await s3Client.ListObjectsV2Async(
            new ListObjectsV2Request
            {
                BucketName = config.BucketName.Trim(),
                Prefix = NormalizedPrefix(),
                MaxKeys = 1
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Incrementally backs up all local recordings and sidecars to Cloudflare R2.
    /// Thanks to immutable StorageKeys, renaming a recording only re-uploads the
    /// tiny metadata JSON (~1 KB) without re-uploading the audio payload.
    /// Local deletions never remove cloud objects.
    /// </summary>
    public async Task<BackupSyncSummary> SyncAllAsync(
        RecordingLibrary library,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(library);
        if (isLocalOnlyMode() || isRecordingActive())
        {
            return new BackupSyncSummary(0, 0, 0, 0, PausedBecauseRecordingOrAirGapped: true);
        }

        var state = LoadState();
        var recordings = library.LoadRecordings();
        var uploadedFiles = 0;
        var skippedFiles = 0;
        long bytesUploaded = 0;

        foreach (var recording in recordings)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (isLocalOnlyMode() || isRecordingActive())
            {
                SaveState(state);
                return new BackupSyncSummary(recordings.Count, uploadedFiles, skippedFiles, bytesUploaded, PausedBecauseRecordingOrAirGapped: true);
            }

            var recordingAudioUploadedOrVerified = false;
            var audioFileName = Path.GetFileName(recording.AudioPath);
            var expectedAudioKey = $"{NormalizedPrefix()}{recording.StorageKey}/{(config.EncryptBackups ? $"{audioFileName}{EncryptedSuffix}" : audioFileName)}";

            foreach (var localPath in OwnedLocalFiles(recording))
            {
                if (!File.Exists(localPath))
                {
                    continue;
                }

                var fileName = Path.GetFileName(localPath);
                var sha256 = await ComputeFileSha256Async(localPath, cancellationToken).ConfigureAwait(false);
                var stateKey = $"{recording.StorageKey}/{fileName}";
                if (state.UploadedHashes.TryGetValue(stateKey, out var previousHash) &&
                    string.Equals(previousHash, sha256, StringComparison.OrdinalIgnoreCase))
                {
                    skippedFiles++;
                    if (string.Equals(fileName, audioFileName, StringComparison.OrdinalIgnoreCase))
                    {
                        recordingAudioUploadedOrVerified = true;
                    }

                    continue;
                }

                var uploadedSize = await UploadFileAsync(localPath, recording.StorageKey, fileName, sha256, cancellationToken)
                    .ConfigureAwait(false);
                state.UploadedHashes[stateKey] = sha256;
                uploadedFiles++;
                bytesUploaded += uploadedSize;
                if (string.Equals(fileName, audioFileName, StringComparison.OrdinalIgnoreCase))
                {
                    recordingAudioUploadedOrVerified = true;
                }

                SaveState(state);
            }

            if (recordingAudioUploadedOrVerified &&
                (recording.Metadata.CloudSyncStatus != CloudSyncStatus.Synced ||
                 !string.Equals(recording.Metadata.CloudAudioObjectKey, expectedAudioKey, StringComparison.Ordinal)))
            {
                recording.Metadata.CloudSyncStatus = CloudSyncStatus.Synced;
                recording.Metadata.CloudAudioObjectKey = expectedAudioKey;
                recording.Metadata.CloudSyncedAt = DateTimeOffset.UtcNow;
                try
                {
                    library.UpdateMetadata(recording);
                }
                catch
                {
                }
            }
        }

        SaveState(state);
        return new BackupSyncSummary(recordings.Count, uploadedFiles, skippedFiles, bytesUploaded, PausedBecauseRecordingOrAirGapped: false);
    }

    /// <summary>
    /// Downloads and (if encrypted) decrypts recordings from Cloudflare R2 that are
    /// missing locally, writing atomically via .tmp -> File.Move.
    /// </summary>
    public async Task<BackupRestoreSummary> RestoreMissingAsync(
        string targetFolderPath,
        CancellationToken cancellationToken = default)
    {
        EnsureCloudAllowed();
        Directory.CreateDirectory(targetFolderPath);

        var restored = 0;
        var skipped = 0;
        long bytesRestored = 0;
        string? continuationToken = null;
        var prefix = NormalizedPrefix();

        do
        {
            var listResponse = await s3Client.ListObjectsV2Async(
                new ListObjectsV2Request
                {
                    BucketName = config.BucketName.Trim(),
                    Prefix = prefix,
                    ContinuationToken = continuationToken
                },
                cancellationToken).ConfigureAwait(false);

            foreach (var obj in listResponse.S3Objects ?? [])
            {
                cancellationToken.ThrowIfCancellationRequested();
                var relative = obj.Key.StartsWith(prefix, StringComparison.Ordinal)
                    ? obj.Key[prefix.Length..]
                    : obj.Key;
                var fileName = Path.GetFileName(relative);
                if (string.IsNullOrWhiteSpace(fileName))
                {
                    continue;
                }

                var isEncrypted = fileName.EndsWith(EncryptedSuffix, StringComparison.OrdinalIgnoreCase);
                var plainFileName = isEncrypted ? fileName[..^EncryptedSuffix.Length] : fileName;
                if (Path.IsPathRooted(plainFileName) ||
                    !string.Equals(Path.GetFileName(plainFileName), plainFileName, StringComparison.Ordinal))
                {
                    continue;
                }

                var localPath = Path.Combine(targetFolderPath, plainFileName);
                if (File.Exists(localPath))
                {
                    skipped++;
                    continue;
                }

                using var getResponse = await s3Client.GetObjectAsync(
                    new GetObjectRequest
                    {
                        BucketName = config.BucketName.Trim(),
                        Key = obj.Key
                    },
                    cancellationToken).ConfigureAwait(false);

                using var memory = new MemoryStream();
                await getResponse.ResponseStream.CopyToAsync(memory, cancellationToken).ConfigureAwait(false);
                var rawBytes = memory.ToArray();
                var finalBytes = isEncrypted
                    ? BackupEncryption.Decrypt(rawBytes, config.EncryptionPassphrase ?? "")
                    : rawBytes;

                var tempPath = Path.Combine(targetFolderPath, $".restore-{Guid.NewGuid():N}.tmp");
                try
                {
                    await File.WriteAllBytesAsync(tempPath, finalBytes, cancellationToken).ConfigureAwait(false);
                    File.Move(tempPath, localPath, overwrite: false);
                    restored++;
                    bytesRestored += finalBytes.Length;
                }
                finally
                {
                    if (File.Exists(tempPath))
                    {
                        try { File.Delete(tempPath); } catch { }
                    }
                }
            }

            continuationToken = listResponse.IsTruncated == true ? listResponse.NextContinuationToken : null;
        }
        while (!string.IsNullOrEmpty(continuationToken));

        return new BackupRestoreSummary(restored, skipped, bytesRestored);
    }

    /// <summary>
    /// Smart Local Space Offload: verifies the recording's audio object exists in
    /// Cloudflare R2 first (fail-closed), then deletes only the large local audio
    /// file while preserving metadata, transcript, segments, and summary locally so
    /// FTS5 search and notes remain 100% instant.
    /// </summary>
    public async Task<long> OffloadLocalAudioAsync(
        RecordingLibrary library,
        RecordingItem recording,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(library);
        ArgumentNullException.ThrowIfNull(recording);
        EnsureCloudAllowed();

        if (!File.Exists(recording.AudioPath))
        {
            return 0;
        }

        var audioFileName = Path.GetFileName(recording.AudioPath);
        var objectKey = !string.IsNullOrWhiteSpace(recording.Metadata.CloudAudioObjectKey)
            ? recording.Metadata.CloudAudioObjectKey!
            : $"{NormalizedPrefix()}{recording.StorageKey}/{(config.EncryptBackups ? $"{audioFileName}{EncryptedSuffix}" : audioFileName)}";

        // Fail-closed: verify object exists and is non-empty in R2 before freeing local audio.
        var head = await s3Client.GetObjectMetadataAsync(
            new GetObjectMetadataRequest
            {
                BucketName = config.BucketName.Trim(),
                Key = objectKey
            },
            cancellationToken).ConfigureAwait(false);
        if (head.ContentLength <= 0)
        {
            throw new InvalidOperationException("Cloudflare R2 verification failed: remote audio object is empty.");
        }

        var freedBytes = new FileInfo(recording.AudioPath).Length;
        recording.Metadata.CloudAudioObjectKey = objectKey;
        recording.Metadata.IsAudioOffloaded = true;
        recording.Metadata.CloudSyncStatus = CloudSyncStatus.OffloadedToCloud;
        library.UpdateMetadata(recording);

        File.Delete(recording.AudioPath);
        return freedBytes;
    }

    /// <summary>
    /// On-demand 1-click download &amp; decrypt of an offloaded recording's audio
    /// from Cloudflare R2 (zero egress fees) back to local disk.
    /// </summary>
    public async Task<long> DownloadOffloadedAudioAsync(
        RecordingLibrary library,
        RecordingItem recording,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(library);
        ArgumentNullException.ThrowIfNull(recording);
        EnsureCloudAllowed();

        if (File.Exists(recording.AudioPath))
        {
            if (recording.Metadata.IsAudioOffloaded)
            {
                recording.Metadata.IsAudioOffloaded = false;
                recording.Metadata.CloudSyncStatus = CloudSyncStatus.Synced;
                library.UpdateMetadata(recording);
            }

            return new FileInfo(recording.AudioPath).Length;
        }

        var audioFileName = Path.GetFileName(recording.AudioPath);
        var objectKey = !string.IsNullOrWhiteSpace(recording.Metadata.CloudAudioObjectKey)
            ? recording.Metadata.CloudAudioObjectKey!
            : $"{NormalizedPrefix()}{recording.StorageKey}/{(config.EncryptBackups ? $"{audioFileName}{EncryptedSuffix}" : audioFileName)}";

        using var getResponse = await s3Client.GetObjectAsync(
            new GetObjectRequest
            {
                BucketName = config.BucketName.Trim(),
                Key = objectKey
            },
            cancellationToken).ConfigureAwait(false);

        using var memory = new MemoryStream();
        await getResponse.ResponseStream.CopyToAsync(memory, cancellationToken).ConfigureAwait(false);
        var rawBytes = memory.ToArray();
        var isEncrypted = objectKey.EndsWith(EncryptedSuffix, StringComparison.OrdinalIgnoreCase);
        var finalBytes = isEncrypted
            ? BackupEncryption.Decrypt(rawBytes, config.EncryptionPassphrase ?? "")
            : rawBytes;

        var tempPath = Path.Combine(recording.FolderPath, $".ondemand-{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllBytesAsync(tempPath, finalBytes, cancellationToken).ConfigureAwait(false);
            File.Move(tempPath, recording.AudioPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
        }

        recording.Metadata.IsAudioOffloaded = false;
        recording.Metadata.CloudSyncStatus = CloudSyncStatus.Synced;
        library.UpdateMetadata(recording);
        return finalBytes.Length;
    }

    public async Task<BackupOffloadSummary> OffloadOlderVerifiedRecordingsAsync(
        RecordingLibrary library,
        int olderThanDays,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(library);
        EnsureCloudAllowed();
        var cutoff = DateTimeOffset.UtcNow.AddDays(-Math.Max(1, olderThanDays));
        var recordings = library.LoadRecordings();
        var offloaded = 0;
        var skipped = 0;
        long bytesFreed = 0;

        foreach (var recording in recordings)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!recording.HasLocalAudio ||
                recording.StartedAt > cutoff ||
                recording.Metadata.CloudSyncStatus != CloudSyncStatus.Synced)
            {
                skipped++;
                continue;
            }

            try
            {
                bytesFreed += await OffloadLocalAudioAsync(library, recording, cancellationToken).ConfigureAwait(false);
                offloaded++;
            }
            catch
            {
                skipped++;
            }
        }

        return new BackupOffloadSummary(offloaded, bytesFreed, skipped);
    }

    private async Task<long> UploadFileAsync(
        string localPath,
        string storageKey,
        string fileName,
        string sha256Hex,
        CancellationToken cancellationToken)
    {
        var remoteFileName = config.EncryptBackups ? $"{fileName}{EncryptedSuffix}" : fileName;
        var objectKey = $"{NormalizedPrefix()}{storageKey}/{remoteFileName}";

        byte[] payload;
        if (config.EncryptBackups)
        {
            var plain = await File.ReadAllBytesAsync(localPath, cancellationToken).ConfigureAwait(false);
            payload = BackupEncryption.Encrypt(plain, config.EncryptionPassphrase!);
        }
        else
        {
            payload = await File.ReadAllBytesAsync(localPath, cancellationToken).ConfigureAwait(false);
        }

        if (payload.Length <= MultipartThresholdBytes)
        {
            using var stream = new MemoryStream(payload, writable: false);
            var request = new PutObjectRequest
            {
                BucketName = config.BucketName.Trim(),
                Key = objectKey,
                InputStream = stream,
                DisablePayloadSigning = true,
                AutoCloseStream = false
            };
            request.Metadata["wsr-sha256"] = sha256Hex;
            request.Metadata["wsr-encrypted"] = config.EncryptBackups ? "aes-256-gcm" : "none";
            await s3Client.PutObjectAsync(request, cancellationToken).ConfigureAwait(false);
            return payload.Length;
        }

        // Resumable S3 Multipart Upload for large audio recordings (> 8 MB)
        var initiate = await s3Client.InitiateMultipartUploadAsync(
            new InitiateMultipartUploadRequest
            {
                BucketName = config.BucketName.Trim(),
                Key = objectKey
            },
            cancellationToken).ConfigureAwait(false);

        var etags = new List<PartETag>();
        try
        {
            var partNumber = 1;
            for (var offset = 0; offset < payload.Length; offset += MultipartPartSizeBytes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var length = Math.Min(MultipartPartSizeBytes, payload.Length - offset);
                using var partStream = new MemoryStream(payload, offset, length, writable: false);
                var uploadPart = await s3Client.UploadPartAsync(
                    new UploadPartRequest
                    {
                        BucketName = config.BucketName.Trim(),
                        Key = objectKey,
                        UploadId = initiate.UploadId,
                        PartNumber = partNumber,
                        InputStream = partStream,
                        PartSize = length,
                        DisablePayloadSigning = true
                    },
                    cancellationToken).ConfigureAwait(false);
                etags.Add(new PartETag(partNumber, uploadPart.ETag));
                partNumber++;
            }

            await s3Client.CompleteMultipartUploadAsync(
                new CompleteMultipartUploadRequest
                {
                    BucketName = config.BucketName.Trim(),
                    Key = objectKey,
                    UploadId = initiate.UploadId,
                    PartETags = etags
                },
                cancellationToken).ConfigureAwait(false);
            return payload.Length;
        }
        catch
        {
            try
            {
                await s3Client.AbortMultipartUploadAsync(
                    new AbortMultipartUploadRequest
                    {
                        BucketName = config.BucketName.Trim(),
                        Key = objectKey,
                        UploadId = initiate.UploadId
                    },
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
            }

            throw;
        }
    }

    private void EnsureCloudAllowed()
    {
        if (isLocalOnlyMode())
        {
            throw new LocalOnlyPrivacyException(config.ServiceUri);
        }
    }

    private string NormalizedPrefix()
    {
        var prefix = (config.KeyPrefix ?? "wsr/").Trim().TrimStart('/');
        return string.IsNullOrEmpty(prefix) ? "" : prefix.EndsWith('/') ? prefix : $"{prefix}/";
    }

    private static IEnumerable<string> OwnedLocalFiles(RecordingItem recording)
    {
        yield return recording.AudioPath;
        yield return recording.MetadataPath;
        yield return recording.TranscriptPath;
        yield return recording.TranscriptSegmentsPath;
        yield return recording.SummaryPath;
    }

    private static async Task<string> ComputeFileSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private BackupSyncState LoadState()
    {
        try
        {
            if (File.Exists(stateFilePath))
            {
                var json = File.ReadAllText(stateFilePath);
                return JsonSerializer.Deserialize<BackupSyncState>(json, JsonDefaults.Options) ?? new BackupSyncState();
            }
        }
        catch
        {
        }

        return new BackupSyncState();
    }

    private void SaveState(BackupSyncState state)
    {
        var temp = $"{stateFilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(state, JsonDefaults.Options), new UTF8Encoding(false));
            File.Move(temp, stateFilePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                try { File.Delete(temp); } catch { }
            }
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        if (ownsClient)
        {
            s3Client.Dispose();
        }
    }

    private sealed class BackupSyncState
    {
        public Dictionary<string, string> UploadedHashes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }
}
