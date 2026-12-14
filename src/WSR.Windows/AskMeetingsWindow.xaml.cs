using System.Collections.ObjectModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using WSR.Core.Models;
using WSR.Services.AI;
using WSR.Windows.Services;
using WSR.Windows.ViewModels;

namespace WSR.Windows;

public partial class AskMeetingsWindow : Window
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private readonly MainViewModel viewModel;
    private readonly Action<Guid, double> jumpToCitationCallback;
    private readonly ObservableCollection<MeetingOption> options;

    public AskMeetingsWindow(MainViewModel viewModel, Action<Guid, double> jumpToCitationCallback)
    {
        this.viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        this.jumpToCitationCallback = jumpToCitationCallback ?? throw new ArgumentNullException(nameof(jumpToCitationCallback));
        InitializeComponent();
        SourceInitialized += (_, _) => ApplyTitleBarTheme();

        var transcribed = viewModel.Library.AllRecordings
            .Where(r => r.HasTranscript)
            .OrderByDescending(r => r.StartedAt)
            .ToList();
        options = new ObservableCollection<MeetingOption>(
            transcribed.Select((r, idx) => new MeetingOption(r, isSelected: idx < 5)));
        MeetingsList.ItemsSource = options;
        UpdatePrivacyPreview();
        Loaded += (_, _) => QuestionBox.Focus();
    }

    private void ScopeAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var opt in options) opt.IsSelected = true;
        RefreshList();
    }

    private void ScopeWeek_Click(object sender, RoutedEventArgs e)
    {
        var cutoff = DateTimeOffset.Now.AddDays(-7);
        foreach (var opt in options) opt.IsSelected = opt.Recording.StartedAt >= cutoff;
        RefreshList();
    }

    private void ScopeMonth_Click(object sender, RoutedEventArgs e)
    {
        var cutoff = DateTimeOffset.Now.AddDays(-30);
        foreach (var opt in options) opt.IsSelected = opt.Recording.StartedAt >= cutoff;
        RefreshList();
    }

    private void ScopeFavorites_Click(object sender, RoutedEventArgs e)
    {
        foreach (var opt in options) opt.IsSelected = opt.Recording.Metadata.IsFavorite;
        RefreshList();
    }

    private void SelectionCheckBox_Click(object sender, RoutedEventArgs e) => UpdatePrivacyPreview();

    private void RefreshList()
    {
        MeetingsList.Items.Refresh();
        UpdatePrivacyPreview();
    }

    private void UpdatePrivacyPreview()
    {
        var selected = options.Where(o => o.IsSelected).ToList();
        var endpoint = viewModel.Settings.SelectedTextProvider == TextAIProvider.OpenAICompatible
            ? viewModel.Settings.CustomLlmEndpoint
            : "https://api.openai.com/v1";
        var isLocal = Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && LocalOnlyHttpMessageHandler.IsLoopbackUri(uri);
        var locality = isLocal ? "Local loopback (private)" : $"Cloud ({uri?.Host ?? endpoint})";
        PrivacyPreviewText.Text = $"Scope: {selected.Count} meeting(s) selected · Destination: {locality}";
    }

    private void QuestionBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            AskButton_Click(sender, e);
            e.Handled = true;
        }
    }

    private async void AskButton_Click(object sender, RoutedEventArgs e)
    {
        var question = QuestionBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(question))
        {
            return;
        }

        var selectedRecordings = options.Where(o => o.IsSelected).Select(o => o.Recording).ToList();
        if (selectedRecordings.Count == 0)
        {
            AnswerBox.Text = "Select at least one transcribed meeting on the left first.";
            return;
        }

        AskButton.IsEnabled = false;
        CitationsPanel.Visibility = Visibility.Collapsed;
        AnswerBox.Text = "Analyzing selected meetings...";
        try
        {
            var answer = await viewModel.AskSelectedRecordingsAsync(question, selectedRecordings);
            AnswerBox.Text = answer;

            var contexts = selectedRecordings
                .Select(r => new ScopedMeetingContext(r.Id, r.DisplayName, r.StartedAt, ""))
                .ToList();
            var citations = OpenAICompatibleChatProvider.ParseCitations(answer, contexts);
            if (citations.Count > 0)
            {
                CitationsItems.ItemsSource = citations;
                CitationsPanel.Visibility = Visibility.Visible;
            }
        }
        catch (Exception ex)
        {
            AnswerBox.Text = $"Error: {ex.Message}";
        }
        finally
        {
            AskButton.IsEnabled = true;
        }
    }

    private void CitationButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: MeetingCitation citation })
        {
            jumpToCitationCallback(citation.RecordingId, citation.TimestampSeconds);
            Close();
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void ApplyTitleBarTheme()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            var useDark = ThemeService.IsDarkTheme ? 1 : 0;
            _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref useDark, sizeof(int));
        }
        catch
        {
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private sealed class MeetingOption(RecordingItem recording, bool isSelected)
    {
        public RecordingItem Recording { get; } = recording;
        public bool IsSelected { get; set; } = isSelected;
        public string DisplayName => Recording.DisplayName;
        public string DateLabel => Recording.StartedAt.LocalDateTime.ToString("g");
    }
}
