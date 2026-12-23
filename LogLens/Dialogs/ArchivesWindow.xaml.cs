using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using LogLens.Services;
using LogLens.ViewModels;

namespace LogLens.Dialogs;

/// <summary>
/// One log's archived files, and a search across them. Everything that decides
/// anything is Core's <see cref="ArchiveBrowserVm"/>, shared with the macOS app;
/// this is the grid, the text box and the double-clicks.
///
/// Shown non-modally (owned by the main window), so a hit can be opened and read
/// behind it with the result list still on screen.
/// </summary>
public partial class ArchivesWindow : Window
{
    private readonly ArchiveBrowserVm _vm;

    public ArchivesWindow(ArchiveBrowserVm vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;

        LocationBox.Text = vm.ArchivePath;
        vm.PropertyChanged += OnVmChanged;

        Loaded += (_, __) => { vm.Refresh(); TermBox.Focus(); };
        Closed += (_, __) =>
        {
            vm.PropertyChanged -= OnVmChanged;
            vm.Dispose();
        };
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ArchiveBrowserVm.IsSearching))
            SearchButton.Content = _vm.IsSearching ? "Cancel" : "Search";
    }

    // ---- location ----------------------------------------------------------------

    private void ApplyLocation()
    {
        var typed = LocationBox.Text.Trim();
        // Setting the property re-lists by itself; an unchanged box is a plain refresh.
        if (typed != _vm.ArchivePath) _vm.ArchivePath = typed;
        else _vm.Refresh();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => ApplyLocation();

    private void LocationBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        ApplyLocation();
        e.Handled = true;
    }

    // ---- files -------------------------------------------------------------------

    private void OpenSelectedFiles()
    {
        // Capped: a slip of Ctrl+A must not open four hundred tabs.
        foreach (var f in FileGrid.SelectedItems.OfType<ArchiveFile>().Take(8).ToList()) _vm.Open(f);
    }

    private void OpenFile_Click(object sender, RoutedEventArgs e) => OpenSelectedFiles();
    private void FileGrid_DoubleClick(object sender, MouseButtonEventArgs e) => OpenSelectedFiles();

    // ---- search ------------------------------------------------------------------

    private void SearchOrCancel()
    {
        if (_vm.IsSearching) { _vm.CancelSearch(); return; }

        // One selected row is just where the cursor is, not a decision to narrow
        // the search; two or more is.
        var picked = FileGrid.SelectedItems.OfType<ArchiveFile>().ToList();
        _vm.Search(picked.Count > 1 ? picked : null);
    }

    private void Search_Click(object sender, RoutedEventArgs e) => SearchOrCancel();

    private void TermBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        SearchOrCancel();
        e.Handled = true;
    }

    private void OpenSelectedHit()
    {
        if (HitGrid.SelectedItem is ArchiveHit hit) _vm.Open(hit);
    }

    private void HitGrid_DoubleClick(object sender, MouseButtonEventArgs e) => OpenSelectedHit();

    private void HitGrid_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        OpenSelectedHit();
        e.Handled = true;
    }
}
