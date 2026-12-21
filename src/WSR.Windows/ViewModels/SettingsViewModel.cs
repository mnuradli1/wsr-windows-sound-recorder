using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows.Data;
using WSR.Core.Models;
using WSR.Core.Storage;
using WSR.Services.AI;
using WSR.Services.Audio;
using WSR.Windows.Services;

namespace WSR.Windows.ViewModels;

public sealed class RecordingsFolderChangeRequestedEventArgs(string currentFolderPath) : EventArgs
{
    public string CurrentFolderPath { get; } = currentFolderPath;
}

/// <summary>
/// Presentation and persistence boundary for application settings. Library and
/// queue replacement deliberately remain with the application coordinator;
/// callers commit a new folder only after that replacement succeeds.
/// </summary>
public partial class SettingsViewModel : ObservableObject
{
    private readonly IAppSettingsStore settingsStore;
    private readonly IApiCredentialStore credentialStore;
    private readonly IApiKeyEnvironment apiKeyEnvironment;
    private readonly ISettingsAppearanceService appearanceService;
    private readonly IAudioDeviceCatalog deviceCatalog;
    private readonly IWindowsStartupService startupService;
    private readonly AppSettings settings;
    private readonly SemaphoreSlim audioDeviceInitializationGate = new(1, 1);
    private readonly Dictionary<string, string> sessionSecrets = new(StringComparer.OrdinalIgnoreCase);
    private bool synchronizingAudioDevices;
    private bool synchronizingRememberApiKeys;

    [ObservableProperty]
    private AppThemePreference selectedTheme;

    [ObservableProperty]
    private AppLanguagePreference selectedLanguage;

    [ObservableProperty]
    private AIProvider selectedProvider;

    [ObservableProperty]
    private AudioSource selectedSource;

    [ObservableProperty]
    private AudioCaptureDevice? selectedMicrophoneDevice;

    [ObservableProperty]
    private AudioCaptureDevice? selectedSystemDevice;

    [ObservableProperty]
    private IReadOnlyList<AudioCaptureDevice> microphoneDevices = [];

    [ObservableProperty]
    private IReadOnlyList<AudioCaptureDevice> systemDevices = [];

    [ObservableProperty]
    private AudioDeviceReadiness microphoneReadiness = AudioDeviceReadiness.Ready;

    [ObservableProperty]
    private bool isAudioDevicesInitialized;

    [ObservableProperty]
    private bool isAudioDevicesInitializing;

    [ObservableProperty]
    private bool enableSilenceDetection;

    [ObservableProperty]
    private bool rememberApiKeys;

    [ObservableProperty]
    private bool compressAudioBeforeUpload;

    [ObservableProperty]
    private bool autoNameRecordings;

    [ObservableProperty]
    private bool enableGlobalHotkey;

    [ObservableProperty]
    private bool minimizeToTray;

    [ObservableProperty]
    private bool localOnlyMode;

    [ObservableProperty]
    private bool enableDualChannelRecording;

    [ObservableProperty]
    private string localWhisperModel = "base";

    [ObservableProperty]
    private TextAIProvider selectedTextProvider = TextAIProvider.OpenAI;

    [ObservableProperty]
    private string customLlmEndpoint = "http://localhost:11434/v1";

    [ObservableProperty]
    private string customLlmModel = "llama3.2";

    [ObservableProperty]
    private SummaryTemplateKind selectedSummaryTemplate = SummaryTemplateKind.General;

    [ObservableProperty]
    private string customSummaryPrompt = "";

    [ObservableProperty]
    private bool enablePostStopM4aArchival;

    [ObservableProperty]
    private bool cloudflareR2BackupEnabled;

    [ObservableProperty]
    private bool cloudflareR2EncryptBackups = true;

    [ObservableProperty]
    private string cloudflareR2AccountId = "";

    [ObservableProperty]
    private string cloudflareR2BucketName = "";

    [ObservableProperty]
    private string obsidianVaultPath = "";

    [ObservableProperty]
    private bool enableFloatingRecordingPill = true;

    [ObservableProperty]
    private bool enableMeetingAutoDetect = true;

    [ObservableProperty]
    private int silenceAutoPauseMinutes = 12;

    [ObservableProperty]
    private bool enableSmartSpeedSkipSilence;

    [ObservableProperty]
    private bool enablePlaybackLoudnessNormalization = true;

    [ObservableProperty]
    private bool enableLiveCaptions;

    [ObservableProperty]
    private int autoOffloadDays = 30;

    [ObservableProperty]
    private bool autoStartWithWindows;

    [ObservableProperty]
    private bool startMinimizedToTray;

    [ObservableProperty]
    private bool enablePlaybackVoiceClarity;

    [ObservableProperty]
    private bool enablePreTranscribeVoiceClarity;

    [ObservableProperty]
    private string calendarIcsSource = "";

    [ObservableProperty]
    private bool enableAutoCheckUpdates = true;

    [ObservableProperty]
    private ObservableCollection<CustomSummaryTemplateItem> customSummaryTemplates = [];

    [ObservableProperty]
    private CustomSummaryTemplateItem? selectedCustomSummaryTemplate;

    [ObservableProperty]
    private string customTemplateNameDraft = "";

    [ObservableProperty]
    private string customTemplatePromptDraft = "";

    [ObservableProperty]
    private string customVocabulary = "";

    [ObservableProperty]
    private string targetCaptureProcessName = "";

    [ObservableProperty]
    private IReadOnlyList<RunningAudioAppInfo> runningAudioApps = [RunningAudioAppInfo.AllSystemAudio];

    [ObservableProperty]
    private RunningAudioAppInfo? selectedCaptureApp = RunningAudioAppInfo.AllSystemAudio;

    [ObservableProperty]
    private string summaryWebhookUrl = "";

    [ObservableProperty]
    private bool autoSendSummaryWebhook;

    [ObservableProperty]
    private string apiKeyDraft = "";

    [ObservableProperty]
    private string recordingsFolderPath = "";

    [ObservableProperty]
    private string statusMessage = LocalizationService.Current.Get("SettingsReady");

    [ObservableProperty]
    private string errorMessage = "";

    public SettingsViewModel()
        : this(
            new AppSettingsStore(),
            new WindowsCredentialStore(),
            new ProcessApiKeyEnvironment(),
            new WindowsSettingsAppearanceService(),
            new WindowsAudioDeviceCatalog())
    {
    }

    public SettingsViewModel(
        IAppSettingsStore settingsStore,
        IApiCredentialStore credentialStore,
        IApiKeyEnvironment apiKeyEnvironment,
        ISettingsAppearanceService appearanceService,
        IAudioDeviceCatalog deviceCatalog,
        Func<string>? defaultRecordingsFolderPath = null,
        bool deferAudioDeviceLoad = false,
        IWindowsStartupService? startupService = null)
    {
        this.settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        this.credentialStore = credentialStore ?? throw new ArgumentNullException(nameof(credentialStore));
        this.apiKeyEnvironment = apiKeyEnvironment ?? throw new ArgumentNullException(nameof(apiKeyEnvironment));
        this.appearanceService = appearanceService ?? throw new ArgumentNullException(nameof(appearanceService));
        this.deviceCatalog = deviceCatalog ?? throw new ArgumentNullException(nameof(deviceCatalog));
        this.startupService = startupService ?? new WindowsStartupService();

        settings = settingsStore.Load() ?? new AppSettings();
        var repairedSettings = false;

        selectedTheme = settings.ThemePreference;
        selectedLanguage = settings.LanguagePreference;
        selectedProvider = settings.Provider;
        selectedSource = Enum.IsDefined(settings.SelectedSource)
            ? settings.SelectedSource
            : AudioSource.Microphone;
        repairedSettings |= selectedSource != settings.SelectedSource;
        settings.SelectedSource = selectedSource;

        enableSilenceDetection = settings.EnableSilenceDetection;
        rememberApiKeys = settings.RememberApiKeys;
        compressAudioBeforeUpload = settings.CompressAudioBeforeUpload;
        autoNameRecordings = settings.AutoNameRecordings;
        enableGlobalHotkey = settings.EnableGlobalHotkey;
        minimizeToTray = settings.MinimizeToTray;
        localOnlyMode = settings.LocalOnlyMode;
        enableDualChannelRecording = settings.EnableDualChannelRecording;
        localWhisperModel = string.IsNullOrWhiteSpace(settings.LocalWhisperModel) ? "base" : settings.LocalWhisperModel;
        selectedTextProvider = settings.TextProvider;
        customLlmEndpoint = string.IsNullOrWhiteSpace(settings.CustomLlmEndpoint) ? "http://localhost:11434/v1" : settings.CustomLlmEndpoint;
        customLlmModel = string.IsNullOrWhiteSpace(settings.CustomLlmModel) ? "llama3.2" : settings.CustomLlmModel;
        selectedSummaryTemplate = settings.SummaryTemplate;
        customSummaryPrompt = settings.CustomSummaryPrompt ?? "";
        enablePostStopM4aArchival = settings.EnablePostStopM4aArchival;
        cloudflareR2BackupEnabled = settings.CloudflareR2BackupEnabled;
        cloudflareR2EncryptBackups = settings.CloudflareR2EncryptBackups;
        cloudflareR2AccountId = settings.CloudflareR2AccountId ?? "";
        cloudflareR2BucketName = settings.CloudflareR2BucketName ?? "";
        obsidianVaultPath = settings.ObsidianVaultPath ?? "";
        enableFloatingRecordingPill = settings.EnableFloatingRecordingPill;
        enableMeetingAutoDetect = settings.EnableMeetingAutoDetect;
        silenceAutoPauseMinutes = Math.Clamp(settings.SilenceAutoPauseMinutes, 0, 120);
        enableSmartSpeedSkipSilence = settings.EnableSmartSpeedSkipSilence;
        enablePlaybackLoudnessNormalization = settings.EnablePlaybackLoudnessNormalization;
        enableLiveCaptions = settings.EnableLiveCaptions;
        autoOffloadDays = Math.Clamp(settings.AutoOffloadDays, 1, 365);
        autoStartWithWindows = settings.AutoStartWithWindows;
        startMinimizedToTray = settings.StartMinimizedToTray;
        enablePlaybackVoiceClarity = settings.EnablePlaybackVoiceClarity;
        enablePreTranscribeVoiceClarity = settings.EnablePreTranscribeVoiceClarity;
        calendarIcsSource = settings.CalendarIcsSource ?? "";
        enableAutoCheckUpdates = settings.EnableAutoCheckUpdates;
        var templates = settings.CustomSummaryTemplates is { Count: > 0 }
            ? settings.CustomSummaryTemplates
            : DefaultCustomTemplates();
        customSummaryTemplates = new ObservableCollection<CustomSummaryTemplateItem>(templates);
        selectedCustomSummaryTemplate = customSummaryTemplates.FirstOrDefault(
            t => string.Equals(t.Id, settings.SelectedCustomSummaryTemplateId, StringComparison.Ordinal))
            ?? customSummaryTemplates.FirstOrDefault();
        if (selectedCustomSummaryTemplate is not null)
        {
            customTemplateNameDraft = selectedCustomSummaryTemplate.Name;
            customTemplatePromptDraft = selectedCustomSummaryTemplate.Prompt;
        }

        customVocabulary = settings.CustomVocabulary ?? "";
        targetCaptureProcessName = settings.TargetCaptureProcessName ?? "";
        summaryWebhookUrl = settings.SummaryWebhookUrl ?? "";
        autoSendSummaryWebhook = settings.AutoSendSummaryWebhook;
        RefreshRunningAudioAppsInternal();

        recordingsFolderPath = settings.RecordingsFolderPath?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(recordingsFolderPath))
        {
            recordingsFolderPath = Path.GetFullPath(
                (defaultRecordingsFolderPath ?? DefaultRecordingsFolderPath)());
            settings.RecordingsFolderPath = recordingsFolderPath;
            repairedSettings = true;
        }

        TryApplyAppearance();
        LoadRememberedCredentials();
        if (deferAudioDeviceLoad)
        {
            ApplySafeDefaultDevices(isLoading: true);
        }
        else
        {
            repairedSettings |= LoadAudioDevicesCore();
            IsAudioDevicesInitialized = true;
        }

        if (repairedSettings)
        {
            PersistSettings(L("SettingsRepaired"));
        }
        else if (!HasError)
        {
            StatusMessage = L("SettingsReady");
        }

        RefreshApiKeyStatus();
    }

    public event EventHandler<RecordingsFolderChangeRequestedEventArgs>? RecordingsFolderChangeRequested;

    public string ProductVersion
    {
        get
        {
            var informational = typeof(SettingsViewModel).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
                .InformationalVersion;
            var version = string.IsNullOrWhiteSpace(informational)
                ? typeof(SettingsViewModel).Assembly.GetName().Version?.ToString(3) ?? L("Unknown")
                : informational.Split('+', 2)[0];
            return F("VersionFormat", version);
        }
    }

    public IReadOnlyList<AppThemePreference> ThemeOptions { get; } = Enum.GetValues<AppThemePreference>();
    public IReadOnlyList<AppLanguagePreference> LanguageOptions { get; } = Enum.GetValues<AppLanguagePreference>();
    public IReadOnlyList<AIProvider> Providers { get; } = Enum.GetValues<AIProvider>();
    public IReadOnlyList<TextAIProvider> TextProviders { get; } = Enum.GetValues<TextAIProvider>();
    public IReadOnlyList<SummaryTemplateKind> SummaryTemplates { get; } = Enum.GetValues<SummaryTemplateKind>();
    public IReadOnlyList<AudioSource> Sources { get; } = Enum.GetValues<AudioSource>();

    public string? ReadNamedSecret(string secretName)
    {
        if (sessionSecrets.TryGetValue(secretName, out var inMemory) && !string.IsNullOrWhiteSpace(inMemory))
        {
            return inMemory;
        }

        try
        {
            var persisted = credentialStore.ReadSecret(secretName);
            if (!string.IsNullOrWhiteSpace(persisted))
            {
                sessionSecrets[secretName] = persisted;
                return persisted;
            }
        }
        catch
        {
        }

        return null;
    }

    public void WriteNamedSecret(string secretName, string secretValue)
    {
        var trimmed = secretValue?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            DeleteNamedSecret(secretName);
            return;
        }

        sessionSecrets[secretName] = trimmed;
        credentialStore.WriteSecret(secretName, trimmed);
    }

    public void DeleteNamedSecret(string secretName)
    {
        sessionSecrets.Remove(secretName);
        try
        {
            credentialStore.DeleteSecret(secretName);
        }
        catch
        {
        }
    }

    public double WindowWidth => settings.WindowWidth;
    public double WindowHeight => settings.WindowHeight;
    public double PlaybackSpeed => settings.PlaybackSpeed;
    public double SilenceThreshold => settings.SilenceThreshold;
    public RecordingSortOption RecordingSort => settings.RecordingSort;

    public bool HasApiKeyForSelectedProvider => HasApiKey(SelectedProvider);

    public bool HasApiKey(AIProvider provider) =>
        provider == AIProvider.LocalWhisper ||
        !string.IsNullOrWhiteSpace(apiKeyEnvironment.ReadApiKey(provider));

    public string ApiKeyStatus => SelectedProvider == AIProvider.LocalWhisper
        ? "Offline (no API key needed)"
        : HasApiKeyForSelectedProvider
            ? F("ProviderKeyReady", SelectedProvider.ToDisplayName())
            : F("ProviderKeyMissing", SelectedProvider.ToDisplayName());

    public string AiSettingsTitle => F("ProviderKeyTitle", SelectedProvider.ToDisplayName());

    public string AiSettingsHelpText => SelectedProvider == AIProvider.LocalWhisper
        ? "Local Whisper runs offline inside the isolated WSR.Worker process. Download a model in Cloud & AI > AI & Privacy."
        : HasApiKeyForSelectedProvider
            ? F("ProviderKeyActiveThisSession", SelectedProvider.ToDisplayName())
            : F("AddProviderKeySettingsHelp", SelectedProvider.ToDisplayName());

    public bool CanApplyApiKey => !string.IsNullOrWhiteSpace(ApiKeyDraft);
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);

    public bool CanRecordSelectedSource =>
        IsAudioDevicesInitialized &&
        (SelectedSource is not (AudioSource.Microphone or AudioSource.MicAndSystem)
         || MicrophoneReadiness.CanRecord);

    public string DeviceStatusText => IsAudioDevicesInitializing || !IsAudioDevicesInitialized
        ? L("AudioDevicesLoading")
        : SelectedSource is AudioSource.Microphone or AudioSource.MicAndSystem &&
          (!MicrophoneReadiness.CanRecord || MicrophoneReadiness.IsWarning)
            ? LocalizedDisplayNames.AudioDeviceReadiness(MicrophoneReadiness.Message)
            : L("DevicesReady");

    partial void OnSelectedThemeChanged(AppThemePreference value)
    {
        settings.ThemePreference = value;
        TryExternalAction(() => appearanceService.ApplyTheme(value), L("ThemeApplyFailed"));
        PersistSettings(L("ThemeSaved"));
    }

    partial void OnIsAudioDevicesInitializedChanged(bool value)
    {
        OnPropertyChanged(nameof(CanRecordSelectedSource));
        OnPropertyChanged(nameof(DeviceStatusText));
    }

    partial void OnIsAudioDevicesInitializingChanged(bool value)
    {
        OnPropertyChanged(nameof(DeviceStatusText));
    }

    partial void OnSelectedLanguageChanged(AppLanguagePreference value)
    {
        settings.LanguagePreference = value;
        TryExternalAction(() => appearanceService.ApplyLanguage(value), L("LanguageApplyFailed"));
        RefreshLocalization();
        PersistSettings(L("LanguageSaved"));
    }

    partial void OnSelectedProviderChanged(AIProvider value)
    {
        settings.Provider = value;
        ApiKeyDraft = "";
        PersistSettings(L("AIProviderSaved"));
        RefreshApiKeyStatus();
    }

    partial void OnSelectedSourceChanged(AudioSource value)
    {
        if (!Enum.IsDefined(value))
        {
            SelectedSource = AudioSource.Microphone;
            return;
        }

        settings.SelectedSource = value;
        PersistSettings(L("RecordingSourceSaved"));
        if (IsAudioDevicesInitialized)
        {
            RefreshMicrophoneReadiness();
        }
        else
        {
            OnPropertyChanged(nameof(CanRecordSelectedSource));
            OnPropertyChanged(nameof(DeviceStatusText));
        }
    }

    partial void OnSelectedMicrophoneDeviceChanged(AudioCaptureDevice? value)
    {
        if (synchronizingAudioDevices)
        {
            return;
        }

        settings.MicrophoneDeviceId = value?.Id;
        PersistSettings(L("MicrophoneSaved"));
        if (IsAudioDevicesInitialized)
        {
            RefreshMicrophoneReadiness();
        }
    }

    partial void OnSelectedSystemDeviceChanged(AudioCaptureDevice? value)
    {
        if (synchronizingAudioDevices)
        {
            return;
        }

        settings.SystemDeviceId = value?.Id;
        PersistSettings(L("SystemOutputSaved"));
        OnPropertyChanged(nameof(DeviceStatusText));
    }

    partial void OnEnableSilenceDetectionChanged(bool value)
    {
        settings.EnableSilenceDetection = value;
        PersistSettings(L("SilenceDetectionSaved"));
    }

    partial void OnCompressAudioBeforeUploadChanged(bool value)
    {
        settings.CompressAudioBeforeUpload = value;
        PersistSettings(L("UploadCompressionSaved"));
    }

    partial void OnAutoNameRecordingsChanged(bool value)
    {
        settings.AutoNameRecordings = value;
        PersistSettings(L("AutomaticNamingSaved"));
    }

    partial void OnEnableGlobalHotkeyChanged(bool value)
    {
        settings.EnableGlobalHotkey = value;
        PersistSettings(L("GlobalHotkeySaved"));
    }

    partial void OnMinimizeToTrayChanged(bool value)
    {
        settings.MinimizeToTray = value;
        PersistSettings(L("TrayPreferenceSaved"));
    }

    partial void OnLocalOnlyModeChanged(bool value)
    {
        settings.LocalOnlyMode = value;
        PersistSettings(L("SettingsReady"));
    }

    partial void OnEnableDualChannelRecordingChanged(bool value)
    {
        settings.EnableDualChannelRecording = value;
        PersistSettings(L("SettingsReady"));
    }

    partial void OnLocalWhisperModelChanged(string value)
    {
        settings.LocalWhisperModel = string.IsNullOrWhiteSpace(value) ? "base" : value.Trim();
        PersistSettings(L("SettingsReady"));
    }

    partial void OnSelectedTextProviderChanged(TextAIProvider value)
    {
        settings.TextProvider = value;
        PersistSettings(L("SettingsReady"));
    }

    partial void OnCustomLlmEndpointChanged(string value)
    {
        settings.CustomLlmEndpoint = value?.Trim() ?? "";
        PersistSettings(L("SettingsReady"));
    }

    partial void OnCustomLlmModelChanged(string value)
    {
        settings.CustomLlmModel = value?.Trim() ?? "";
        PersistSettings(L("SettingsReady"));
    }

    partial void OnSelectedSummaryTemplateChanged(SummaryTemplateKind value)
    {
        settings.SummaryTemplate = value;
        PersistSettings(L("SettingsReady"));
    }

    partial void OnCustomSummaryPromptChanged(string value)
    {
        settings.CustomSummaryPrompt = value;
        PersistSettings(L("SettingsReady"));
    }

    partial void OnEnablePostStopM4aArchivalChanged(bool value)
    {
        settings.EnablePostStopM4aArchival = value;
        PersistSettings(L("SettingsReady"));
    }

    partial void OnCloudflareR2BackupEnabledChanged(bool value)
    {
        settings.CloudflareR2BackupEnabled = value;
        PersistSettings(L("SettingsReady"));
    }

    partial void OnCloudflareR2EncryptBackupsChanged(bool value)
    {
        settings.CloudflareR2EncryptBackups = value;
        PersistSettings(L("SettingsReady"));
    }

    partial void OnCloudflareR2AccountIdChanged(string value)
    {
        settings.CloudflareR2AccountId = value?.Trim();
        PersistSettings(L("SettingsReady"));
    }

    partial void OnCloudflareR2BucketNameChanged(string value)
    {
        settings.CloudflareR2BucketName = value?.Trim();
        PersistSettings(L("SettingsReady"));
    }

    partial void OnObsidianVaultPathChanged(string value)
    {
        settings.ObsidianVaultPath = value?.Trim();
        PersistSettings(L("SettingsReady"));
    }

    partial void OnEnableFloatingRecordingPillChanged(bool value)
    {
        settings.EnableFloatingRecordingPill = value;
        PersistSettings(L("SettingsReady"));
    }

    partial void OnEnableMeetingAutoDetectChanged(bool value)
    {
        settings.EnableMeetingAutoDetect = value;
        PersistSettings(L("SettingsReady"));
    }

    partial void OnSilenceAutoPauseMinutesChanged(int value)
    {
        settings.SilenceAutoPauseMinutes = Math.Clamp(value, 0, 120);
        PersistSettings(L("SettingsReady"));
    }

    partial void OnEnableSmartSpeedSkipSilenceChanged(bool value)
    {
        settings.EnableSmartSpeedSkipSilence = value;
        PersistSettings(L("SettingsReady"));
    }

    partial void OnEnablePlaybackLoudnessNormalizationChanged(bool value)
    {
        settings.EnablePlaybackLoudnessNormalization = value;
        PersistSettings(L("SettingsReady"));
    }

    partial void OnEnableLiveCaptionsChanged(bool value)
    {
        settings.EnableLiveCaptions = value;
        PersistSettings(L("SettingsReady"));
    }

    partial void OnAutoOffloadDaysChanged(int value)
    {
        settings.AutoOffloadDays = Math.Clamp(value, 1, 365);
        PersistSettings(L("SettingsReady"));
    }

    partial void OnAutoStartWithWindowsChanged(bool value)
    {
        settings.AutoStartWithWindows = value;
        startupService.SetEnabled(value, StartMinimizedToTray);
        PersistSettings(value ? "WSR will start automatically with Windows." : "Windows auto-start disabled.");
    }

    partial void OnStartMinimizedToTrayChanged(bool value)
    {
        settings.StartMinimizedToTray = value;
        if (AutoStartWithWindows)
        {
            startupService.SetEnabled(true, value);
        }

        PersistSettings(L("SettingsReady"));
    }

    partial void OnEnablePlaybackVoiceClarityChanged(bool value)
    {
        settings.EnablePlaybackVoiceClarity = value;
        PersistSettings(L("SettingsReady"));
    }

    partial void OnEnablePreTranscribeVoiceClarityChanged(bool value)
    {
        settings.EnablePreTranscribeVoiceClarity = value;
        PersistSettings(L("SettingsReady"));
    }

    partial void OnCalendarIcsSourceChanged(string value)
    {
        settings.CalendarIcsSource = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        PersistSettings(L("SettingsReady"));
    }

    partial void OnEnableAutoCheckUpdatesChanged(bool value)
    {
        settings.EnableAutoCheckUpdates = value;
        PersistSettings(L("SettingsReady"));
    }

    partial void OnCustomVocabularyChanged(string value)
    {
        settings.CustomVocabulary = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        PersistSettings(L("SettingsReady"));
    }

    partial void OnTargetCaptureProcessNameChanged(string value)
    {
        settings.TargetCaptureProcessName = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        PersistSettings(L("SettingsReady"));
    }

    partial void OnSelectedCaptureAppChanged(RunningAudioAppInfo? value)
    {
        var procName = value?.ProcessName ?? "";
        if (!string.Equals(TargetCaptureProcessName, procName, StringComparison.OrdinalIgnoreCase))
        {
            TargetCaptureProcessName = procName;
        }
    }

    [RelayCommand]
    private void RefreshRunningAudioApps()
    {
        RefreshRunningAudioAppsInternal();
        StatusMessage = $"Detected {Math.Max(0, RunningAudioApps.Count - 1)} running app(s) for per-app audio capture.";
    }

    private void RefreshRunningAudioAppsInternal()
    {
        var apps = AudioAppProcessCatalog.GetRunningAudioApps().ToList();
        if (!string.IsNullOrWhiteSpace(TargetCaptureProcessName) &&
            !apps.Any(a => string.Equals(a.ProcessName, TargetCaptureProcessName, StringComparison.OrdinalIgnoreCase)))
        {
            apps.Add(new RunningAudioAppInfo(TargetCaptureProcessName, $"{TargetCaptureProcessName} (not running)", 0));
        }

        RunningAudioApps = apps;
        SelectedCaptureApp = apps.FirstOrDefault(
            a => string.Equals(a.ProcessName, TargetCaptureProcessName, StringComparison.OrdinalIgnoreCase))
            ?? apps[0];
    }

    partial void OnSummaryWebhookUrlChanged(string value)
    {
        settings.SummaryWebhookUrl = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        PersistSettings(L("SettingsReady"));
    }

    partial void OnAutoSendSummaryWebhookChanged(bool value)
    {
        settings.AutoSendSummaryWebhook = value;
        PersistSettings(L("SettingsReady"));
    }

    partial void OnSelectedCustomSummaryTemplateChanged(CustomSummaryTemplateItem? value)
    {
        settings.SelectedCustomSummaryTemplateId = value?.Id;
        if (value is not null)
        {
            CustomTemplateNameDraft = value.Name;
            CustomTemplatePromptDraft = value.Prompt;
            CustomSummaryPrompt = value.Prompt;
        }

        PersistSettings(L("SettingsReady"));
    }

    [RelayCommand]
    private void SaveCustomSummaryTemplate()
    {
        var name = CustomTemplateNameDraft?.Trim() ?? "";
        var prompt = CustomTemplatePromptDraft?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(prompt))
        {
            ErrorMessage = "Enter both a template name and prompt instruction first.";
            StatusMessage = ErrorMessage;
            return;
        }

        var existing = CustomSummaryTemplates.FirstOrDefault(
            t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            existing.Name = name;
            existing.Prompt = prompt;
            var idx = CustomSummaryTemplates.IndexOf(existing);
            if (idx >= 0)
            {
                CustomSummaryTemplates[idx] = existing;
            }

            SelectedCustomSummaryTemplate = existing;
        }
        else
        {
            var created = new CustomSummaryTemplateItem { Name = name, Prompt = prompt };
            CustomSummaryTemplates.Add(created);
            SelectedCustomSummaryTemplate = created;
        }

        settings.CustomSummaryTemplates = CustomSummaryTemplates.ToList();
        settings.SelectedCustomSummaryTemplateId = SelectedCustomSummaryTemplate?.Id;
        SelectedSummaryTemplate = SummaryTemplateKind.Custom;
        CustomSummaryPrompt = prompt;
        PersistSettings($"Saved custom summary template '{name}'.");
    }

    [RelayCommand]
    private void DeleteSelectedCustomSummaryTemplate()
    {
        if (SelectedCustomSummaryTemplate is null)
        {
            return;
        }

        var removedName = SelectedCustomSummaryTemplate.Name;
        CustomSummaryTemplates.Remove(SelectedCustomSummaryTemplate);
        settings.CustomSummaryTemplates = CustomSummaryTemplates.ToList();
        SelectedCustomSummaryTemplate = CustomSummaryTemplates.FirstOrDefault();
        PersistSettings($"Removed custom summary template '{removedName}'.");
    }

    public string ResolveEffectiveCustomPrompt()
    {
        if (!string.IsNullOrWhiteSpace(CustomSummaryPrompt))
        {
            return CustomSummaryPrompt.Trim();
        }

        return SelectedCustomSummaryTemplate?.Prompt?.Trim() ?? "";
    }

    private static List<CustomSummaryTemplateItem> DefaultCustomTemplates() =>
    [
        new CustomSummaryTemplateItem
        {
            Id = "preset-sales-call",
            Name = "Sales Call Brief",
            Prompt = "Summarize this sales call in Markdown with sections:\n## Customer Context & Pain Points\n## Requirements & Budget Signals\n## Objections\n## Next Steps & Owners"
        },
        new CustomSummaryTemplateItem
        {
            Id = "preset-sprint-retro",
            Name = "Sprint Retro",
            Prompt = "Summarize this sprint retrospective in Markdown with sections:\n## What Went Well\n## What Slowed Us Down\n## Process Improvements\n## Action Items"
        },
        new CustomSummaryTemplateItem
        {
            Id = "preset-executive-id",
            Name = "Ringkasan Eksekutif (ID)",
            Prompt = "Ringkas transkrip rapat ini dalam Bahasa Indonesia (Markdown) dengan bagian:\n## Ringkasan Eksekutif\n## Keputusan Utama\n## Risiko & Tindak Lanjut\n## Action Items"
        }
    ];

    partial void OnRememberApiKeysChanged(bool value)
    {
        if (synchronizingRememberApiKeys)
        {
            return;
        }

        var previous = settings.RememberApiKeys;
        if (!TrySynchronizeRememberedCredentials(value, out var previousCredentials))
        {
            RestoreRememberApiKeysProperty(previous);
            return;
        }

        settings.RememberApiKeys = value;
        if (!PersistSettings(L("ApiKeyPreferenceSaved")))
        {
            settings.RememberApiKeys = previous;
            var rollbackFailure = RestoreCredentials(previousCredentials);
            RestoreRememberApiKeysProperty(previous);
            if (rollbackFailure is not null)
            {
                SetError(L("RememberedApiKeysUpdateFailed"), rollbackFailure);
            }

            return;
        }

        StatusMessage = value
            ? L("ActiveApiKeysRemembered")
            : L("RememberedApiKeysRemoved");
    }

    partial void OnApiKeyDraftChanged(string value)
    {
        OnPropertyChanged(nameof(CanApplyApiKey));
        ApplySessionKeyCommand.NotifyCanExecuteChanged();
    }

    partial void OnErrorMessageChanged(string value)
    {
        OnPropertyChanged(nameof(HasError));
    }

    [RelayCommand(CanExecute = nameof(CanApplyApiKey))]
    private void ApplySessionKey()
    {
        var normalized = ApiKeyDraft.Trim();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            StatusMessage = F("PasteProviderKeyFirst", SelectedProvider.ToDisplayName());
            return;
        }

        var formatCheck = ProviderAIService.ValidateApiKeyFormat(SelectedProvider, normalized);
        var hasFormatWarning = !formatCheck.Success &&
            (normalized.StartsWith("sk_", StringComparison.OrdinalIgnoreCase) || normalized.Any(char.IsWhiteSpace));
        if (hasFormatWarning)
        {
            ErrorMessage = formatCheck.Message;
            StatusMessage = formatCheck.Message;
            return;
        }

        try
        {
            var previousCredential = credentialStore.ReadApiKey(SelectedProvider);
            var previousSessionKey = apiKeyEnvironment.ReadApiKey(SelectedProvider);
            if (RememberApiKeys)
            {
                credentialStore.WriteApiKey(SelectedProvider, normalized);
            }
            else
            {
                credentialStore.DeleteApiKey(SelectedProvider);
            }

            try
            {
                apiKeyEnvironment.SetApiKey(SelectedProvider, normalized);
            }
            catch (Exception activationFailure)
            {
                var rollbackFailures = new List<Exception> { activationFailure };
                TryRestoreCredential(SelectedProvider, previousCredential, rollbackFailures);
                try
                {
                    apiKeyEnvironment.SetApiKey(SelectedProvider, previousSessionKey);
                }
                catch (Exception rollbackFailure)
                {
                    rollbackFailures.Add(rollbackFailure);
                }

                throw rollbackFailures.Count == 1
                    ? activationFailure
                    : new AggregateException("API key activation rollback was incomplete.", rollbackFailures);
            }

            ApiKeyDraft = "";
            ClearError();
            StatusMessage = RememberApiKeys
                ? F("ProviderKeyLoadedRemembered", SelectedProvider.ToDisplayName())
                : F("ProviderKeyLoadedSession", SelectedProvider.ToDisplayName());
        }
        catch (Exception ex)
        {
            SetError(L("ApiKeyActivationFailed"), ex);
        }
        finally
        {
            RefreshApiKeyStatus();
        }
    }

    [RelayCommand]
    private void ForgetSelectedProviderKey()
    {
        Exception? failure = null;
        try
        {
            credentialStore.DeleteApiKey(SelectedProvider);
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        try
        {
            apiKeyEnvironment.SetApiKey(SelectedProvider, null);
        }
        catch (Exception ex)
        {
            failure ??= ex;
        }

        ApiKeyDraft = "";
        if (failure is null)
        {
            ClearError();
            StatusMessage = F("ProviderKeyRemoved", SelectedProvider.ToDisplayName());
        }
        else
        {
            SetError(L("ApiKeyRemovalIncomplete"), failure);
        }

        RefreshApiKeyStatus();
    }

    [RelayCommand]
    private Task RefreshAudioDevicesAsync()
    {
        return InitializeAudioDevicesAsync(CancellationToken.None, force: true);
    }

    public async Task InitializeAudioDevicesAsync(
        CancellationToken cancellationToken = default,
        bool force = false)
    {
        await audioDeviceInitializationGate.WaitAsync(cancellationToken);
        try
        {
            if (IsAudioDevicesInitialized && !force)
            {
                return;
            }

            IsAudioDevicesInitializing = true;
            try
            {
                var query = Task.Run(QueryAudioDevices, cancellationToken);
                var result = await query.WaitAsync(TimeSpan.FromSeconds(8), cancellationToken);
                ApplyAudioDevices(result);
                IsAudioDevicesInitialized = true;
                if (result.SettingsChanged)
                {
                    PersistSettings(L("AudioDevicesRefreshed"));
                }
                else if (!HasError)
                {
                    StatusMessage = L("AudioDevicesRefreshed");
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                ApplySafeDefaultDevices(isLoading: false);
                IsAudioDevicesInitialized = true;
                SetError(L("AudioDevicesLoadFailed"), exception);
            }
        }
        finally
        {
            IsAudioDevicesInitializing = false;
            audioDeviceInitializationGate.Release();
        }
    }

    [RelayCommand]
    private void RequestRecordingsFolderChange()
    {
        RecordingsFolderChangeRequested?.Invoke(
            this,
            new RecordingsFolderChangeRequestedEventArgs(RecordingsFolderPath));
    }

    /// <summary>
    /// Persists the folder after the parent coordinator has successfully moved
    /// the library/queue boundary. Calling the request command alone never
    /// changes persistent state.
    /// </summary>
    public void CommitRecordingsFolderChange(string folderPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderPath);
        var normalized = Path.GetFullPath(folderPath.Trim());
        if (StringComparer.OrdinalIgnoreCase.Equals(normalized, RecordingsFolderPath))
        {
            return;
        }

        RecordingsFolderPath = normalized;
        settings.RecordingsFolderPath = normalized;
        PersistSettings(L("RecordingsFolderSaved"));
    }

    public void UpdateRecordingSort(RecordingSortOption sort)
    {
        if (settings.RecordingSort == sort)
        {
            return;
        }

        settings.RecordingSort = sort;
        PersistSettings(L("RecordingSortSaved"));
        OnPropertyChanged(nameof(RecordingSort));
    }

    public void UpdatePlaybackSpeed(double speed)
    {
        if (!double.IsFinite(speed) || speed <= 0 || Math.Abs(settings.PlaybackSpeed - speed) < 0.001)
        {
            return;
        }

        settings.PlaybackSpeed = speed;
        PersistSettings(L("PlaybackSpeedSaved"));
        OnPropertyChanged(nameof(PlaybackSpeed));
    }

    public void SaveWindowBounds(double width, double height)
    {
        var changed = false;
        if (double.IsFinite(width) && width > 0 && Math.Abs(settings.WindowWidth - width) >= 0.5)
        {
            settings.WindowWidth = width;
            changed = true;
        }

        if (double.IsFinite(height) && height > 0 && Math.Abs(settings.WindowHeight - height) >= 0.5)
        {
            settings.WindowHeight = height;
            changed = true;
        }

        if (!changed)
        {
            return;
        }

        PersistSettings(L("WindowBoundsSaved"));
        OnPropertyChanged(nameof(WindowWidth));
        OnPropertyChanged(nameof(WindowHeight));
    }

    public void RefreshApiKeyStatus()
    {
        OnPropertyChanged(nameof(HasApiKeyForSelectedProvider));
        OnPropertyChanged(nameof(ApiKeyStatus));
        OnPropertyChanged(nameof(AiSettingsTitle));
        OnPropertyChanged(nameof(AiSettingsHelpText));
    }

    public void RefreshLocalization()
    {
        RelocalizeDefaultDevices();
        RefreshApiKeyStatus();
        OnPropertyChanged(nameof(DeviceStatusText));
        OnPropertyChanged(nameof(ProductVersion));
        CollectionViewSource.GetDefaultView(ThemeOptions)?.Refresh();
        CollectionViewSource.GetDefaultView(Providers)?.Refresh();
        CollectionViewSource.GetDefaultView(Sources)?.Refresh();
    }

    private bool LoadAudioDevicesCore()
    {
        try
        {
            var result = QueryAudioDevices();
            ApplyAudioDevices(result);
            return result.SettingsChanged;
        }
        catch (Exception ex)
        {
            ApplySafeDefaultDevices(isLoading: false);
            SetError(L("AudioDevicesLoadFailed"), ex);
            return false;
        }
    }

    private AudioDeviceQueryResult QueryAudioDevices()
    {
        var microphones = deviceCatalog.GetMicrophones();
        var systemOutputs = deviceCatalog.GetSystemOutputs();
        var normalizedMicrophones = microphones.Count > 0
            ? LocalizeDefaultDevices(microphones, AudioSignalChannel.Microphone, L("DefaultMicrophone"))
            : [DefaultDevice(AudioSignalChannel.Microphone, L("DefaultMicrophone"))];
        var normalizedSystemOutputs = systemOutputs.Count > 0
            ? LocalizeDefaultDevices(systemOutputs, AudioSignalChannel.System, L("DefaultSystemOutput"))
            : [DefaultDevice(AudioSignalChannel.System, L("DefaultSystemOutput"))];
        var microphone = FindDevice(normalizedMicrophones, settings.MicrophoneDeviceId);
        var systemOutput = FindDevice(normalizedSystemOutputs, settings.SystemDeviceId);
        var settingsChanged =
            !StringComparer.Ordinal.Equals(settings.MicrophoneDeviceId, microphone.Id)
            || !StringComparer.Ordinal.Equals(settings.SystemDeviceId, systemOutput.Id);

        AudioDeviceReadiness readiness;
        Exception? readinessError = null;
        try
        {
            readiness = deviceCatalog.GetMicrophoneReadiness(microphone.Id);
        }
        catch (Exception exception)
        {
            readiness = new AudioDeviceReadiness(
                false,
                L("MicrophoneReadinessCheckFailedSentence"));
            readinessError = exception;
        }

        return new AudioDeviceQueryResult(
            normalizedMicrophones,
            normalizedSystemOutputs,
            microphone,
            systemOutput,
            readiness,
            readinessError,
            settingsChanged);
    }

    private void ApplyAudioDevices(AudioDeviceQueryResult result)
    {
        MicrophoneDevices = result.Microphones;
        SystemDevices = result.SystemOutputs;
        synchronizingAudioDevices = true;
        try
        {
            SelectedMicrophoneDevice = result.SelectedMicrophone;
            SelectedSystemDevice = result.SelectedSystemOutput;
        }
        finally
        {
            synchronizingAudioDevices = false;
        }

        settings.MicrophoneDeviceId = result.SelectedMicrophone.Id;
        settings.SystemDeviceId = result.SelectedSystemOutput.Id;
        MicrophoneReadiness = result.MicrophoneReadiness;
        if (result.ReadinessError is null)
        {
            ClearError();
        }
        else
        {
            SetError(L("MicrophoneReadinessCheckFailed"), result.ReadinessError);
        }

        OnPropertyChanged(nameof(CanRecordSelectedSource));
        OnPropertyChanged(nameof(DeviceStatusText));
    }

    private void ApplySafeDefaultDevices(bool isLoading)
    {
        MicrophoneDevices = [DefaultDevice(AudioSignalChannel.Microphone, L("DefaultMicrophone"))];
        SystemDevices = [DefaultDevice(AudioSignalChannel.System, L("DefaultSystemOutput"))];
        synchronizingAudioDevices = true;
        try
        {
            SelectedMicrophoneDevice = MicrophoneDevices[0];
            SelectedSystemDevice = SystemDevices[0];
        }
        finally
        {
            synchronizingAudioDevices = false;
        }

        MicrophoneReadiness = new AudioDeviceReadiness(
            false,
            L(isLoading ? "AudioDevicesLoading" : "MicrophoneReadinessCheckFailedSentence"));
        OnPropertyChanged(nameof(CanRecordSelectedSource));
        OnPropertyChanged(nameof(DeviceStatusText));
    }

    private void RefreshMicrophoneReadiness()
    {
        try
        {
            MicrophoneReadiness = deviceCatalog.GetMicrophoneReadiness(SelectedMicrophoneDevice?.Id);
        }
        catch (Exception ex)
        {
            MicrophoneReadiness = new AudioDeviceReadiness(false, L("MicrophoneReadinessCheckFailedSentence"));
            SetError(L("MicrophoneReadinessCheckFailed"), ex);
        }

        OnPropertyChanged(nameof(CanRecordSelectedSource));
        OnPropertyChanged(nameof(DeviceStatusText));
    }

    private void LoadRememberedCredentials()
    {
        if (!RememberApiKeys)
        {
            return;
        }

        foreach (var provider in Providers.Where(p => p != AIProvider.LocalWhisper))
        {
            try
            {
                var apiKey = credentialStore.ReadApiKey(provider);
                if (!string.IsNullOrWhiteSpace(apiKey))
                {
                    apiKeyEnvironment.SetApiKey(provider, apiKey);
                }
            }
            catch (Exception ex)
            {
                SetError(F("RememberedProviderKeyLoadFailed", provider.ToDisplayName()), ex);
            }
        }
    }

    private bool TrySynchronizeRememberedCredentials(
        bool remember,
        out Dictionary<AIProvider, string?> previousCredentials)
    {
        previousCredentials = [];
        try
        {
            var cloudProviders = Providers.Where(p => p != AIProvider.LocalWhisper).ToList();
            foreach (var provider in cloudProviders)
            {
                previousCredentials[provider] = credentialStore.ReadApiKey(provider);
            }

            foreach (var provider in cloudProviders)
            {
                var activeKey = apiKeyEnvironment.ReadApiKey(provider);
                if (remember && !string.IsNullOrWhiteSpace(activeKey))
                {
                    credentialStore.WriteApiKey(provider, activeKey);
                }
                else
                {
                    credentialStore.DeleteApiKey(provider);
                }
            }

            ClearError();
            return true;
        }
        catch (Exception ex)
        {
            var rollbackFailure = RestoreCredentials(previousCredentials);
            SetError(
                L("RememberedApiKeysUpdateFailed"),
                rollbackFailure is null
                    ? ex
                    : new AggregateException("Credential update rollback was incomplete.", ex, rollbackFailure));
            return false;
        }
    }

    private Exception? RestoreCredentials(IReadOnlyDictionary<AIProvider, string?> credentials)
    {
        var failures = new List<Exception>();
        foreach (var (provider, apiKey) in credentials)
        {
            TryRestoreCredential(provider, apiKey, failures);
        }

        return failures.Count switch
        {
            0 => null,
            1 => failures[0],
            _ => new AggregateException(failures)
        };
    }

    private void RestoreRememberApiKeysProperty(bool value)
    {
        synchronizingRememberApiKeys = true;
        try
        {
            RememberApiKeys = value;
        }
        finally
        {
            synchronizingRememberApiKeys = false;
        }
    }

    private void TryRestoreCredential(
        AIProvider provider,
        string? apiKey,
        ICollection<Exception> failures)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                credentialStore.DeleteApiKey(provider);
            }
            else
            {
                credentialStore.WriteApiKey(provider, apiKey);
            }
        }
        catch (Exception rollbackFailure)
        {
            failures.Add(rollbackFailure);
        }
    }

    private void TryApplyAppearance()
    {
        TryExternalAction(
            () => appearanceService.ApplyTheme(SelectedTheme),
            L("SavedThemeApplyFailed"));
        TryExternalAction(
            () => appearanceService.ApplyLanguage(SelectedLanguage),
            L("SavedLanguageApplyFailed"));
    }

    [RelayCommand]
    private void OpenRepository() => OpenExternalUri("https://github.com/mnuradli1/wsr-windows-sound-recorder");

    [RelayCommand]
    private void OpenSupport() => OpenExternalUri("https://github.com/mnuradli1/wsr-windows-sound-recorder/issues");

    [RelayCommand]
    private void OpenPrivacy() => OpenExternalUri("https://github.com/mnuradli1/wsr-windows-sound-recorder#privacy");

    [RelayCommand]
    private void CheckForUpdates() => OpenExternalUri("https://github.com/mnuradli1/wsr-windows-sound-recorder/releases/latest");

    private void OpenExternalUri(string uri)
    {
        TryExternalAction(
            () => Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true }),
            L("CouldNotOpenLink"));
    }

    private void TryExternalAction(Action action, string message)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            SetError(message, ex);
        }
    }

    private bool PersistSettings(string successMessage)
    {
        try
        {
            settingsStore.Save(settings);
            ClearError();
            StatusMessage = successMessage;
            return true;
        }
        catch (Exception ex)
        {
            SetError(L("SettingsSaveFailed"), ex);
            return false;
        }
    }

    private void SetError(string message, Exception exception)
    {
        ErrorMessage = F("ContextWithError", message, exception.Message);
        StatusMessage = ErrorMessage;
    }

    private void ClearError()
    {
        ErrorMessage = "";
    }

    private static AudioCaptureDevice FindDevice(
        IReadOnlyList<AudioCaptureDevice> devices,
        string? deviceId)
    {
        return devices.FirstOrDefault(device =>
                   StringComparer.Ordinal.Equals(device.Id, deviceId))
               ?? devices[0];
    }

    private static AudioCaptureDevice DefaultDevice(AudioSignalChannel channel, string name)
    {
        return new AudioCaptureDevice
        {
            Id = "",
            Name = name,
            Channel = channel
        };
    }

    private sealed record AudioDeviceQueryResult(
        IReadOnlyList<AudioCaptureDevice> Microphones,
        IReadOnlyList<AudioCaptureDevice> SystemOutputs,
        AudioCaptureDevice SelectedMicrophone,
        AudioCaptureDevice SelectedSystemOutput,
        AudioDeviceReadiness MicrophoneReadiness,
        Exception? ReadinessError,
        bool SettingsChanged);

    private void RelocalizeDefaultDevices()
    {
        var microphoneId = SelectedMicrophoneDevice?.Id;
        var systemId = SelectedSystemDevice?.Id;
        MicrophoneDevices = LocalizeDefaultDevices(
            MicrophoneDevices,
            AudioSignalChannel.Microphone,
            L("DefaultMicrophone"));
        SystemDevices = LocalizeDefaultDevices(
            SystemDevices,
            AudioSignalChannel.System,
            L("DefaultSystemOutput"));

        synchronizingAudioDevices = true;
        try
        {
            SelectedMicrophoneDevice = FindDevice(MicrophoneDevices, microphoneId);
            SelectedSystemDevice = FindDevice(SystemDevices, systemId);
        }
        finally
        {
            synchronizingAudioDevices = false;
        }
    }

    private static IReadOnlyList<AudioCaptureDevice> LocalizeDefaultDevices(
        IReadOnlyList<AudioCaptureDevice> devices,
        AudioSignalChannel channel,
        string defaultName)
    {
        return devices.Select(device => string.IsNullOrWhiteSpace(device.Id)
            ? new AudioCaptureDevice
            {
                Id = "",
                Name = defaultName,
                Channel = channel,
                WaveInDeviceNumber = device.WaveInDeviceNumber
            }
            : device).ToArray();
    }

    private static string DefaultRecordingsFolderPath()
    {
        var music = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var root = string.IsNullOrWhiteSpace(music) ? home : music;
        return Path.Combine(root, "WSR Recordings");
    }

    private static string L(string key) => LocalizationService.Current.Get(key);

    private static string F(string key, params object?[] args) =>
        LocalizationService.Current.Format(key, args);
}
