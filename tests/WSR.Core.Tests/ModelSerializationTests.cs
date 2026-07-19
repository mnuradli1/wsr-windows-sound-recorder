using System.Text.Json;
using WSR.Core.Models;
using WSR.Core.Storage;

namespace WSR.Core.Tests;

public sealed class ModelSerializationTests
{
    [Theory]
    [InlineData(AudioSource.Microphone, "microphone")]
    [InlineData(AudioSource.System, "system")]
    [InlineData(AudioSource.MicAndSystem, "micAndSystem")]
    public void AudioSource_RoundTripsUsingStableWireValue(AudioSource source, string wireValue)
    {
        var json = JsonSerializer.Serialize(source, JsonDefaults.Options);

        Assert.Equal($"\"{wireValue}\"", json);
        Assert.Equal(source, JsonSerializer.Deserialize<AudioSource>(json, JsonDefaults.Options));
    }

    [Fact]
    public void LegacyImportedWireValue_IsMigratedToNeutralMicrophoneSource()
    {
        var source = JsonSerializer.Deserialize<AudioSource>("\"imported\"", JsonDefaults.Options);

        Assert.Equal(AudioSource.Microphone, source);
    }

    [Theory]
    [InlineData(TranscriptionJobStatus.Queued, "queued")]
    [InlineData(TranscriptionJobStatus.Running, "running")]
    [InlineData(TranscriptionJobStatus.Completed, "completed")]
    [InlineData(TranscriptionJobStatus.Failed, "failed")]
    [InlineData(TranscriptionJobStatus.Cancelled, "cancelled")]
    public void TranscriptionStatus_RoundTripsUsingStableWireValue(
        TranscriptionJobStatus status,
        string wireValue)
    {
        var json = JsonSerializer.Serialize(status, JsonDefaults.Options);

        Assert.Equal($"\"{wireValue}\"", json);
        Assert.Equal(status, JsonSerializer.Deserialize<TranscriptionJobStatus>(json, JsonDefaults.Options));
    }

    [Fact]
    public void UnknownWireValue_IsRejected()
    {
        Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize<AudioSource>("\"not-a-source\"", JsonDefaults.Options));
    }

    [Theory]
    [InlineData(AppLanguagePreference.System, "system")]
    [InlineData(AppLanguagePreference.English, "english")]
    [InlineData(AppLanguagePreference.Indonesian, "indonesian")]
    public void LanguagePreference_RoundTripsUsingStableWireValue(
        AppLanguagePreference preference,
        string wireValue)
    {
        var json = JsonSerializer.Serialize(preference, JsonDefaults.Options);

        Assert.Equal($"\"{wireValue}\"", json);
        Assert.Equal(
            preference,
            JsonSerializer.Deserialize<AppLanguagePreference>(json, JsonDefaults.Options));
    }

    [Fact]
    public void NewFeatureSettings_DefaultToEnabledAndRoundTrip()
    {
        var settings = new AppSettings();

        Assert.True(settings.CompressAudioBeforeUpload);
        Assert.True(settings.AutoNameRecordings);
        Assert.True(settings.EnableGlobalHotkey);
        Assert.True(settings.MinimizeToTray);

        settings.LanguagePreference = AppLanguagePreference.Indonesian;
        var json = JsonSerializer.Serialize(settings, JsonDefaults.Options);
        var roundTrip = JsonSerializer.Deserialize<AppSettings>(json, JsonDefaults.Options)!;

        Assert.True(roundTrip.CompressAudioBeforeUpload);
        Assert.True(roundTrip.AutoNameRecordings);
        Assert.True(roundTrip.EnableGlobalHotkey);
        Assert.True(roundTrip.MinimizeToTray);
        Assert.Equal(AppLanguagePreference.Indonesian, roundTrip.LanguagePreference);
    }
}
