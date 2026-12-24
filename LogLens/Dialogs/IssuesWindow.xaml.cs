using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using LogLens.Models;
using LogLens.Services;

namespace LogLens.Dialogs;

public partial class IssuesWindow : Window
{
    private readonly IssueRecorder _recorder;
    private readonly AppSettings _settings;
    private List<LogIssue> _rows = [];
    private bool _loading = true;

    public IssuesWindow(IssueRecorder recorder, AppSettings settings)
    {
        InitializeComponent();
        _recorder = recorder;
        _settings = settings;

        FatalFilter.IsChecked = true;
        ErrorFilter.IsChecked = true;
        WarnFilter.IsChecked = false;   // warnings are usually noise until you go looking
        HideFiled.IsChecked = false;
        ShowIgnored.IsChecked = false;

        _loading = false;
        Reload();
    }

    private LogIssue? Selected => Grid.SelectedItem as LogIssue;

    // ---- loading -------------------------------------------------------------------

    private const string AllViews = "(all views)";

    /// <summary>The selected view filter, or null for all.</summary>
    private string? ViewScope =>
        ViewFilter.SelectedItem is string s && s != AllViews ? s : null;

    /// <summary>One entry in the application dropdown; Source is null for "all".</summary>
    private sealed record SourceChoice(string? Source, string Label)
    {
        public override string ToString() => Label;
    }

    /// <summary>The selected application (source file) filter, or null for all.</summary>
    private string? SourceScope => (SourceFilter.SelectedItem as SourceChoice)?.Source;

    private void Reload()
    {
        if (_loading) return;

        // Make sure anything still queued is on disk before we read.
        _recorder.Flush();

        // Keep the view dropdown in step with what the database has actually seen.
        var views = _recorder.Store.DistinctViews();
        var keepView = ViewFilter.SelectedItem as string;
        var items = new List<string> { AllViews };
        items.AddRange(views);
        _loading = true;
        ViewFilter.ItemsSource = items;
        ViewFilter.SelectedItem = items.Contains(keepView ?? "") ? keepView : AllViews;

        // Applications are counted within the chosen view, so the numbers answer
        // "which app is noisiest in Prod?" rather than mixing environments.
        var tallies = _recorder.Store.CountsBySource(ShowIgnored.IsChecked == true, ViewScope);
        var keepSource = SourceScope;
        var sources = new List<SourceChoice> { new(null, "(all applications)") };
        sources.AddRange(tallies.Select(t => new SourceChoice(t.Source, $"{t.Source} ({t.Issues:N0})")));
        SourceFilter.ItemsSource = sources;
        // A source that has no issues left in this view falls back to "all" rather
        // than silently showing an empty list.
        SourceFilter.SelectedItem = sources.FirstOrDefault(c => c.Source == keepSource) ?? sources[0];
        _loading = false;

        var counts = _recorder.Store.CountsBySeverity(ShowIgnored.IsChecked == true, ViewScope, SourceScope);
        FatalFilter.Content = $"Fatal ({counts.GetValueOrDefault(Severity.Fatal)})";
        ErrorFilter.Content = $"Error ({counts.GetValueOrDefault(Severity.Error)})";
        WarnFilter.Content = $"Warn ({counts.GetValueOrDefault(Severity.Warn)})";

        var wanted = new List<Severity>();
        if (FatalFilter.IsChecked == true) wanted.Add(Severity.Fatal);
        if (ErrorFilter.IsChecked == true) wanted.Add(Severity.Error);
        if (WarnFilter.IsChecked == true) wanted.Add(Severity.Warn);

        var search = SearchBox.Text;
        var results = new List<LogIssue>();

        foreach (var sev in wanted)
        {
            results.AddRange(_recorder.Store.Query(
                severity: sev,
                view: ViewScope,
                source: SourceScope,
                includeIgnored: ShowIgnored.IsChecked == true,
                includeFiled: HideFiled.IsChecked != true,
                search: search));
        }

        _rows = results
            .OrderByDescending(i => i.Severity)
            .ThenByDescending(i => i.Count)
            .ThenByDescending(i => i.LastSeenUtc)
            .ToList();

        var keepKey = Selected is { } sel ? (sel.Hash, sel.View) : default;

        // Replacing ItemsSource throws away a column-header sort, so a refresh (or
        // the auto-refresh after Ignore / a Jira key) would undo "sort by Application".
        var keepSort = Grid.Items.SortDescriptions.ToList();
        Grid.ItemsSource = _rows;
        RestoreSort(keepSort);

        if (keepKey != default)
            Grid.SelectedItem = _rows.FirstOrDefault(i => (i.Hash, i.View) == keepKey);

        long total = _rows.Sum(i => i.Count);
        StatusText.Text = _rows.Count == 0
            ? "No issues recorded yet. They accumulate as fatal, error and warning lines arrive."
            : $"{_rows.Count:N0} distinct issue(s) · {total:N0} total occurrence(s) · {_recorder.Store.DatabasePath}";

        ShowDetail(Selected);
    }

    private void RestoreSort(List<SortDescription> sort)
    {
        if (sort.Count == 0) return;

        foreach (var d in sort) Grid.Items.SortDescriptions.Add(d);

        foreach (var column in Grid.Columns)
        {
            var match = sort.FirstOrDefault(d => d.PropertyName == column.SortMemberPath);
            column.SortDirection = match.PropertyName is null ? null : match.Direction;
        }
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => Reload();
    private void Filter_Changed(object sender, RoutedEventArgs e) => Reload();
    private void Search_Changed(object sender, TextChangedEventArgs e) => Reload();

    private void Grid_SelectionChanged(object sender, SelectionChangedEventArgs e) => ShowDetail(Selected);

    private void ShowDetail(LogIssue? issue)
    {
        if (issue is null)
        {
            DetailPanel.Visibility = Visibility.Collapsed;
            return;
        }

        DetailPanel.Visibility = Visibility.Visible;
        DetailTitle.Text = issue.Title;

        var facts = new StringBuilder();
        facts.Append($"{issue.Severity} · seen {issue.Count:N0} time(s)\n");
        facts.Append($"First {issue.FirstSeenLocal:yyyy-MM-dd HH:mm:ss}   Last {issue.LastSeenLocal:yyyy-MM-dd HH:mm:ss}\n");
        if (!string.IsNullOrWhiteSpace(issue.View)) facts.Append($"View: {issue.View}\n");
        if (!string.IsNullOrWhiteSpace(issue.Sources)) facts.Append($"Application: {string.Join(", ", issue.SourceList)}\n");
        if (!string.IsNullOrWhiteSpace(issue.ExceptionType)) facts.Append($"Exception: {issue.ExceptionType}\n");
        if (!string.IsNullOrWhiteSpace(issue.FaultingMethod)) facts.Append($"Method: {issue.FaultingMethod}\n");
        DetailFacts.Text = facts.ToString().TrimEnd();

        var sample = new StringBuilder();
        sample.AppendLine(issue.SampleLine);
        if (!string.IsNullOrWhiteSpace(issue.SampleDetail)) sample.AppendLine(issue.SampleDetail);
        sample.AppendLine();
        sample.AppendLine("--- grouping signature ---");
        sample.AppendLine(issue.Signature);
        DetailSample.Text = sample.ToString();

        JiraKeyBox.Text = issue.JiraKey ?? "";
        IgnoreButton.Content = issue.Ignored ? "Un-ignore" : "Ignore";

        ShowTriage(issue);
    }

    // ---- triage --------------------------------------------------------------------

    /// <summary>
    /// The verdict the Apply button would act on: the assistant's, for the issue it
    /// was asked about, and otherwise the rules' for whatever is selected.
    /// </summary>
    private (string Hash, string View, TriageResult Result)? _asked;
    private bool _triaging;

    private TriageResult TriageFor(LogIssue issue)
    {
        if (_asked is { } a && a.Hash == issue.Hash && a.View == issue.View) return a.Result;
        var rules = IssueTriage.Assess(issue, DateTime.UtcNow);
        return new TriageResult(rules, rules.Verdict, null, rules.Reasons, null);
    }

    private void ShowTriage(LogIssue issue)
    {
        var result = TriageFor(issue);
        var text = result.Describe();
        if (!string.IsNullOrWhiteSpace(issue.Notes)) text += "\n\nNotes:\n" + issue.Notes;
        TriageText.Text = text;

        ApplyTriageButton.Content = result.Verdict switch
        {
            TriageVerdict.FixNow => "Copy fix prompt",
            TriageVerdict.FileIssue => "Copy Jira ticket",
            TriageVerdict.Ignore => issue.Ignored ? "Already ignored" : "Ignore it",
            _ => "Nothing to do yet"
        };
        ApplyTriageButton.IsEnabled = !_triaging && result.Verdict switch
        {
            TriageVerdict.Watch => false,
            TriageVerdict.Ignore => !issue.Ignored,
            _ => true
        };
        TriageButton.IsEnabled = !_triaging;
    }

    private void TriageRow_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not LogIssue issue) return;
        Grid.SelectedItem = issue;
        Triage_Click(sender, e);
    }

    private async void Triage_Click(object sender, RoutedEventArgs e)
    {
        if (_triaging || Selected is not { } issue) return;

        _triaging = true;
        TriageButton.IsEnabled = ApplyTriageButton.IsEnabled = false;
        var assistant = TriageAssistant.Resolve(_settings);
        StatusText.Text = assistant is null ? "Triaging…" : $"Asking {assistant.Name}…";

        try
        {
            // Off the UI thread: the assistant takes seconds, and starting a process
            // is not instant either.
            var result = await Task.Run(() => TriageAssistant.TriageAsync(issue, _settings, DateTime.UtcNow));

            _asked = (issue.Hash, issue.View, result);
            if (result.FromAssistant)
            {
                // Kept with the issue, so the answer is still there next week and an
                // MCP client reading the issue sees it too.
                var notes = McpServer.AppendNote(issue.Notes,
                    $"{result.Headline}: {string.Join(" ", result.Reasons)}", DateTime.UtcNow);
                _recorder.Store.SetNotes(issue.Hash, issue.View, notes);
                issue.Notes = notes;
            }
            StatusText.Text = "Triage: " + result.Headline;
        }
        catch (Exception ex)
        {
            App.LogError(ex, "Triage");
            StatusText.Text = "Triage failed: " + ex.Message;
        }
        finally
        {
            _triaging = false;
            if (Selected is { } now) ShowTriage(now);
        }
    }

    private void ApplyTriage_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } issue) return;

        switch (TriageFor(issue).Verdict)
        {
            case TriageVerdict.FixNow:
                CopyToClipboard(IssueTriage.FixPrompt(issue, DateTime.UtcNow),
                    "Fix prompt copied — paste it to Copilot or Claude in the repository that writes this log");
                break;
            case TriageVerdict.FileIssue:
                CopyJira_Click(sender, e);
                break;
            case TriageVerdict.Ignore when !issue.Ignored:
                _recorder.Store.SetIgnored(issue.Hash, issue.View, true);
                Reload();
                break;
        }
    }

    private void CopyMcpSetup_Click(object sender, RoutedEventArgs e) =>
        CopyToClipboard(McpServer.ClientConfiguration(Environment.ProcessPath ?? "LogLens.exe"),
            "MCP setup copied — paste it into Copilot's or Claude's MCP configuration");

    // ---- actions -------------------------------------------------------------------

    private void CopyJira_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } issue) return;
        CopyToClipboard(JiraTemplate.Full(issue, _settings.JiraProjectKey), "Jira ticket copied");
    }

    private void CopyPlain_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } issue) return;
        CopyToClipboard(JiraTemplate.PlainText(issue), "Copied as plain text");
    }

    private void CopyToClipboard(string text, string done)
    {
        try
        {
            Clipboard.SetText(text);
            StatusText.Text = done;
        }
        catch (Exception ex)
        {
            // Another process can hold the clipboard open.
            StatusText.Text = "Copy failed: " + ex.Message;
        }
    }

    private void CreateInJira_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } issue) return;

        var url = JiraTemplate.CreateUrl(issue, _settings.JiraBaseUrl, _settings.JiraProjectKey);
        if (url is null)
        {
            MessageBox.Show(
                "Set your Jira URL in Tools ▸ Settings first, for example:\n\n" +
                "    https://yourcompany.atlassian.net",
                "LogLens", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // The description is too long for a URL, so put it on the clipboard ready to paste.
        CopyToClipboard(JiraTemplate.Description(issue), "Description copied — paste it into the Jira form");
        OpenUrl(url);
    }

    private void OpenJira_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } issue) return;

        var url = JiraTemplate.BrowseUrl(_settings.JiraBaseUrl, JiraKeyBox.Text);
        if (url is null)
        {
            MessageBox.Show("Record a Jira key, and set your Jira URL in Tools ▸ Settings.",
                "LogLens", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        OpenUrl(url);
    }

    private static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex)
        {
            MessageBox.Show("Could not open the browser:\n\n" + ex.Message,
                "LogLens", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void JiraKey_LostFocus(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } issue) return;

        var key = JiraKeyBox.Text.Trim();
        if (key == (issue.JiraKey ?? "")) return;

        _recorder.Store.SetJiraKey(issue.Hash, issue.View, key.Length == 0 ? null : key);
        issue.JiraKey = key.Length == 0 ? null : key;
        Reload();
    }

    private void Ignore_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } issue) return;
        _recorder.Store.SetIgnored(issue.Hash, issue.View, !issue.Ignored);
        Reload();
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } issue) return;

        if (MessageBox.Show(
                $"Delete this issue and its history?\n\n{issue.Title}\n\n" +
                "It will reappear if the same problem is logged again.",
                "LogLens", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;

        _recorder.Store.Delete(issue.Hash, issue.View);
        Reload();
    }

    private void OpenDbFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dir = Path.GetDirectoryName(_recorder.Store.DatabasePath);
            if (dir is not null && Directory.Exists(dir))
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
        catch { /* not worth an error dialog */ }
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_rows.Count == 0) return;

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export issues",
            Filter = "CSV (*.csv)|*.csv",
            FileName = $"loglens-issues-{DateTime.Now:yyyyMMdd-HHmm}.csv"
        };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            var sb = new StringBuilder();
            sb.AppendLine("Severity,View,Count,FirstSeen,LastSeen,Title,Exception,Method,Files,JiraKey");

            foreach (var i in _rows)
            {
                sb.AppendLine(string.Join(",",
                    Csv(i.Severity.ToString()), Csv(i.View), Csv(i.Count.ToString()),
                    Csv(i.FirstSeenLocal.ToString("yyyy-MM-dd HH:mm:ss")),
                    Csv(i.LastSeenLocal.ToString("yyyy-MM-dd HH:mm:ss")),
                    Csv(i.Title), Csv(i.ExceptionType), Csv(i.FaultingMethod),
                    Csv(i.Sources), Csv(i.JiraKey)));
            }

            File.WriteAllText(dlg.FileName, sb.ToString(), Encoding.UTF8);
            StatusText.Text = "Exported " + dlg.FileName;
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "LogLens", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static string Csv(string? value)
    {
        var s = value ?? "";
        return s.Contains(',') || s.Contains('"') || s.Contains('\n')
            ? "\"" + s.Replace("\"", "\"\"") + "\""
            : s;
    }
}
