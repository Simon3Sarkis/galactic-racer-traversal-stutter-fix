using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using GlidepathManager.Models;
using GlidepathManager.Services;
using Microsoft.Win32;

namespace GlidepathManager;

public partial class MainWindow : Window, INotifyPropertyChanged
{
    private readonly AppPaths _paths = new();
    private readonly GameDiscoveryService _discovery;
    private readonly IniService _ini;
    private readonly PrecompileService _precompile;
    private readonly AppSettingsService _settings;
    private readonly CoverService _covers;
    private readonly UpdateService _updates;
    private ReleaseInfo? _release;
    private bool _scanning;

    private RegistryRoot _registry = new();
    private HardwareInfo _hw = new();
    private Dictionary<string, WarmRecord> _warm = new(StringComparer.OrdinalIgnoreCase);
    private List<GameEntry> _games = new();
    private GameEntry? _game;
    private List<SettingRow> _rows = new();
    private CancellationTokenSource? _prepareCts;
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(5) };

    public event PropertyChangedEventHandler? PropertyChanged;
    void OnChanged([CallerMemberName] string? p = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(p));

    double _cardWidth = 180, _coverHeight = 258;
    public double CardWidth { get => _cardWidth; set { _cardWidth = value; OnChanged(); } }
    public double CoverHeight { get => _coverHeight; set { _coverHeight = value; OnChanged(); } }

    public MainWindow()
    {
        InitializeComponent();
        DataContext = this;
        _settings = ((App)Application.Current).Settings;
        _discovery = new GameDiscoveryService(_paths);
        _ini = new IniService(_paths);
        _precompile = new PrecompileService(_paths);
        _covers = new CoverService(_paths, () => _settings.Current.SteamGridDbKey);
        _updates = new UpdateService(_paths);
        foreach (var chip in new[] { FilterDx12, FilterInstalled, FilterAll, FilterHidden })
            chip.IsChecked = (string)chip.Tag == _settings.Current.LibraryFilter;
        if (FilterBar.Children.OfType<RadioButton>().All(c => c.IsChecked != true)) FilterDx12.IsChecked = true;
        ChkAdvanced.IsChecked = _settings.Current.ShowAdvanced;
        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); Toast.Visibility = Visibility.Collapsed; };
        Loaded += async (_, _) => await StartAsync();
        Closing += MainWindow_Closing;
    }

    // ------------------------------------------------------------------ startup / library

    async Task StartAsync()
    {
        _registry = _discovery.LoadRegistry();
        _warm = _precompile.LoadWarmRecords();
        _hw = await HardwareService.DetectAsync(_paths.PrecompileExe);
        TxtHardware.Text = HardwareLine();
        await RescanAsync();

        string[] args = Environment.GetCommandLineArgs();
        int u = Array.IndexOf(args, "--updated-from");
        if (u >= 0)
        {
            int older = _games.Count(g => g.Install == InstallState.UpdateAvailable);
            if (older == 0) ShowToast($"Updated to Glidepath {UpdateService.CurrentVersion}.");
            else
            {
                // stays up until dismissed: the games still run the older Glidepath
                _release = null;
                TxtUpdateTitle.Text = $"Updated to Glidepath {UpdateService.CurrentVersion}";
                TxtUpdateBody.Text = $"{older} {(older == 1 ? "game still uses" : "games still use")} the older version. Update {(older == 1 ? "it" : "them")} now; your settings in each game are kept.";
                BtnUpdateNow.Content = older == 1 ? "Update 1 game" : $"Update {older} games";
                BtnUpdateNow.IsEnabled = BtnUpdateLater.IsEnabled = true;
                ProgUpdate.Visibility = Visibility.Collapsed;
                UpdateBanner.Visibility = Visibility.Visible;
            }
        }
        else if (_settings.Current.CheckForUpdates)
            await CheckForUpdateAsync(quiet: true);
    }

    string HardwareLine()
    {
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(_hw.GpuName))
            parts.Add($"{_hw.GpuName}" + (_hw.VramMB > 0 ? $" ({_hw.VramMB / 1024.0:F0} GB)" : "") +
                      (_hw.DriverVersion != "unknown" ? $" · driver {_hw.DriverVersion}" : ""));
        parts.Add(_hw.IsDualCcdX3D ? $"{_hw.CpuName} (extra V-Cache on one die)" : _hw.CpuName);
        return string.Join("   ·   ", parts);
    }

    async Task RescanAsync()
    {
        TxtLibrarySub.Text = "Looking for games…";
        string? keep = _game?.Id;
        var extra = _settings.Current.ExtraLibraryFolders.ToList();
        _scanning = true;
        var scanProgress = new Progress<string>(t => TxtLibrarySub.Text = t);
        try { _games = await Task.Run(() => _discovery.DiscoverGames(_registry, _hw, _warm, extra, scanProgress)); }
        finally { _scanning = false; }
        var hidden = new HashSet<string>(_settings.Current.HiddenGames, StringComparer.OrdinalIgnoreCase);
        foreach (var g in _games) g.IsHidden = hidden.Contains(g.Id);
        ApplyFilter();
        RefreshLibraryHeader();
        GridBatch.ItemsSource = null;
        var withShaders = _games.Where(g => g.HasPipelinesFile).ToList();
        foreach (var g in withShaders) g.SelectedForBatch = g.NeedsRebake;
        GridBatch.ItemsSource = withShaders;
        TxtBatchEmpty.Visibility = withShaders.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (keep != null && GamePage.Visibility == Visibility.Visible)
        {
            var again = _games.FirstOrDefault(g => g.Id == keep);
            if (again != null) ShowGame(again, askToSave: false);
        }
        foreach (var g in _games) _ = _covers.LoadAsync(g);
    }

    void RefreshLibraryHeader()
    {
        int installed = _games.Count(g => g.IsInstalled);
        int updates = _games.Count(g => g.Install == InstallState.UpdateAvailable);
        int dx12 = _games.Count(g => !g.IsHidden && (g.IsDx12 || g.IsInstalled || g.HasProfile));
        TxtLibrarySub.Text = _games.Count == 0 ? "No games found."
            : $"{_games.Count} {(_games.Count == 1 ? "game" : "games")} found · {dx12} use DirectX 12 · Glidepath installed in {installed}";
        FilterDx12.Content = $"DirectX 12 ({dx12})";
        FilterInstalled.Content = $"Glidepath installed ({_games.Count(g => g.IsInstalled && !g.IsHidden)})";
        FilterAll.Content = $"All games ({_games.Count(g => !g.IsHidden)})";
        int hiddenCount = _games.Count(g => g.IsHidden);
        FilterHidden.Content = $"Hidden ({hiddenCount})";
        FilterHidden.Visibility = hiddenCount > 0 || FilterHidden.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        BtnUpdateAll.Visibility = updates > 0 ? Visibility.Visible : Visibility.Collapsed;
        TxtUpdateAll.Text = updates == 1 ? "Update 1 game" : $"Update {updates} games";
        EmptyLibrary.Visibility = _games.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void ApplyFilter()
    {
        string q = TxtSearch.Text.Trim();
        SearchHint.Visibility = q.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        string filter = FilterBar.Children.OfType<RadioButton>().FirstOrDefault(c => c.IsChecked == true)?.Tag as string ?? "dx12";
        IEnumerable<GameEntry> shown = filter switch
        {
            "hidden" => _games.Where(g => g.IsHidden),
            "installed" => _games.Where(g => !g.IsHidden && g.IsInstalled),
            "all" => _games.Where(g => !g.IsHidden),
            _ => _games.Where(g => !g.IsHidden && (g.IsDx12 || g.IsInstalled || g.HasProfile)),
        };
        // ready-made setups and installed games first, then the rest by name
        shown = shown.OrderByDescending(g => g.IsInstalled || g.HasProfile).ThenBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase);
        var list = q.Length == 0 ? shown.ToList()
            : shown.Where(g => g.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase) ||
                               g.EngineText.Contains(q, StringComparison.CurrentCultureIgnoreCase) ||
                               g.Store.Contains(q, StringComparison.CurrentCultureIgnoreCase)).ToList();
        GameGrid.ItemsSource = list;
        if (_games.Count > 0 && list.Count == 0)
        {
            EmptyLibrary.Visibility = Visibility.Visible;
            TxtEmptyTitle.Text = $"No games match “{q}”";
        }
        else
        {
            EmptyLibrary.Visibility = !_scanning && list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            TxtEmptyTitle.Text = _games.Count == 0 ? "No games found" : "No games in this list";
        }
    }

    void TxtSearch_TextChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    void Filter_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || sender is not RadioButton { Tag: string tag }) return;
        _settings.Current.LibraryFilter = tag;
        try { _settings.Save(); } catch { }
        ApplyFilter();
        RefreshLibraryHeader();
    }

    void CardMenuHide_Click(object sender, RoutedEventArgs e)
    {
        if (Tagged(sender) is not { } g) return;
        g.IsHidden = !g.IsHidden;
        _settings.Current.HiddenGames.RemoveAll(id => string.Equals(id, g.Id, StringComparison.OrdinalIgnoreCase));
        if (g.IsHidden) _settings.Current.HiddenGames.Add(g.Id);
        try { _settings.Save(); } catch { }
        ApplyFilter();
        RefreshLibraryHeader();
        ShowToast(g.IsHidden ? $"{g.Name} hidden. Find it under “Hidden”." : $"{g.Name} is back in the library.");
    }
    async void Rescan_Click(object sender, RoutedEventArgs e) { await RescanAsync(); ShowToast("Looked for games again."); }

    // ------------------------------------------------------------------ navigation

    enum Page { Library, Game, Shaders }

    void ShowPage(Page p)
    {
        LibraryPage.Visibility = p == Page.Library ? Visibility.Visible : Visibility.Collapsed;
        GamePage.Visibility = p == Page.Game ? Visibility.Visible : Visibility.Collapsed;
        ShadersPage.Visibility = p == Page.Shaders ? Visibility.Visible : Visibility.Collapsed;
        BtnBack.Visibility = p == Page.Game ? Visibility.Visible : Visibility.Collapsed;
        TxtSearch.Parent.SetValue(VisibilityProperty, p == Page.Library ? Visibility.Visible : Visibility.Hidden);
        Title = p == Page.Game && _game != null ? $"{_game.Name} – Glidepath" : "Glidepath";
        UpdateLayoutForSize();
    }

    void NavLibrary_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        if (GamePage.Visibility == Visibility.Visible && !ConfirmLeave()) { NavShaders.IsChecked = false; return; }
        ShowPage(Page.Library);
    }

    void NavShaders_Checked(object sender, RoutedEventArgs e)
    {
        if (GamePage.Visibility == Visibility.Visible && !ConfirmLeave()) { NavLibrary.IsChecked = true; return; }
        ShowPage(Page.Shaders);
    }

    void Back_Click(object sender, RoutedEventArgs e)
    {
        if (!ConfirmLeave()) return;
        NavLibrary.IsChecked = true;
        ShowPage(Page.Library);
    }

    void GameCard_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is GameEntry g) ShowGame(g, askToSave: true);
    }

    /// <summary>Unsaved changes: ask. False = stay where we are.</summary>
    bool ConfirmLeave()
    {
        if (!_rows.Any(r => r.IsDirty)) return true;
        var answer = MessageBox.Show(this, $"Save your changes to {_game?.Name}'s settings?", "Unsaved changes",
                                     MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (answer == MessageBoxResult.Cancel) return false;
        if (answer == MessageBoxResult.Yes) return SaveSettings();
        foreach (var r in _rows) r.Value = r.Original;
        return true;
    }

    void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (!ConfirmLeave()) e.Cancel = true;
        else _prepareCts?.Cancel();
    }

    // ------------------------------------------------------------------ game page

    void ShowGame(GameEntry g, bool askToSave)
    {
        if (askToSave && _game != g && !ConfirmLeave()) return;
        _game = g;
        _discovery.RefreshGameStatus(g, _hw, _warm);

        TxtGameTitle.Text = g.Name;
        TxtGameSub.Text = $"{g.CardSubText}   ·   {g.StatusLong}";
        HeroInitials.Text = g.Initials;
        UpdateArt();
        g.PropertyChanged -= Game_PropertyChanged;
        g.PropertyChanged += Game_PropertyChanged;

        TxtInstall.Text = g.Install switch
        {
            InstallState.NotInstalled => "Install Glidepath",
            InstallState.UpdateAvailable => $"Update to v{g.LatestVersion}",
            _ => "Reinstall",
        };
        IcoInstall.Text = g.Install == InstallState.UpToDate ? "" : "";
        BtnInstall.ToolTip = g.Install switch
        {
            InstallState.NotInstalled => $"Copies Glidepath ({g.ProxyDll}) and its settings into the game's folder.",
            InstallState.UpdateAvailable => "Replaces the Glidepath DLL with the newest one. Your settings are kept.",
            _ => "Copies the Glidepath DLL again. Your settings are kept.",
        };
        MenuUninstall.IsEnabled = g.IsInstalled;
        MenuRemoveGame.Visibility = g.IsCustom ? Visibility.Visible : Visibility.Collapsed;
        ConflictList.ItemsSource = Warnings(g);
        NotInstalledNote.Visibility = g.IsInstalled ? Visibility.Collapsed : Visibility.Visible;

        var setups = g.Spec?.Variants.Count > 0
            ? g.Spec.Variants.ToList()
            : new List<ProfileVariant>
            {
                new() { Label = "Unreal Engine game (general)", File = "Generic-UE5.ini" },
                new() { Label = "Other DirectX 12 game (general)", File = "Generic-DX12.ini" },
            };
        CmbSetup.ItemsSource = setups;
        CmbSetup.SelectedIndex = g.Spec?.Variants.Count > 0 || g.Engine.StartsWith("UE") ? 0 : 1;

        LoadSettings();
        RefreshSession();
        RefreshShaderTab();
        FillDetails();

        if (GamePage.Visibility != Visibility.Visible) GameTabs.SelectedIndex = 0;
        GameScroll.ScrollToTop();
        NavLibrary.IsChecked = true;
        ShowPage(Page.Game);
    }

    static List<string> Warnings(GameEntry g)
    {
        var list = new List<string>();
        if (!g.CanUseGlidepath)
            list.Add($"This game uses {g.ApiText}, not DirectX 12. Glidepath only works in DirectX 12 games, so it won't do anything here.");
        else if (g.Api == "D3D11or12")
            list.Add("This game can run in DirectX 11 or 12. Glidepath only works when the game runs in DirectX 12 (check the game's graphics settings or launch options).");
        if (g.HasAntiCheat)
            list.Add($"This game uses {g.AntiCheat}. Anti-cheat may stop Glidepath from loading, and adding files to an online game can get your account banned. Only use it where the game allows mods, such as offline modes.");
        if (g.IsScanned && !g.ProxyImported)
            list.Add($"This game's program doesn't load winmm.dll or version.dll, the two names Glidepath can use. It may never start Glidepath. Check for a glidepath.log in the game folder after playing.");
        if (g.IsScanned && g.CanUseGlidepath && !g.HasProfile)
            list.Add($"There's no ready-made setup for this game yet, so it gets the general {(g.Engine.StartsWith("UE") ? "Unreal Engine" : "DirectX 12")} setup. If it misbehaves, uninstall it from the ⋯ menu.");
        list.AddRange(g.Conflicts);
        return list;
    }

    void Game_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender == _game && (e.PropertyName == nameof(GameEntry.Cover) || e.PropertyName == nameof(GameEntry.Hero))) UpdateArt();
    }

    void UpdateArt()
    {
        if (_game == null) return;
        HeroCoverBrush.ImageSource = _game.Cover;
        HeroBrush.ImageSource = _game.Hero ?? _game.Cover;
        HeroArt.Effect = _game.Hero == null && _game.Cover != null ? new System.Windows.Media.Effects.BlurEffect { Radius = 40 } : null;
        HeroBrush.AlignmentY = _game.Hero != null ? AlignmentY.Top : AlignmentY.Center;
    }

    void FillDetails()
    {
        var g = _game!;
        DetailsGrid.Children.Clear();
        DetailsGrid.RowDefinitions.Clear();
        var rows = new List<(string, string)>
        {
            ("Game folder", g.BinDir),
            ("Game program", g.ExeName),
            ("Glidepath file", $"{g.ProxyDll} (the game loads it as a Windows DLL of that name)"),
            ("Engine", g.EngineText),
            ("Graphics", g.ApiText),
            ("Found in", string.IsNullOrEmpty(g.Store) ? (g.IsCustom ? "Added by you" : "Game folder") : g.Store),
            ("Anti-cheat", g.HasAntiCheat ? g.AntiCheat : "None found"),
            ("Installed version", string.IsNullOrEmpty(g.InstalledVersion) ? (g.IsInstalled ? "unknown" : "not installed") : "v" + g.InstalledVersion),
            ("Newest version", "v" + g.LatestVersion),
            ("Steam app ID", g.SteamAppId?.ToString() ?? "not a Steam game (or not found)"),
        };
        if (!string.IsNullOrEmpty(g.Spec?.Notes)) rows.Add(("Notes", g.Spec!.Notes));
        if (!string.IsNullOrEmpty(g.Spec?.GithubRepo)) rows.Add(("Project page", $"https://github.com/{g.Spec!.GithubRepo}"));
        for (int i = 0; i < rows.Count; i++)
        {
            DetailsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var label = new TextBlock { Text = rows[i].Item1, Style = (Style)FindResource("CaptionText"), Margin = new Thickness(0, 6, 16, 6) };
            var value = new TextBox
            {
                Text = rows[i].Item2, IsReadOnly = true, BorderThickness = new Thickness(0), Background = Brushes.Transparent,
                TextWrapping = TextWrapping.Wrap, Padding = new Thickness(0), Margin = new Thickness(0, 6, 0, 6), FontSize = 14,
            };
            value.SetResourceReference(ForegroundProperty, "TextFillColorPrimaryBrush");
            Grid.SetRow(label, i); Grid.SetRow(value, i); Grid.SetColumn(value, 1);
            DetailsGrid.Children.Add(label); DetailsGrid.Children.Add(value);
        }
    }

    // ------------------------------------------------------------------ settings editor

    void LoadSettings()
    {
        var g = _game!;
        string iniPath = IniService.IniPath(g);
        string source = File.Exists(iniPath) ? iniPath : _ini.TemplateFor(g, (CmbSetup.SelectedItem as ProfileVariant)?.File);
        var values = IniService.Read(source);
        foreach (var r in _rows) r.PropertyChanged -= Row_PropertyChanged;
        bool isUe = g.Engine.StartsWith("UE");
        _rows = SettingCatalog.All
            .Where(d => isUe || !d.Section.Equals("UE", StringComparison.OrdinalIgnoreCase))
            .Select(d => new SettingRow(d, values.TryGetValue($"{d.Section}:{d.Key}", out var v) ? v : null))
            .ToList();
        foreach (var r in _rows) r.PropertyChanged += Row_PropertyChanged;
        BuildSettingGroups();
        UpdateSaveBar();
    }

    void BuildSettingGroups()
    {
        bool adv = ChkAdvanced.IsChecked == true;
        SettingGroupView Make(string id)
        {
            var group = SettingCatalog.Groups.First(x => x.Id == id);
            var rows = _rows.Where(r => r.Def.Group == id && (adv || !r.Def.Advanced || r.IsDirty)).ToList();
            return new SettingGroupView(group, rows);
        }
        var left = new[] { Make(SettingCatalog.GMemory), Make(SettingCatalog.GPerf) }.Where(v => v.Rows.Count > 0).ToList();
        var right = new[] { Make(SettingCatalog.GShaders), Make(SettingCatalog.GTrouble) }.Where(v => v.Rows.Count > 0).ToList();
        SettingsLeft.ItemsSource = left;
        SettingsRight.ItemsSource = right;
    }

    void Advanced_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        _settings.Current.ShowAdvanced = ChkAdvanced.IsChecked == true;
        _settings.Save();
        if (_game != null) BuildSettingGroups();
    }

    void Row_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SettingRow.IsDirty) or nameof(SettingRow.NumberError)) UpdateSaveBar();
    }

    void UpdateSaveBar()
    {
        int dirty = _rows.Count(r => r.IsDirty);
        bool valid = _rows.All(r => r.IsValid);
        SaveBar.Visibility = dirty > 0 ? Visibility.Visible : Visibility.Collapsed;
        TxtSaveBar.Text = dirty == 1 ? "1 unsaved change" : $"{dirty} unsaved changes";
        bool liveOnly = _rows.Where(r => r.IsDirty).All(r => r.Def.LiveReload);
        TxtSaveBarSub.Text = !valid ? "Fix the highlighted value before saving."
            : _game?.IsInstalled != true ? "Saved into the game's folder; used once Glidepath is installed."
            : liveOnly ? "These apply right away, even while the game is running."
            : "Applies the next time you start the game.";
        BtnSave.IsEnabled = valid;
    }

    void Save_Click(object sender, RoutedEventArgs e) { if (SaveSettings()) ShowToast("Settings saved."); }

    bool SaveSettings()
    {
        if (_game == null) return true;
        if (!_rows.All(r => r.IsValid)) { ShowToast("Fix the highlighted value first.", error: true); return false; }
        try
        {
            var changes = _rows.Where(r => r.IsDirty).Select(r => (r.Def.Section, r.Def.Key, r.Value)).ToList();
            _ini.Write(_game, changes);
            var values = IniService.Read(IniService.IniPath(_game));
            foreach (var r in _rows) r.Reload(values.TryGetValue($"{r.Def.Section}:{r.Def.Key}", out var v) ? v : null);
            UpdateSaveBar();
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            ShowError("Couldn't save: Windows didn't allow writing to the game's folder. Try running Glidepath as administrator.");
            return false;
        }
        catch (Exception ex) { ShowError("Couldn't save the settings: " + ex.Message); return false; }
    }

    void Discard_Click(object sender, RoutedEventArgs e)
    {
        foreach (var r in _rows) r.Value = r.Original;
        BuildSettingGroups();
    }

    void UseSetup_Click(object sender, RoutedEventArgs e)
    {
        if (_game == null || CmbSetup.SelectedItem is not ProfileVariant v) return;
        string src = _ini.TemplateFor(_game, v.File);
        if (!File.Exists(src)) { ShowError($"The setup file {v.File} is missing from the profiles folder."); return; }
        if (File.Exists(IniService.IniPath(_game)) &&
            MessageBox.Show(this, $"Replace {_game.Name}'s settings with “{v.Label}”?\n\nAny changes you made to its settings will be lost.",
                            "Use this setup", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        try
        {
            File.Copy(src, IniService.IniPath(_game), true);
            LoadSettings();
            ShowToast($"Now using “{v.Label}”.");
        }
        catch (Exception ex) { ShowError("Couldn't change the setup: " + ex.Message); }
    }

    // ------------------------------------------------------------------ (!) explanations

    void Info_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b) return;
        if (b.Tag is SettingRow r) { InfoTitle.Text = r.Label; InfoBody.Text = r.Info; InfoFooter.Text = r.InfoFooter; }
        else if (b.Tag is string s)
        {
            var parts = s.Split('|');
            InfoTitle.Text = parts[0];
            InfoBody.Text = parts.Length > 1 ? parts[1] : "";
            InfoFooter.Text = parts.Length > 2 ? parts[2] : "";
        }
        else return;
        InfoFooter.Visibility = InfoFooter.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (b.ToolTip is ToolTip tt) tt.IsOpen = false;
        InfoPopup.PlacementTarget = b;
        InfoPopup.IsOpen = true;
    }

    // ------------------------------------------------------------------ install / uninstall / play

    void Install_Click(object sender, RoutedEventArgs e)
    {
        if (_game == null) return;
        if (!_game.IsInstalled && (!_game.CanUseGlidepath || _game.HasAntiCheat))
        {
            string why = !_game.CanUseGlidepath ? $"{_game.Name} uses {_game.ApiText}, so Glidepath won't do anything in it."
                                                 : $"{_game.Name} uses {_game.AntiCheat}. Using mods online can get your account banned.";
            if (MessageBox.Show(this, why + "\n\nInstall Glidepath anyway?", "Install Glidepath", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
                return;
        }
        if (_rows.Any(r => r.IsDirty) && !SaveSettings()) return;
        try
        {
            bool wasInstalled = _game.IsInstalled;
            string? setup = (CmbSetup.SelectedItem as ProfileVariant)?.File;
            _ini.InstallOrUpdate(_game, setup, overwriteIni: !File.Exists(IniService.IniPath(_game)));
            ShowGame(_game, askToSave: false);
            RefreshLibraryHeader();
            ShowToast(wasInstalled ? $"Glidepath updated in {_game.Name}. Your settings were kept."
                                   : $"Glidepath installed in {_game.Name}. Start the game to use it.");
        }
        catch (UnauthorizedAccessException)
        {
            ShowError("Windows didn't allow copying into the game's folder. Close the game if it's running, or run Glidepath as administrator.");
        }
        catch (IOException ex) when (ex.HResult == unchecked((int)0x80070020))
        {
            ShowError("The game is running, so its files are in use. Close the game and try again.");
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    async void UpdateAll_Click(object sender, RoutedEventArgs e)
    {
        var list = _games.Where(g => g.Install == InstallState.UpdateAvailable).ToList();
        var errors = new List<string>();
        foreach (var g in list)
        {
            try { _ini.InstallOrUpdate(g, null, overwriteIni: false); }
            catch (Exception ex) { errors.Add($"{g.Name}: {ex.Message}"); }
        }
        await RescanAsync();
        if (errors.Count == 0) ShowToast(list.Count == 1 ? "1 game updated. Settings were kept." : $"{list.Count} games updated. Settings were kept.");
        else ShowError("Some games couldn't be updated:\n\n" + string.Join("\n", errors));
    }

    void Uninstall_Click(object sender, RoutedEventArgs e)
    {
        if (_game == null) return;
        string kept = _game.HasPipelinesFile ? $"\n\nRemembered shaders ({_game.PipelinesSizeText}) are kept, so they're ready if you install it again." : "";
        if (MessageBox.Show(this, $"Remove Glidepath from {_game.Name}?\n\nThis deletes its DLL, settings and logs from the game's folder.{kept}",
                            "Uninstall Glidepath", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        try
        {
            _ini.Uninstall(_game, deletePipelinesCache: false);
            foreach (var r in _rows) r.Value = r.Original;
            ShowGame(_game, askToSave: false);
            RefreshLibraryHeader();
            ShowToast($"Glidepath removed from {_game.Name}.");
        }
        catch (Exception ex) { ShowError("Couldn't uninstall: " + ex.Message + "\n\nIf the game is running, close it first."); }
    }

    void Play_Click(object sender, RoutedEventArgs e)
    {
        if (_game == null) return;
        try
        {
            if (_game.SteamAppId is int id)
                Process.Start(new ProcessStartInfo($"steam://rungameid/{id}") { UseShellExecute = true });
            else
                Process.Start(new ProcessStartInfo(_game.ExePath) { WorkingDirectory = _game.BinDir, UseShellExecute = true });
            ShowToast($"Starting {_game.Name}…");
        }
        catch (Exception ex) { ShowError("Couldn't start the game: " + ex.Message); }
    }

    void OpenFolder_Click(object sender, RoutedEventArgs e) { if (_game != null) OpenFolder(_game); }

    static void OpenFolder(GameEntry g)
    {
        if (Directory.Exists(g.BinDir)) Process.Start(new ProcessStartInfo("explorer.exe", $"\"{g.BinDir}\"") { UseShellExecute = true });
    }

    void More_Click(object sender, RoutedEventArgs e)
    {
        MoreMenu.PlacementTarget = BtnMore;
        MoreMenu.Placement = PlacementMode.Bottom;
        MoreMenu.IsOpen = true;
    }

    void OpenIni_Click(object sender, RoutedEventArgs e)
    {
        if (_game == null) return;
        string p = IniService.IniPath(_game);
        if (File.Exists(p)) Process.Start(new ProcessStartInfo("notepad.exe", $"\"{p}\"") { UseShellExecute = true });
        else ShowToast("There's no glidepath.ini yet. Install Glidepath or save a setting first.", error: true);
    }

    void OpenLog_Click(object sender, RoutedEventArgs e)
    {
        if (_game == null) return;
        string p = Path.Combine(_game.BinDir, "glidepath.log");
        if (File.Exists(p)) Process.Start(new ProcessStartInfo("notepad.exe", $"\"{p}\"") { UseShellExecute = true });
        else ShowToast("There's no log yet. Play the game once with Glidepath installed.", error: true);
    }

    void RemoveGame_Click(object sender, RoutedEventArgs e)
    {
        if (_game is not { IsCustom: true } g) return;
        if (MessageBox.Show(this, $"Remove {g.Name} from the library?\n\nNothing in the game's folder is changed.", "Remove from library",
                            MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        var list = _discovery.LoadCustomGames();
        list.RemoveAll(c => c.Id == g.Id);
        _discovery.SaveCustomGames(list);
        _rows.Clear();
        _game = null;
        ShowPage(Page.Library);
        _ = RescanAsync();
    }

    // ------------------------------------------------------------------ covers

    void ChooseCover_Click(object sender, RoutedEventArgs e) { if (_game != null) ChooseCover(_game); }
    async void RefreshCover_Click(object sender, RoutedEventArgs e) { if (_game != null) await RefreshCover(_game); }
    void CardMenuOpen_Click(object sender, RoutedEventArgs e) { if (Tagged(sender) is { } g) ShowGame(g, askToSave: true); }
    void CardMenuFolder_Click(object sender, RoutedEventArgs e) { if (Tagged(sender) is { } g) OpenFolder(g); }
    void CardMenuCover_Click(object sender, RoutedEventArgs e) { if (Tagged(sender) is { } g) ChooseCover(g); }
    async void CardMenuRefreshCover_Click(object sender, RoutedEventArgs e) { if (Tagged(sender) is { } g) await RefreshCover(g); }
    static GameEntry? Tagged(object sender) => (sender as FrameworkElement)?.Tag as GameEntry;

    void ChooseCover(GameEntry g)
    {
        var dlg = new OpenFileDialog { Title = $"Choose a cover picture for {g.Name}", Filter = "Pictures|*.jpg;*.jpeg;*.png;*.webp;*.bmp" };
        if (dlg.ShowDialog(this) != true) return;
        try { _covers.SetCustomCover(g, dlg.FileName); ShowToast("Cover changed."); }
        catch (Exception ex) { ShowError("Couldn't use that picture: " + ex.Message); }
    }

    async Task RefreshCover(GameEntry g)
    {
        _covers.ClearCustomCover(g);
        g.Cover = null; g.Hero = null;
        await _covers.LoadAsync(g, force: true);
        if (g.Cover != null) ShowToast("Cover art downloaded.");
        else ShowToast(string.IsNullOrWhiteSpace(_settings.Current.SteamGridDbKey)
            ? "No cover found. Add a SteamGridDB key in app settings, or right-click the game to choose a picture."
            : "No cover found for this game.", error: true);
    }

    // ------------------------------------------------------------------ last session

    void RefreshLog_Click(object sender, RoutedEventArgs e) { RefreshSession(); ShowToast("Log read again."); }

    void RefreshSession()
    {
        if (_game == null) return;
        var s = LogParserService.Parse(_game.BinDir);
        bool has = s.HasLog && s.StatsWindows.Count > 0;
        NoSession.Visibility = has ? Visibility.Collapsed : Visibility.Visible;
        SessionPanel.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        TxtSessionWhen.Text = s.HasLog ? $"From the session that ended {s.LogTime:dddd d MMMM, HH:mm} · about {Math.Max(1, s.SessionSeconds / 60):F0} min played" : "";
        if (!has) { GridHitches.ItemsSource = null; GridStats.ItemsSource = null; return; }

        int stutterMs = int.TryParse(_rows.FirstOrDefault(r => r.Def.Key == "HitchMs")?.Original, out int h) ? h : 20;
        KpiFps.Text = s.OverallAvgMs > 0 ? $"{1000.0 / s.OverallAvgMs:F0} FPS" : "–";
        KpiFpsSub.Text = s.OverallAvgMs > 0 ? $"{s.OverallAvgMs:F1} ms per frame on average" : "";
        KpiWorst.Text = $"{s.OverallWorstMs:F0} ms";
        KpiWorstSub.Text = s.OverallWorstMs < 34 ? "Hard to notice" : s.OverallWorstMs < 100 ? "A small hitch" : "A clear hitch (often a loading screen)";
        KpiHitches.Text = $"{s.TotalHitches:N0}";
        double perMin = s.SessionSeconds > 0 ? s.TotalHitches / (s.SessionSeconds / 60.0) : 0;
        KpiHitchesSub.Text = $"frames over {stutterMs} ms · {perMin:F1} per minute";
        if (s.ShadersAsked > 0)
        {
            KpiShaders.Text = $"{100.0 * s.ShadersServed / s.ShadersAsked:F0}%";
            KpiShadersSub.Text = $"{s.ShadersServed:N0} of {s.ShadersAsked:N0}";
        }
        else { KpiShaders.Text = "–"; KpiShadersSub.Text = "The game didn't ask for any"; }

        GridHitches.ItemsSource = s.TopHitches;
        GridStats.ItemsSource = s.StatsWindows;
    }

    // ------------------------------------------------------------------ shaders

    void RefreshShaderTab()
    {
        var g = _game!;
        TxtPipeSize.Text = g.PipelinesSizeText;
        TxtCacheState.Text = g.Shaders switch
        {
            ShaderState.NotRecorded => "Nothing to prepare yet",
            ShaderState.NeedsPreparing => "Needs preparing",
            _ => "Ready",
        };
        TxtCacheDetail.Text = g.CacheDetail;
        TxtRecipe.Text = g.RecipesText;
        bool tool = File.Exists(_paths.PrecompileExe);
        BtnPrepare.IsEnabled = g.HasPipelinesFile && tool && _prepareCts == null;
        if (_prepareCts == null)
            TxtPrepare.Text = !tool ? "The shader preparer (glidepath-precompile.exe) isn't next to this app."
                : !g.HasPipelinesFile ? "Play the game once with Glidepath installed first." : "";
    }

    async void Prepare_Click(object sender, RoutedEventArgs e)
    {
        if (_game != null) await PrepareAsync(new List<GameEntry> { _game }, single: true);
    }

    async void PrepareSelected_Click(object sender, RoutedEventArgs e)
    {
        var list = _games.Where(g => g.HasPipelinesFile && g.SelectedForBatch).ToList();
        if (list.Count == 0) { ShowToast("Tick at least one game first.", error: true); return; }
        await PrepareAsync(list, single: false);
    }

    void SelectNeeded_Click(object sender, RoutedEventArgs e)
    {
        foreach (var g in _games.Where(x => x.HasPipelinesFile)) g.SelectedForBatch = g.NeedsRebake;
    }

    void CancelPrepare_Click(object sender, RoutedEventArgs e) => _prepareCts?.Cancel();

    async Task PrepareAsync(List<GameEntry> games, bool single)
    {
        if (_prepareCts != null) return;
        if (!File.Exists(_paths.PrecompileExe)) { ShowError("The shader preparer (glidepath-precompile.exe) isn't next to this app."); return; }
        _prepareCts = new CancellationTokenSource();
        BtnPrepare.IsEnabled = false; BtnPrepareSelected.IsEnabled = false;
        BtnCancelPrepare.Visibility = single ? Visibility.Visible : Visibility.Collapsed;
        BtnCancelBatch.Visibility = single ? Visibility.Collapsed : Visibility.Visible;
        var bar = single ? ProgPrepare : ProgBatch;
        var text = single ? TxtPrepare : TxtBatch;
        bar.Visibility = Visibility.Visible; bar.Value = 0;
        try
        {
            for (int i = 0; i < games.Count; i++)
            {
                var g = games[i];
                int index = i;
                var progress = new Progress<PrecompileProgress>(p =>
                {
                    double pct = p.Total > 0 ? 100.0 * p.Done / p.Total : 0;
                    bar.Value = single ? pct : (index + pct / 100.0) / games.Count * 100.0;
                    text.Text = single ? p.StatusLine : $"{g.Name} ({index + 1} of {games.Count}): {p.StatusLine}";
                });
                var record = await _precompile.WarmGameAsync(g, _hw, threads: 0, progress, _prepareCts.Token);
                if (record != null)
                {
                    _warm[g.Id] = record;
                    _precompile.SaveWarmRecords(_warm);
                    _discovery.RefreshGameStatus(g, _hw, _warm);
                }
            }
            bar.Value = 100;
            text.Text = games.Count == 1 ? $"Shaders prepared for {games[0].Name}." : $"Shaders prepared for {games.Count} games.";
            ShowToast(text.Text);
        }
        catch (OperationCanceledException) { text.Text = "Cancelled."; }
        catch (Exception ex) { text.Text = ""; ShowError("Preparing shaders failed: " + ex.Message); }
        finally
        {
            _prepareCts.Dispose();
            _prepareCts = null;
            bar.Visibility = Visibility.Collapsed;
            BtnCancelPrepare.Visibility = Visibility.Collapsed;
            BtnCancelBatch.Visibility = Visibility.Collapsed;
            BtnPrepareSelected.IsEnabled = true;
            if (_game != null) RefreshShaderTab();
        }
    }

    // ------------------------------------------------------------------ add game / app settings

    async void AddGame_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Choose the game's program (.exe)",
            Filter = "Programs (*.exe)|*.exe",
        };
        if (dlg.ShowDialog(this) != true) return;

        string exePath = dlg.FileName;
        string exeName = Path.GetFileName(exePath);
        string dir = Path.GetDirectoryName(exePath) ?? "";
        // An Unreal game's launcher exe sits above Binaries\Win64\<Name>-Win64-Shipping.exe: use the real one.
        if (!exeName.Contains("-Shipping", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var shipping = Directory.GetFiles(dir, "*-Win64-Shipping.exe", SearchOption.AllDirectories).FirstOrDefault();
                if (shipping != null) { exePath = shipping; exeName = Path.GetFileName(shipping); dir = Path.GetDirectoryName(shipping)!; }
            }
            catch { }
        }
        bool isUe = exeName.Contains("Win64-Shipping", StringComparison.OrdinalIgnoreCase) || dir.Contains(@"Binaries\Win64", StringComparison.OrdinalIgnoreCase);
        string name = Path.GetFileNameWithoutExtension(exeName).Replace("-Win64-Shipping", "", StringComparison.OrdinalIgnoreCase);
        try
        {
            var di = new DirectoryInfo(dir);
            if (di.Name.Equals("Win64", StringComparison.OrdinalIgnoreCase) && di.Parent?.Parent?.Parent != null) name = di.Parent.Parent.Parent.Name;
            else if (!isUe) name = di.Name;
        }
        catch { }

        var list = _discovery.LoadCustomGames();
        if (list.Any(c => string.Equals(c.ExePath, exePath, StringComparison.OrdinalIgnoreCase)) ||
            _games.Any(g => string.Equals(g.ExePath, exePath, StringComparison.OrdinalIgnoreCase)))
        {
            ShowToast($"{name} is already in the library.");
            return;
        }
        string id = "custom-" + Guid.NewGuid().ToString("N")[..8];
        list.Add(new CustomGameRecord { Id = id, Name = name, Engine = isUe ? "UE5" : "DX12", ExePath = exePath, ProxyDll = "winmm.dll" });
        _discovery.SaveCustomGames(list);
        await RescanAsync();
        var added = _games.FirstOrDefault(g => g.Id == id);
        if (added != null) ShowGame(added, askToSave: true);
        ShowToast($"Added {name}.");
    }

    async void AppSettings_Click(object sender, RoutedEventArgs e)
    {
        string oldKey = _settings.Current.SteamGridDbKey;
        var folders = _settings.Current.ExtraLibraryFolders.ToList();
        var w = new AppSettingsWindow(_settings, _paths) { Owner = this };
        bool ok = w.ShowDialog() == true;
        if (w.UpdateFound) { NavLibrary.IsChecked = true; ShowPage(Page.Library); await CheckForUpdateAsync(quiet: true); }
        if (!ok) return;
        if (w.ClearCoverCache || oldKey != _settings.Current.SteamGridDbKey)
        {
            foreach (var g in _games) { g.Cover = null; g.Hero = null; }
            foreach (var f in Directory.GetFiles(_paths.CoversDir).Where(f => !f.Contains(".custom.")))
                try { File.Delete(f); } catch { }
        }
        if (!folders.SequenceEqual(_settings.Current.ExtraLibraryFolders) || w.ClearCoverCache || oldKey != _settings.Current.SteamGridDbKey)
            await RescanAsync();
    }

    // ------------------------------------------------------------------ layout that follows the window size

    void Window_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateLayoutForSize();

    void GameGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged) UpdateCardSize();
    }

    /// <summary>Library: as many covers per row as fit (each about 150-240 px), filling the row exactly.</summary>
    void UpdateCardSize()
    {
        double avail = GameGrid.ActualWidth;          // already inside the page margins and scrollbar
        if (avail <= 0) return;
        const double margin = 16;                     // CoverCard's right margin
        int cols = Math.Max(2, (int)Math.Floor(avail / (200 + margin)));
        double card = Math.Floor(Math.Clamp(avail / cols - margin, 120, 240));
        if (Math.Abs(card - CardWidth) >= 1) { CardWidth = card; CoverHeight = Math.Round((card - 8) * 1.5); }
    }

    void UpdateLayoutForSize()
    {
        double w = ActualWidth;
        if (w <= 0) return;

        UpdateCardSize();

        // Top bar: the search box takes what's left next to the logo, tabs and buttons
        SearchBox.Width = Math.Clamp(w - (w < 760 ? 470 : 580), 100, 300);
        SearchHint.Text = SearchBox.Width < 150 ? "Search" : "Search games";

        // Top bar: on narrow windows drop the word next to the logo, never the page tabs
        Wordmark.Visibility = w < 760 ? Visibility.Collapsed : Visibility.Visible;

        // Game banner
        bool narrow = w < 760;
        HeroCover.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        Hero.Height = narrow ? 240 : w < 1100 ? 280 : 320;
        TxtGameTitle.FontSize = narrow ? 24 : 30;
        GameBody.Margin = narrow ? new Thickness(16, 16, 16, 20) : new Thickness(28, 20, 28, 24);

        // Settings: two columns of cards when there's room
        bool two = w >= 1180;
        SettingsCol1.Width = two ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        SettingsGap.Width = two ? new GridLength(16) : new GridLength(0);
        Grid.SetColumn(SettingsRight, two ? 2 : 0);
        Grid.SetRow(SettingsRight, two ? 0 : 1);

        StatGrid.Columns = w >= 1050 ? 4 : w >= 600 ? 2 : 1;
        ShaderStatGrid.Columns = w >= 980 ? 3 : 1;
    }

    // ------------------------------------------------------------------ app updates

    async Task CheckForUpdateAsync(bool quiet)
    {
        try
        {
            _release = await _updates.CheckAsync();
        }
        catch (Exception ex)
        {
            if (!quiet) ShowToast("Couldn't check for updates: " + ex.Message, error: true);
            return;
        }
        if (_release == null)
        {
            UpdateBanner.Visibility = Visibility.Collapsed;
            if (!quiet) ShowToast($"You have the newest Glidepath ({UpdateService.CurrentVersion}).");
            return;
        }
        TxtUpdateTitle.Text = $"Glidepath {_release.Version} is available";
        TxtUpdateBody.Text = _updates.CanSelfUpdate
            ? $"You have {UpdateService.CurrentVersion}. Updating replaces this app and its game setups; your games keep their settings until you update them."
            : $"You have {UpdateService.CurrentVersion}. This copy runs from the source folder, so download the new version from GitHub.";
        BtnUpdateNow.Content = _updates.CanSelfUpdate ? "Update now" : "Download";
        BtnUpdateNow.IsEnabled = BtnUpdateLater.IsEnabled = true;
        ProgUpdate.Visibility = Visibility.Collapsed;
        UpdateBanner.Visibility = Visibility.Visible;
    }

    async void UpdateNow_Click(object sender, RoutedEventArgs e)
    {
        if (_release == null)
        {
            // after a self-update the bar offers to update the games
            UpdateBanner.Visibility = Visibility.Collapsed;
            UpdateAll_Click(sender, e);
            return;
        }
        if (!_updates.CanSelfUpdate) { OpenUrl(_release.PageUrl); return; }
        if (_prepareCts != null) { ShowToast("Wait until shaders are prepared, or cancel that first.", error: true); return; }
        if (!ConfirmLeave()) return;
        BtnUpdateNow.IsEnabled = BtnUpdateLater.IsEnabled = false;
        ProgUpdate.Visibility = Visibility.Visible;
        var progress = new Progress<(double pct, string text)>(p => { ProgUpdate.Value = p.pct; TxtUpdateBody.Text = p.text; });
        try
        {
            await _updates.InstallAsync(_release, progress, CancellationToken.None);
            _rows.Clear();
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            ProgUpdate.Visibility = Visibility.Collapsed;
            BtnUpdateNow.IsEnabled = BtnUpdateLater.IsEnabled = true;
            TxtUpdateBody.Text = "The update didn't finish. Nothing was changed.";
            ShowError("Couldn't update Glidepath: " + ex.Message + $"\n\nYou can download it yourself from {UpdateService.ReleasesPage}");
        }
    }

    void UpdateNotes_Click(object sender, RoutedEventArgs e) =>
        OpenUrl(_release?.PageUrl ?? $"https://github.com/{UpdateService.Repo}/releases/tag/v{UpdateService.CurrentVersion}");
    void UpdateLater_Click(object sender, RoutedEventArgs e) => UpdateBanner.Visibility = Visibility.Collapsed;

    static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    // ------------------------------------------------------------------ messages

    void ShowToast(string message, bool error = false)
    {
        ToastText.Text = message;
        ToastIcon.Text = error ? "" : "";
        ToastIcon.SetResourceReference(TextBlock.ForegroundProperty, error ? "SystemFillColorCautionBrush" : "SystemFillColorSuccessBrush");
        Toast.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    void ShowError(string message) => MessageBox.Show(this, message, "Glidepath", MessageBoxButton.OK, MessageBoxImage.Warning);
}
