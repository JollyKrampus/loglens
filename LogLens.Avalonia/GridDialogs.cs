using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using LogLens.Models;
using LogLens.Services;

namespace LogLens.Avalonia;

/// <summary>Global highlight rules, edited on clones so Cancel really cancels.</summary>
public sealed class RulesWindow : Window
{
    private readonly List<HighlightRule> _rules;
    private readonly DataGrid _grid;

    public bool Accepted { get; private set; }
    public IReadOnlyList<HighlightRule> Result => _rules;

    public RulesWindow(IEnumerable<HighlightRule> globalRules)
    {
        Title = "Highlight rules";
        Width = 980;
        Height = 520;
        Background = Ui.Bg;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _rules = globalRules.Select(r => r.Clone()).ToList();

        _grid = new DataGrid
        {
            AutoGenerateColumns = false,
            CanUserReorderColumns = false,
            ItemsSource = new System.Collections.ObjectModel.ObservableCollection<HighlightRule>(_rules),
            Columns =
            {
                new DataGridCheckBoxColumn { Header = "On", Binding = new global::Avalonia.Data.Binding(nameof(HighlightRule.Enabled)) { Mode = global::Avalonia.Data.BindingMode.TwoWay } },
                new DataGridTextColumn { Header = "Name", Width = new DataGridLength(120), Binding = new global::Avalonia.Data.Binding(nameof(HighlightRule.Name)) { Mode = global::Avalonia.Data.BindingMode.TwoWay } },
                new DataGridTextColumn { Header = "Pattern", Width = new DataGridLength(1, DataGridLengthUnitType.Star), Binding = new global::Avalonia.Data.Binding(nameof(HighlightRule.Pattern)) { Mode = global::Avalonia.Data.BindingMode.TwoWay } },
                new DataGridCheckBoxColumn { Header = ".*", Binding = new global::Avalonia.Data.Binding(nameof(HighlightRule.IsRegex)) { Mode = global::Avalonia.Data.BindingMode.TwoWay } },
                new DataGridCheckBoxColumn { Header = "B", Binding = new global::Avalonia.Data.Binding(nameof(HighlightRule.Bold)) { Mode = global::Avalonia.Data.BindingMode.TwoWay } },
                new DataGridTextColumn { Header = "Text (hex)", Width = new DataGridLength(100), Binding = new global::Avalonia.Data.Binding(nameof(HighlightRule.Foreground)) { Mode = global::Avalonia.Data.BindingMode.TwoWay } },
                new DataGridTextColumn { Header = "Back (hex)", Width = new DataGridLength(100), Binding = new global::Avalonia.Data.Binding(nameof(HighlightRule.Background)) { Mode = global::Avalonia.Data.BindingMode.TwoWay } },
            }
        };

        var add = new Button { Content = "Add rule" };
        add.Click += (_, __) =>
        {
            var r = new HighlightRule { Name = "New rule", Pattern = "" };
            _rules.Add(r);
            ((System.Collections.ObjectModel.ObservableCollection<HighlightRule>)_grid.ItemsSource!).Add(r);
        };

        var remove = new Button { Content = "Delete selected" };
        remove.Click += (_, __) =>
        {
            if (_grid.SelectedItem is HighlightRule r)
            {
                _rules.Remove(r);
                ((System.Collections.ObjectModel.ObservableCollection<HighlightRule>)_grid.ItemsSource!).Remove(r);
            }
        };

        var ok = new Button { Content = "OK", IsDefault = true, MinWidth = 80 };
        ok.Click += (_, __) => { Accepted = true; Close(); };
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 80 };
        cancel.Click += (_, __) => Close();

        // Preset loading, same registry the WPF app uses — replaces the whole list.
        var presets = new ComboBox
        {
            PlaceholderText = "Load preset…",
            MinWidth = 220,
            ItemsSource = RulePresets.All.Select(p => p.Name).ToList(),
        };
        presets.SelectionChanged += (_, __) =>
        {
            if (presets.SelectedItem is not string name) return;
            var preset = RulePresets.All.FirstOrDefault(p => p.Name == name);
            if (preset is null) return;

            _rules.Clear();
            _rules.AddRange(preset.Build());

            var items = (System.Collections.ObjectModel.ObservableCollection<HighlightRule>)_grid.ItemsSource!;
            items.Clear();
            foreach (var r in _rules) items.Add(r);
        };

        var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 8, 0, 0) };
        tools.Children.Add(add);
        tools.Children.Add(remove);
        tools.Children.Add(presets);
        tools.Children.Add(new TextBlock
        {
            Text = "First match wins — keep FATAL above ERROR.",
            Foreground = Ui.Dim,
            VerticalAlignment = VerticalAlignment.Center
        });

        var root = new DockPanel { Margin = new Thickness(14) };
        var buttons = Ui.Buttons(cancel, ok);
        DockPanel.SetDock(buttons, Dock.Bottom);
        DockPanel.SetDock(tools, Dock.Bottom);
        root.Children.Add(buttons);
        root.Children.Add(tools);
        root.Children.Add(_grid);

        Content = root;
    }
}

/// <summary>The per-view issue database, read-only browsing plus the Jira copy.</summary>
public sealed class IssuesWindow : Window
{
    public IssuesWindow(IssueRecorder recorder, AppSettings settings)
    {
        Title = "Issues";
        Width = 1050;
        Height = 560;
        Background = Ui.Bg;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        recorder.Flush();

        var grid = new DataGrid
        {
            AutoGenerateColumns = false,
            IsReadOnly = true,
            Columns =
            {
                new DataGridTextColumn { Header = "Sev", Binding = new global::Avalonia.Data.Binding(nameof(LogIssue.Severity)) },
                new DataGridTextColumn { Header = "View", Binding = new global::Avalonia.Data.Binding(nameof(LogIssue.View)) },
                new DataGridTextColumn { Header = "Application", Binding = new global::Avalonia.Data.Binding(nameof(LogIssue.Sources)) },
                new DataGridTextColumn { Header = "Count", Binding = new global::Avalonia.Data.Binding(nameof(LogIssue.Count)) },
                new DataGridTextColumn { Header = "Title", Width = new DataGridLength(1, DataGridLengthUnitType.Star), Binding = new global::Avalonia.Data.Binding(nameof(LogIssue.Title)) },
                new DataGridTextColumn { Header = "Last seen", Binding = new global::Avalonia.Data.Binding(nameof(LogIssue.LastSeenLocal)) },
                new DataGridTextColumn { Header = "Jira", Binding = new global::Avalonia.Data.Binding(nameof(LogIssue.JiraKey)) },
            }
        };

        // Same application filter as the WPF window: each source file's tab name, with
        // how many distinct issues it holds. Item 0 (null) is "all applications".
        var tallies = recorder.Store.CountsBySource();
        var sourceIds = new List<string?> { null };
        var labels = new List<string> { "(all applications)" };
        foreach (var t in tallies)
        {
            sourceIds.Add(t.Source);
            labels.Add($"{t.Source} ({t.Issues:N0})");
        }

        var sourceFilter = new ComboBox { ItemsSource = labels, SelectedIndex = 0, MinWidth = 220 };
        void Load() => grid.ItemsSource = recorder.Store.Query(
            limit: 2000, source: sourceIds[Math.Max(0, sourceFilter.SelectedIndex)]);
        sourceFilter.SelectionChanged += (_, __) => Load();
        Load();

        var filterBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Margin = new Thickness(0, 0, 0, 10),
            Children =
            {
                new TextBlock { Text = "Application", Foreground = Ui.Dim, VerticalAlignment = VerticalAlignment.Center },
                sourceFilter
            }
        };

        var copy = new Button { Content = "Copy Jira ticket" };
        copy.Click += async (_, __) =>
        {
            if (grid.SelectedItem is LogIssue issue && Clipboard is { } cb)
                await cb.SetTextAsync(JiraTemplate.Full(issue, settings.JiraProjectKey));
        };

        var close = new Button { Content = "Close", IsCancel = true, MinWidth = 80 };
        close.Click += (_, __) => Close();

        var root = new DockPanel { Margin = new Thickness(14) };
        var buttons = Ui.Buttons(copy, close);
        DockPanel.SetDock(buttons, Dock.Bottom);
        DockPanel.SetDock(filterBar, Dock.Top);
        root.Children.Add(buttons);
        root.Children.Add(filterBar);
        root.Children.Add(grid);

        Content = root;
    }
}

/// <summary>
/// One log's archived files, and a search across them. The lists, the status lines
/// and every decision belong to Core's <see cref="LogLens.ViewModels.ArchiveBrowserVm"/>,
/// the same one the WPF window binds; this is only the chrome.
///
/// Shown non-modally, so a hit can be opened and read in the main window with the
/// results still beside it.
/// </summary>
public sealed class ArchivesWindow : Window
{
    private readonly LogLens.ViewModels.ArchiveBrowserVm _vm;
    private readonly DataGrid _files;
    private readonly DataGrid _hits;

    public ArchivesWindow(LogLens.ViewModels.ArchiveBrowserVm vm)
    {
        _vm = vm;
        DataContext = vm;
        Title = vm.Title;
        Width = 1100;
        Height = 620;
        MinWidth = 720;
        MinHeight = 360;
        Background = Ui.Bg;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        static global::Avalonia.Data.Binding One(string path)
            => new(path) { Mode = global::Avalonia.Data.BindingMode.OneWay };
        static global::Avalonia.Data.Binding Two(string path)
            => new(path) { Mode = global::Avalonia.Data.BindingMode.TwoWay };

        // ---- archive location ---------------------------------------------------

        var location = new TextBox
        {
            Text = vm.ArchivePath,
            Watermark = "Automatic — numbered files beside the log, and its sub-folders",
        };
        ToolTip.SetTip(location,
            "Leave blank to find archives automatically. Otherwise a folder, or a path whose file name "
            + "may contain * or ? (for example archive/app.*.log). Relative paths start at the log's folder.");
        var apply = new Button { Content = "Refresh" };
        void ApplyLocation()
        {
            if (location.Text?.Trim() != vm.ArchivePath) vm.ArchivePath = location.Text ?? "";
            else vm.Refresh();
        }
        apply.Click += (_, __) => ApplyLocation();
        location.KeyDown += (_, e) => { if (e.Key == global::Avalonia.Input.Key.Enter) { ApplyLocation(); e.Handled = true; } };

        var top = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var locationLabel = new TextBlock
        {
            Text = "Archive location", Foreground = Ui.Dim,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0)
        };
        DockPanel.SetDock(locationLabel, Dock.Left);
        DockPanel.SetDock(apply, Dock.Right);
        apply.Margin = new Thickness(6, 0, 0, 0);
        top.Children.Add(locationLabel);
        top.Children.Add(apply);
        top.Children.Add(location);

        // ---- files ----------------------------------------------------------------

        _files = new DataGrid
        {
            AutoGenerateColumns = false,
            IsReadOnly = true,
            CanUserReorderColumns = false,
            SelectionMode = DataGridSelectionMode.Extended,
            RowHeight = 26,
            ItemsSource = vm.Files,
            Columns =
            {
                new DataGridTextColumn { Header = "Archive", Width = new DataGridLength(1, DataGridLengthUnitType.Star), MinWidth = 190, Binding = One(nameof(ArchiveFile.Name)) },
                new DataGridTextColumn { Header = "Size", Binding = One(nameof(ArchiveFile.SizeText)) },
                new DataGridTextColumn { Header = "Modified", Binding = new global::Avalonia.Data.Binding(nameof(ArchiveFile.LastWriteTime)) { Mode = global::Avalonia.Data.BindingMode.OneWay, StringFormat = "{0:yyyy-MM-dd HH:mm}" } },
            }
        };
        _files.DoubleTapped += (_, __) => OpenSelectedFile();

        var open = new Button { Content = "Open selected" };
        open.Click += (_, __) => OpenSelectedFile();

        var listStatus = new TextBlock { Foreground = Ui.Dim, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        listStatus.Bind(TextBlock.TextProperty, One(nameof(vm.ListStatus)));

        var left = new DockPanel();
        var leftBottom = new DockPanel();
        DockPanel.SetDock(leftBottom, Dock.Bottom);
        DockPanel.SetDock(open, Dock.Right);
        open.Margin = new Thickness(8, 6, 0, 0);
        leftBottom.Children.Add(open);
        leftBottom.Children.Add(listStatus);
        left.Children.Add(leftBottom);
        left.Children.Add(_files);

        // ---- search ---------------------------------------------------------------

        var term = new TextBox { Watermark = "Search every archive in the list (or only the selected ones)" };
        term.Bind(TextBox.TextProperty, Two(nameof(vm.Term)));
        var regex = new ToggleButton { Content = ".*", Padding = new Thickness(6, 3), Margin = new Thickness(4, 0, 0, 0) };
        regex.Bind(ToggleButton.IsCheckedProperty, Two(nameof(vm.IsRegex)));
        ToolTip.SetTip(regex, "Regular expression");
        var matchCase = new ToggleButton { Content = "Aa", Padding = new Thickness(6, 3), Margin = new Thickness(3, 0, 0, 0) };
        matchCase.Bind(ToggleButton.IsCheckedProperty, Two(nameof(vm.MatchCase)));
        ToolTip.SetTip(matchCase, "Match case");

        var go = new Button { Content = "Search", MinWidth = 80, Margin = new Thickness(6, 0, 0, 0) };
        void Go()
        {
            if (vm.IsSearching) { vm.CancelSearch(); return; }
            var picked = _files.SelectedItems.OfType<ArchiveFile>().ToList();
            // One selected row is where the cursor happens to be, not a choice to narrow.
            vm.Search(picked.Count > 1 ? picked : null);
        }
        go.Click += (_, __) => Go();
        term.KeyDown += (_, e) => { if (e.Key == global::Avalonia.Input.Key.Enter) { Go(); e.Handled = true; } };
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(vm.IsSearching)) go.Content = vm.IsSearching ? "Cancel" : "Search";
        };

        var searchRow = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        foreach (var c in new Control[] { go, matchCase, regex })
        {
            DockPanel.SetDock(c, Dock.Right);
            searchRow.Children.Add(c);
        }
        searchRow.Children.Add(term);
        DockPanel.SetDock(searchRow, Dock.Top);

        _hits = new DataGrid
        {
            AutoGenerateColumns = false,
            IsReadOnly = true,
            CanUserReorderColumns = false,
            RowHeight = 24,
            ItemsSource = vm.Hits,
            FontFamily = new FontFamily("Cascadia Mono,Consolas,Menlo,DejaVu Sans Mono,monospace"),
            FontSize = 12,
            Columns =
            {
                new DataGridTextColumn { Header = "Archive", Width = new DataGridLength(190), Binding = One(nameof(ArchiveHit.FileName)) },
                new DataGridTextColumn { Header = "Line", Binding = new global::Avalonia.Data.Binding(nameof(ArchiveHit.LineNumber)) { Mode = global::Avalonia.Data.BindingMode.OneWay, StringFormat = "{0:N0}" } },
                new DataGridTextColumn { Header = "Text", Width = new DataGridLength(1, DataGridLengthUnitType.Star), Binding = One(nameof(ArchiveHit.Text)) },
            }
        };
        _hits.DoubleTapped += (_, __) => { if (_hits.SelectedItem is ArchiveHit h) vm.Open(h); };

        var searchStatus = new TextBlock { Foreground = Ui.Dim, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        searchStatus.Bind(TextBlock.TextProperty, One(nameof(vm.SearchStatus)));
        DockPanel.SetDock(searchStatus, Dock.Bottom);

        var right = new DockPanel();
        right.Children.Add(searchRow);
        right.Children.Add(searchStatus);
        right.Children.Add(_hits);

        // ---- layout ---------------------------------------------------------------

        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("460,12,*") };
        Grid.SetColumn(left, 0);
        Grid.SetColumn(right, 2);
        body.Children.Add(left);
        body.Children.Add(right);

        var hint = new TextBlock
        {
            Foreground = Ui.Dim, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10),
            Text = "Archived files open as read-only tabs in the current view: double-click a file to open its end, "
                 + "or a search hit to open at that line. Archives are read only when you ask — never while tailing."
        };

        var root = new DockPanel { Margin = new Thickness(14) };
        DockPanel.SetDock(hint, Dock.Top);
        DockPanel.SetDock(top, Dock.Top);
        root.Children.Add(hint);
        root.Children.Add(top);
        root.Children.Add(body);
        Content = root;

        Opened += (_, __) => { vm.Refresh(); term.Focus(); };
        Closed += (_, __) => vm.Dispose();
    }

    private void OpenSelectedFile()
    {
        foreach (var f in _files.SelectedItems.OfType<ArchiveFile>().Take(8)) _vm.Open(f);
    }
}
