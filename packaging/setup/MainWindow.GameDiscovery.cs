using System.Windows;
using System.Windows.Controls;

namespace LilithSetup;

public partial class MainWindow
{
    private bool _gameDiscoveryEnabled;
    private bool _discoveringGames;
    private bool _discoveryClosed;
    private bool _settingDiscoveredPath;
    private bool _settingDiscoveryChoices;
    private int _discoveryGeneration;
    private int _gamePathEditVersion;
    private string? _autoDiscoveredPath;

    private void InitializeGameDiscovery(bool enabled)
    {
        _gameDiscoveryEnabled = enabled && _release is not null;
        Closed += (_, _) => { _discoveryClosed = true; InvalidateGameDiscovery(); };
        if (_gameDiscoveryEnabled) Loaded += DiscoverGamesOnLoaded;
        UpdateGameDiscoveryControls();
    }

    private async void DiscoverGamesOnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= DiscoverGamesOnLoaded;
        if (_gameDiscoveryEnabled) await DiscoverGamesAsync(GameDiscovery.FindInstalledGames);
    }

    private async void DiscoverGames_Click(object sender, RoutedEventArgs e)
    {
        if (_gameDiscoveryEnabled) await DiscoverGamesAsync(GameDiscovery.FindInstalledGames);
    }

    // The provider boundary lets render fixtures use only their own candidate list.
    // It does not grant installation authority; normal install preflight still validates the folder.
    private async Task DiscoverGamesAsync(Func<IReadOnlyList<string>> findGames)
    {
        if (_release is null || _discoveringGames || _discoveryClosed || _uninstallMode
            || _operationCancellation is not null || _step > 1) return;
        var generation = ++_discoveryGeneration;
        var editVersion = _gamePathEditVersion;
        var canFill = string.IsNullOrWhiteSpace(GameFolderBox.Text)
            || string.Equals(GameFolderBox.Text, _autoDiscoveredPath, StringComparison.OrdinalIgnoreCase);
        _discoveringGames = true;
        GameDiscoveryStatus.Text = _text["DetectingGames"];
        GameDiscoveryStatus.Visibility = Visibility.Visible;
        UpdateGameDiscoveryControls();
        try
        {
            IReadOnlyList<string> candidates;
            try { candidates = await Task.Run(findGames); }
            catch { candidates = []; }
            if (_discoveryClosed || generation != _discoveryGeneration || _uninstallMode
                || _operationCancellation is not null || _step > 1) return;
            if (editVersion != _gamePathEditVersion)
            {
                GameDiscoveryStatus.Text = _text["DiscoveryKept"];
                return;
            }
            ApplyDiscoveredGames(candidates, canFill);
        }
        finally
        {
            _discoveringGames = false;
            if (!_discoveryClosed) UpdateGameDiscoveryControls();
        }
    }

    private void ApplyDiscoveredGames(IReadOnlyList<string> candidates, bool canFill)
    {
        _settingDiscoveryChoices = true;
        try
        {
            GameCandidates.ItemsSource = candidates;
            GameCandidates.SelectedIndex = -1;
            GameCandidates.Visibility = candidates.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        }
        finally { _settingDiscoveryChoices = false; }
        if (candidates.Count == 1 && canFill)
        {
            SetDiscoveredPath(candidates[0]);
            GameDiscoveryStatus.Text = _text["DiscoveryOne"];
        }
        else
        {
            // An earlier automatic result is not a choice among multiple installations.
            if (canFill && _autoDiscoveredPath is not null) SetDiscoveredPath(null);
            GameDiscoveryStatus.Text = _text[candidates.Count > 1 ? "DiscoveryMany"
                : candidates.Count == 0 ? "DiscoveryNone" : "DiscoveryKept"];
        }
        GameDiscoveryStatus.Visibility = Visibility.Visible;
    }

    private void SetDiscoveredPath(string? path)
    {
        _settingDiscoveredPath = true;
        try { GameFolderBox.Text = path ?? ""; _autoDiscoveredPath = path; }
        finally { _settingDiscoveredPath = false; }
    }

    private void GameCandidate_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_settingDiscoveryChoices || _discoveringGames || _uninstallMode
            || _operationCancellation is not null || _step > 1) return;
        if (GameCandidates.SelectedItem is string selected) GameFolderBox.Text = selected;
    }

    private void GameDiscoveryPathChanged()
    {
        if (_settingDiscoveredPath) return;
        _gamePathEditVersion++;
        _autoDiscoveredPath = null;
        if (GameCandidates is not null && !string.Equals(GameCandidates.SelectedItem as string,
                GameFolderBox.Text, StringComparison.OrdinalIgnoreCase))
        {
            _settingDiscoveryChoices = true;
            try { GameCandidates.SelectedIndex = -1; }
            finally { _settingDiscoveryChoices = false; }
        }
    }

    private void InvalidateGameDiscovery()
    {
        _discoveryGeneration++;
        if (_discoveringGames && GameDiscoveryStatus is not null)
            GameDiscoveryStatus.Visibility = Visibility.Collapsed;
    }

    private void UpdateGameDiscoveryControls()
    {
        if (DiscoverGamesButton is null || GameCandidates is null) return;
        var available = _release is not null && !_uninstallMode && !_discoveryClosed
            && _operationCancellation is null && _step < 2 && !_discoveringGames;
        DiscoverGamesButton.IsEnabled = available && _gameDiscoveryEnabled;
        DiscoverGamesButton.Content = _text[_discoveringGames ? "DetectingGames" : "DetectGames"];
        GameCandidates.IsEnabled = available;
    }
}
