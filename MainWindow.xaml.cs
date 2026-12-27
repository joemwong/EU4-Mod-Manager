using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Eu4ModManager;

public partial class MainWindow : Window
{
    private readonly string statePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EU4 Mod Manager", "profiles.json");
    private readonly Dictionary<string, ImageSource?> previews = new(StringComparer.OrdinalIgnoreCase);
    private Eu4Library? library;
    private IReadOnlyDictionary<string, ModInfo> mods = new Dictionary<string, ModInfo>();
    private ManagerState state = new();
    private bool ready;
    private bool updating;
    private string gameVersion = "";
    private string filter = "all";
    private Point dragOrigin;
    private OrderRow? dragRow;
    private readonly HashSet<ulong> pendingWorkshopDownloads = [];
    private readonly DispatcherTimer workshopTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private BackgroundWorkshop? backgroundWorkshop;
    private readonly Queue<(ulong[] Ids, Action<IReadOnlyList<WorkshopDependency>?, string?> Completed)> backgroundQueue = new();
    private bool closingAfterBackground;
    private string downloadStatus = "当前没有下载任务。";
    private Window? downloadWindow;
    private TextBlock? downloadText;
    private Button? cancelDownloadButton;

    private Profile? ActiveProfile => ProfileList.SelectedItem as Profile;

    public MainWindow()
    {
        InitializeComponent();
        Loaded += Initialize;
        workshopTimer.Tick += CheckWorkshopDownloads;
        Closing += MainWindow_Closing;
    }

    private void Initialize(object sender, RoutedEventArgs e)
    {
        Loaded -= Initialize;
        Run(() =>
        {
            RefreshLibrary();
            state = Eu4Library.LoadState(statePath);
            if (state.Profiles.Count == 0)
            {
                var existing = library!.CurrentConfiguration(mods);
                state.Profiles.Add(existing);
                state.Profiles.AddRange(library.LauncherBackups());
                state.Selected = existing.Enabled > 0
                    ? existing.Id : (state.Profiles.FirstOrDefault(profile => profile.Enabled > 0) ?? existing).Id;
                Persist();
            }

            ready = true;
            ShowProfiles(state.Selected);
            SetStatus($"已扫描 {mods.Count} 个模组 · {library!.UserDirectory}");
        });
    }

    private void RefreshLibrary()
    {
        var scannedLibrary = Eu4Library.Detect();
        var scannedMods = scannedLibrary.Scan();
        var version = scannedLibrary.GameVersion;
        library = scannedLibrary;
        mods = scannedMods;
        gameVersion = version;
        previews.Clear();
        GameLabel.Text = library.GameDirectory is null ? "未在 Steam 库找到 EU4"
            : $"Steam · Europa Universalis IV{(version.Length > 0 ? $" · {version}" : "")}";
        GameLabel.ToolTip = library.GameDirectory;
        LaunchButton.IsEnabled = library.Executable is not null;
        ApplyButton.IsEnabled = Directory.Exists(library.UserDirectory);
        RestoreButton.IsEnabled = Directory.Exists(library.BackupDirectory)
            && Directory.EnumerateFiles(library.BackupDirectory, "*.json").Any();
    }

    private void ShowProfiles(Guid selected)
    {
        updating = true;
        ProfileList.ItemsSource = state.Profiles.ToList();
        ProfileList.SelectedItem = state.Profiles.FirstOrDefault(profile => profile.Id == selected)
            ?? state.Profiles.FirstOrDefault();
        updating = false;
        if (ActiveProfile is { } profile)
        {
            state.Selected = profile.Id;
            ProfileList.ScrollIntoView(profile);
        }
        DrawRows();
    }

    private void DrawRows(string? selectedMod = null, string? selectedOrder = null)
    {
        if (!ready || ActiveProfile is not { } profile)
            return;

        selectedMod ??= (ModList.SelectedItem as LibraryRow)?.Key;
        selectedOrder ??= (OrderList.SelectedItem as OrderRow)?.Key;
        var active = profile.Mods.Where(entry => entry.Enabled)
            .Select(entry => entry.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var activeNames = mods.Values.Where(mod => active.Contains(mod.Key) && mod.Available)
            .Select(mod => mod.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var knownNames = mods.Values.Where(mod => mod.Available)
            .Select(mod => mod.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var all = mods.Values.Select(mod => Row(mod, active.Contains(mod.Key), activeNames, knownNames))
            .Concat(profile.Mods.Where(entry => !mods.ContainsKey(entry.Key))
                .Select(entry => new LibraryRow(entry.Key, entry.Name, "未找到描述文件", null, entry.Enabled, false,
                    "缺失", "模组尚未下载或已被移除。")))
            .OrderBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        var query = SearchBox.Text.Trim();
        var rows = all.Where(row => filter switch
            {
                "enabled" => row.Enabled,
                "issues" => row.HasIssue,
                _ => true
            })
            .Where(row => query.Length == 0 || row.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                || row.Key.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
        var order = profile.Mods.Where(entry => entry.Enabled).Select((entry, index) =>
            new OrderRow(entry.Key, mods.GetValueOrDefault(entry.Key)?.Name ?? entry.Name, index + 1)).ToList();

        updating = true;
        ModList.ItemsSource = rows;
        ModList.SelectedItem = rows.FirstOrDefault(row => Same(row.Key, selectedMod)) ?? rows.FirstOrDefault();
        OrderList.ItemsSource = order;
        OrderList.SelectedItem = order.FirstOrDefault(row => Same(row.Key, selectedOrder)) ?? order.FirstOrDefault();
        updating = false;

        var steamCount = mods.Values.Count(mod => mod.SteamId is not null && mod.Available);
        var localCount = mods.Values.Count(mod => mod.SteamId is null && mod.Available);
        LibrarySummary.Text = $"{steamCount} 个创意工坊 · {localCount} 个本地";
        VisibleCount.Text = $"{rows.Count} 个模组";
        EnabledCount.Text = $"{order.Count} 个已启用";
        OrderCaption.Text = $"{profile.Name} · 可拖拽调整顺序";
        LibraryEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        OrderEmpty.Visibility = order.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (selectedMod is not null && ModList.SelectedItem is LibraryRow current && Same(current.Key, selectedMod))
            ModList.ScrollIntoView(current);
        UpdateModDetails();
        UpdateOrderButtons();
    }

    private LibraryRow Row(ModInfo mod, bool enabled, HashSet<string> activeNames, HashSet<string> knownNames)
    {
        var badge = "";
        var issue = "";
        var missingDependencies = mod.Dependencies.Where(name => !knownNames.Contains(name)).ToList();
        var disabledDependencies = mod.Dependencies.Where(name => knownNames.Contains(name) && !activeNames.Contains(name)).ToList();
        if (!mod.Available)
        {
            badge = "缺失";
            issue = "找不到模组内容目录或压缩包。";
        }
        else if (missingDependencies.Count > 0)
        {
            badge = "依赖";
            issue = $"排序依赖未找到 {string.Join("、", missingDependencies)}";
        }
        else if (enabled && disabledDependencies.Count > 0)
        {
            badge = "依赖";
            issue = $"排序依赖未启用 {string.Join("、", disabledDependencies)}";
        }
        else if (Eu4Library.IsVersionCompatible(mod.SupportedVersion, gameVersion) == false)
        {
            badge = "版本";
            issue = $"作者标注支持 {mod.SupportedVersion}，本机 EU4 为 {gameVersion}。";
        }
        var meta = string.IsNullOrEmpty(mod.SupportedVersion) ? mod.Source : $"{mod.Source} · {mod.SupportedVersion}";
        return new LibraryRow(mod.Key, mod.Name, meta, Preview(mod.Thumbnail), enabled, mod.Available, badge, issue);
    }

    private ImageSource? Preview(string? path)
    {
        if (path is null)
            return null;
        if (previews.TryGetValue(path, out var cached))
            return cached;

        try
        {
            var image = new BitmapImage();
            using var stream = File.OpenRead(path);
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 100;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            previews[path] = image;
            return image;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException
            or ArgumentException or System.Runtime.InteropServices.COMException)
        {
            previews[path] = null;
            return null;
        }
    }

    private void UpdateModDetails()
    {
        var row = ModList.SelectedItem as LibraryRow;
        var mod = row is null ? null : mods.GetValueOrDefault(row.Key);
        ModDetails.Text = row?.HasIssue == true ? row.Issue
            : mod?.Dependencies.Count > 0 ? $"依赖 {string.Join("、", mod.Dependencies)}"
            : mod?.SteamId is { } id ? $"创意工坊 ID {id}"
            : mod?.Descriptor ?? "";
        ModDetails.ToolTip = ModDetails.Text;
        ModFolderButton.IsEnabled = mod?.ContentPath is not null;
        ModPageButton.IsEnabled = WorkshopId(row?.Key) is not null;
        ModDependenciesButton.IsEnabled = WorkshopId(row?.Key) is not null;
        ModDependenciesButton.Content = mod?.Available == false || mod is null ? "下载缺失模组" : "下载缺失依赖";
    }

    private void UpdateOrderButtons()
    {
        var index = OrderList.SelectedIndex;
        MoveUpButton.IsEnabled = index > 0;
        MoveDownButton.IsEnabled = index >= 0 && index < OrderList.Items.Count - 1;
        DisableButton.IsEnabled = index >= 0;
    }

    private void SetEnabled(string key, string name, bool enabled)
    {
        if (ActiveProfile is not { } profile)
            return;
        var index = profile.Mods.FindIndex(entry => Same(entry.Key, key));
        if (index >= 0)
            profile.Mods[index] = profile.Mods[index] with { Enabled = enabled };
        else if (enabled)
            profile.Mods.Add(new ProfileEntry(key, name, true));

        UpdateProfileRows(key, key);
        SetStatus($"已{(enabled ? "启用" : "停用")} {name}，点击「应用配置」写入游戏");
    }

    private void Move(string key, int target)
    {
        if (ActiveProfile is not { } profile)
            return;
        var indices = profile.Mods.Select((entry, index) => (entry, index))
            .Where(item => item.entry.Enabled).Select(item => item.index).ToList();
        var original = profile.Mods.FindIndex(entry => Same(entry.Key, key));
        if (original < 0 || target < 0 || target >= indices.Count || original == indices[target])
            return;

        var entry = profile.Mods[original];
        profile.Mods.RemoveAt(original);
        profile.Mods.Insert(indices[target], entry);
        UpdateProfileRows(null, key);
        if (OrderList.SelectedItem is { } selected)
            OrderList.ScrollIntoView(selected);
        SetStatus($"已调整 {entry.Name} 的顺序");
    }

    private void UpdateProfileRows(string? selectedMod, string? selectedOrder)
    {
        updating = true;
        var selectedProfile = ProfileList.SelectedItem;
        ProfileList.Items.Refresh();
        ProfileList.SelectedItem = selectedProfile;
        updating = false;
        DrawRows(selectedMod, selectedOrder);
        Persist();
    }

    private void Persist() => Eu4Library.SaveState(statePath, state);

    private void Run(Action operation)
    {
        try { operation(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
            or InvalidOperationException or Win32Exception or InvalidDataException)
        {
            SetStatus(error.Message, true);
            MessageBox.Show(this, error.Message, "EU4 模组管理器", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void SetStatus(string text, bool error = false)
    {
        StatusLabel.Text = text;
        StatusLabel.ToolTip = text;
        StatusDot.Fill = (Brush)FindResource(error ? "Gold" : "Teal");
    }

    private void AddProfile(Profile profile)
    {
        var name = profile.Name;
        for (var index = 2; state.Profiles.Any(existing => Same(existing.Name, profile.Name)); index++)
            profile.Name = $"{name} ({index})";
        state.Profiles.Add(profile);
        ShowProfiles(profile.Id);
        Persist();
        SetStatus($"已创建播放集 {profile.Name}");
    }

    private string? AskName(string title, string initial)
    {
        var prompt = new Window
        {
            Owner = this, Title = title, Width = 370, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = (Brush)FindResource("Panel"), FontFamily = FontFamily, FontSize = FontSize
        };
        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock { Text = "播放集名称", Foreground = Foreground });
        var input = new TextBox
        {
            Text = initial, MaxLength = 100, Margin = new Thickness(0, 7, 0, 14),
            Style = (Style)FindResource(typeof(TextBox))
        };
        panel.Children.Add(input);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = "取消", IsCancel = true, Style = (Style)FindResource(typeof(Button)) };
        var confirm = new Button
        {
            Content = "保存", IsDefault = true, Style = (Style)FindResource("PrimaryButton"),
            Margin = new Thickness(8, 0, 0, 0)
        };
        confirm.Click += (_, _) => { if (!string.IsNullOrWhiteSpace(input.Text)) prompt.DialogResult = true; };
        buttons.Children.Add(cancel);
        buttons.Children.Add(confirm);
        panel.Children.Add(buttons);
        prompt.Content = panel;
        prompt.Loaded += (_, _) => { input.Focus(); input.SelectAll(); };
        return prompt.ShowDialog() == true ? input.Text.Trim() : null;
    }

    private void Apply(bool launch)
    {
        if (library is null || ActiveProfile is not { } profile)
            return;
        if (!Directory.Exists(library.UserDirectory))
            throw new InvalidOperationException("没有找到 EU4 配置目录，请先从 Steam 启动一次 EU4。");
        EnsureGameIdle();
        if (launch && (!File.Exists(library.Executable) || !IsRunning("steam")))
            throw new InvalidOperationException("请先打开 Steam 并确认已安装 EU4，再启动游戏。");

        Persist();
        var backup = library.Apply(profile);
        RestoreButton.IsEnabled = backup is not null || RestoreButton.IsEnabled;
        SetStatus($"已应用 {profile.Name} · {profile.Enabled} 个模组{(backup is null ? "" : " · 已备份旧配置")}");
        if (launch)
        {
            Process.Start(new ProcessStartInfo(library.Executable!) { WorkingDirectory = library.GameDirectory! });
            SetStatus($"已将 {profile.Name} 写入游戏配置并启动 EU4");
        }
    }

    private void PrepareAndApply(bool launch)
    {
        if (library is null || ActiveProfile is not { } profile)
            return;
        if (!Directory.Exists(library.UserDirectory))
            throw new InvalidOperationException("没有找到 EU4 配置目录，请先从 Steam 启动一次 EU4。");
        EnsureGameIdle();
        if (launch && (!File.Exists(library.Executable) || !IsRunning("steam")))
            throw new InvalidOperationException("请先打开 Steam 并确认已安装 EU4，再启动游戏。");
        var ids = profile.Mods.Where(entry => entry.Enabled)
            .Select(entry => WorkshopId(entry.Key))
            .Where(id => id is not null)
            .Select(id => ulong.TryParse(id, out var value) ? value : 0)
            .Where(id => id != 0).Distinct().ToArray();
        if (ids.Length == 0)
        {
            Apply(launch);
            return;
        }
        var snapshot = JsonSerializer.Serialize(profile.Mods);
        StartBackground(ids, (dependencies, error) =>
        {
            if (error is not null)
                return;
            Run(() =>
            {
                if (ActiveProfile?.Id != profile.Id || JsonSerializer.Serialize(profile.Mods) != snapshot)
                    throw new InvalidOperationException("下载期间播放集已更改，请重新应用。");
                RefreshLibrary();
                foreach (var dependency in dependencies!)
                {
                    var key = $"steam:{dependency.Id}";
                    if (!mods.TryGetValue(key, out var mod) || !mod.Available)
                        throw new InvalidOperationException($"Steam 已完成下载，但未找到 {dependency.Title} 的模组文件。");
                }
                foreach (var dependency in dependencies!.Reverse())
                {
                    var key = $"steam:{dependency.Id}";
                    var existing = profile.Mods.FindIndex(entry => Same(entry.Key, key));
                    if (existing >= 0)
                    {
                        if (!profile.Mods[existing].Enabled)
                        {
                            var entry = profile.Mods[existing] with { Enabled = true };
                            profile.Mods.RemoveAt(existing);
                            profile.Mods.Insert(0, entry);
                        }
                    }
                    else
                        profile.Mods.Insert(0, new ProfileEntry(key, mods[key].Name, true));
                }
                ShowProfiles(profile.Id);
                Persist();
                Apply(launch);
            });
        });
    }

    private void StartBackground(IEnumerable<ulong> ids, Action<IReadOnlyList<WorkshopDependency>?, string?> completed)
    {
        if (backgroundWorkshop is not null)
        {
            backgroundQueue.Enqueue((ids.ToArray(), completed));
            UpdateDownloadStatus($"已有任务正在运行，另有 {backgroundQueue.Count} 个任务等待处理。");
            return;
        }
        if (library?.GameDirectory is null)
            throw new InvalidOperationException("没有找到 Steam 版 EU4。");
        if (!IsRunning("steam"))
            throw new InvalidOperationException("请先打开 Steam 并登录。");
        if (IsRunning("eu4"))
            throw new InvalidOperationException("请先退出 EU4，再检查工坊依赖。");
        var worker = new BackgroundWorkshop(library.GameDirectory, ids, UpdateDownloadStatus, (dependencies, error) =>
        {
            backgroundWorkshop = null;
            ApplyButton.IsEnabled = library is not null && Directory.Exists(library.UserDirectory);
            LaunchButton.IsEnabled = library?.Executable is not null;
            if (cancelDownloadButton is not null)
                cancelDownloadButton.IsEnabled = false;
            UpdateDownloadStatus(error ?? "工坊模组已准备就绪。");
            if (!closingAfterBackground)
            {
                completed(dependencies, error);
                if (backgroundQueue.TryDequeue(out var next))
                    Dispatcher.BeginInvoke(() => StartBackground(next.Ids, next.Completed), DispatcherPriority.Background);
            }
            else
                Dispatcher.BeginInvoke(Close, DispatcherPriority.Background);
        });
        backgroundWorkshop = worker;
        ApplyButton.IsEnabled = false;
        LaunchButton.IsEnabled = false;
        if (cancelDownloadButton is not null)
            cancelDownloadButton.IsEnabled = true;
        worker.Start();
    }

    private void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (backgroundWorkshop is null)
            return;
        e.Cancel = true;
        closingAfterBackground = true;
        backgroundQueue.Clear();
        backgroundWorkshop.Cancel();
    }

    private void UpdateDownloadStatus(string text)
    {
        downloadStatus = text;
        if (downloadText is not null)
            downloadText.Text = text;
        SetStatus(text.Replace('\n', ' '));
    }

    private void DownloadStatus_Click(object sender, RoutedEventArgs e)
    {
        if (downloadWindow is not null)
        {
            downloadWindow.Activate();
            return;
        }
        var window = new Window
        {
            Owner = this, Title = "下载状态", Width = 500, Height = 350,
            MinWidth = 350, MinHeight = 220, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = (Brush)FindResource("Panel"), Foreground = Foreground, FontFamily = FontFamily
        };
        var grid = new Grid { Margin = new Thickness(18) };
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        downloadText = new TextBlock { Text = downloadStatus, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Top };
        var scroll = new ScrollViewer { Content = downloadText, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        grid.Children.Add(scroll);
        cancelDownloadButton = new Button
        {
            Content = "取消检查", HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0), IsEnabled = backgroundWorkshop is not null,
            Style = (Style)FindResource(typeof(Button))
        };
        cancelDownloadButton.Click += (_, _) => backgroundWorkshop?.Cancel();
        Grid.SetRow(cancelDownloadButton, 1);
        grid.Children.Add(cancelDownloadButton);
        window.Content = grid;
        window.Closed += (_, _) => { downloadWindow = null; downloadText = null; cancelDownloadButton = null; };
        downloadWindow = window;
        window.Show();
    }

    private static void EnsureGameIdle()
    {
        if (IsRunning("eu4") || IsRunning("dowser") || IsRunning("Paradox Launcher"))
            throw new InvalidOperationException("请先退出 EU4 和 Paradox Launcher，以免游戏配置被覆盖。");
    }

    private static bool IsRunning(string processName)
    {
        var processes = Process.GetProcessesByName(processName);
        foreach (var process in processes)
            process.Dispose();
        return processes.Length > 0;
    }

    private static bool Same(string? left, string? right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    private static string? WorkshopId(string? key) => key?.StartsWith("steam:", StringComparison.OrdinalIgnoreCase) == true
        ? key[6..] : null;
    private static void Open(string path) => Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });

    private void ProfileList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || updating || ActiveProfile is not { } profile)
            return;
        state.Selected = profile.Id;
        Run(() => { DrawRows(); Persist(); });
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => Run(() => DrawRows());

    private void Filter_Checked(object sender, RoutedEventArgs e)
    {
        filter = (sender as RadioButton)?.Tag as string ?? "all";
        Run(() => DrawRows());
    }

    private void ModList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ready && !updating)
            UpdateModDetails();
    }

    private void OrderList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ready && !updating)
            UpdateOrderButtons();
    }

    private void ModToggle_UserToggled(object sender, RoutedEventArgs e)
    {
        if (sender is ModToggle { DataContext: LibraryRow row, IsChecked: bool enabled })
            Run(() => SetEnabled(row.Key, row.Name, enabled));
    }

    private void MoveUp_Click(object sender, RoutedEventArgs e)
    {
        if (OrderList.SelectedItem is OrderRow row)
            Run(() => Move(row.Key, OrderList.SelectedIndex - 1));
    }

    private void MoveDown_Click(object sender, RoutedEventArgs e)
    {
        if (OrderList.SelectedItem is OrderRow row)
            Run(() => Move(row.Key, OrderList.SelectedIndex + 1));
    }

    private void Disable_Click(object sender, RoutedEventArgs e)
    {
        if (OrderList.SelectedItem is OrderRow row)
            Run(() => SetEnabled(row.Key, row.Name, false));
    }

    private OrderRow? OrderRowAt(object origin) =>
        (ItemsControl.ContainerFromElement(OrderList, origin as DependencyObject) as ListBoxItem)?.Content as OrderRow;

    private void OrderList_MouseDown(object sender, MouseButtonEventArgs e)
    {
        dragOrigin = e.GetPosition(OrderList);
        dragRow = OrderRowAt(e.OriginalSource);
    }

    private void OrderList_MouseMove(object sender, MouseEventArgs e)
    {
        if (dragRow is null || e.LeftButton != MouseButtonState.Pressed)
            return;
        var distance = e.GetPosition(OrderList) - dragOrigin;
        if (Math.Abs(distance.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;
        var row = dragRow;
        dragRow = null;
        DragDrop.DoDragDrop(OrderList, new DataObject(typeof(OrderRow), row), DragDropEffects.Move);
    }

    private void OrderList_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(typeof(OrderRow)) ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void OrderList_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(typeof(OrderRow)) is not OrderRow row)
            return;
        var target = OrderRowAt(e.OriginalSource);
        Run(() => Move(row.Key, target is null ? OrderList.Items.Count - 1 : target.Number - 1));
        e.Handled = true;
    }

    private void NewProfile_Click(object sender, RoutedEventArgs e)
    {
        if (ready && AskName("新建播放集", "") is { } name)
            Run(() => AddProfile(new Profile(name)));
    }

    private void RenameProfile_Click(object sender, RoutedEventArgs e)
    {
        if (ActiveProfile is not { } profile || AskName("重命名播放集", profile.Name) is not { } name)
            return;
        Run(() =>
        {
            if (state.Profiles.Any(existing => existing.Id != profile.Id && Same(existing.Name, name)))
                throw new InvalidOperationException("已有同名播放集。");
            profile.Name = name;
            ShowProfiles(profile.Id);
            Persist();
            SetStatus($"播放集已改名为 {name}");
        });
    }

    private void DuplicateProfile_Click(object sender, RoutedEventArgs e)
    {
        if (ActiveProfile is not { } source)
            return;
        Run(() =>
        {
            var copy = new Profile($"{source.Name} 副本");
            copy.Mods.AddRange(source.Mods);
            AddProfile(copy);
        });
    }

    private void RemoveProfile_Click(object sender, RoutedEventArgs e)
    {
        if (ActiveProfile is not { } profile || MessageBox.Show(this, $"删除播放集「{profile.Name}」？",
                "删除播放集", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        Run(() =>
        {
            state.Profiles.Remove(profile);
            if (state.Profiles.Count == 0)
                state.Profiles.Add(new Profile("默认"));
            ShowProfiles(state.Profiles[0].Id);
            Persist();
            SetStatus($"已删除播放集 {profile.Name}");
        });
    }

    private void Import_Click(object sender, RoutedEventArgs e)
    {
        if (!ready)
            return;
        var dialog = new OpenFileDialog { Filter = "播放集 JSON (*.json)|*.json", Title = "导入 EU4 播放集" };
        if (dialog.ShowDialog(this) == true)
            Run(() => AddProfile(Eu4Library.ReadPlayset(dialog.FileName)));
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        if (ActiveProfile is not { } profile)
            return;
        var filename = string.Join("_", profile.Name.Split(Path.GetInvalidFileNameChars()));
        var dialog = new SaveFileDialog { Filter = "播放集 JSON (*.json)|*.json", FileName = $"{filename}.json" };
        if (dialog.ShowDialog(this) == true)
            Run(() => { Eu4Library.ExportProfile(dialog.FileName, profile); SetStatus($"已导出 {dialog.FileName}"); });
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => Run(() =>
    {
        RefreshLibrary();
        DrawRows();
        SetStatus($"已刷新 {mods.Count} 个模组");
    });

    private void OpenWorkshop_Click(object sender, RoutedEventArgs e) => Run(() => OpenWorkshop(null, false));

    private void DownloadDependencies_Click(object sender, RoutedEventArgs e) => Run(() =>
    {
        var row = ModList.SelectedItem as LibraryRow;
        if (WorkshopId(row?.Key) is not { } id || !ulong.TryParse(id, out var value))
            throw new InvalidOperationException("该模组没有可用的 Steam 创意工坊 ID。");
        StartBackground([value], (dependencies, error) =>
        {
            if (error is not null)
                return;
            Run(() =>
            {
                RefreshLibrary();
                DrawRows(row!.Key);
                UpdateDownloadStatus(dependencies!.Count == 0 ? "模组已就绪，Steam 未列出直接依赖。"
                    : $"工坊依赖已下载，共 {dependencies.Count} 个。");
            });
        });
    });

    private void OpenWorkshop(ulong? dependencyId, bool downloadMod)
    {
        if (backgroundWorkshop is not null)
            throw new InvalidOperationException("正在后台检查或下载依赖，请完成或取消后打开创意工坊。");
        if (library?.GameDirectory is null)
            throw new InvalidOperationException("没有找到 Steam 版 EU4。");
        if (!IsRunning("steam"))
            throw new InvalidOperationException("请先打开 Steam 并登录。");
        if (IsRunning("eu4"))
            throw new InvalidOperationException("请先退出 EU4，再打开创意工坊。");
        var window = new WorkshopWindow(library.GameDirectory, id =>
        {
            pendingWorkshopDownloads.Add(id);
            workshopTimer.Start();
        }, () =>
        {
            RefreshLibrary();
            DrawRows();
        }, dependencyId, downloadMod) { Owner = this };
        window.ShowDialog();
    }

    private void CheckWorkshopDownloads(object? sender, EventArgs e)
    {
        Run(() =>
        {
            if (library is null)
                return;
            var completed = pendingWorkshopDownloads.Where(library.IsWorkshopInstalled).ToList();
            if (completed.Count == 0)
                return;
            RefreshLibrary();
            var available = completed.Where(id => mods.TryGetValue($"steam:{id}", out var mod) && mod.Available).ToList();
            if (available.Count == 0)
                return;
            foreach (var id in available)
                pendingWorkshopDownloads.Remove(id);
            DrawRows();
            SetStatus($"Steam 模组下载完成，模组库已刷新");
            if (pendingWorkshopDownloads.Count == 0)
                workshopTimer.Stop();
        });
    }

    private void OpenModPage_Click(object sender, RoutedEventArgs e)
    {
        if (WorkshopId((ModList.SelectedItem as LibraryRow)?.Key) is { } id)
            Run(() => Open($"https://steamcommunity.com/sharedfiles/filedetails/?id={id}"));
    }

    private void OpenModFolder_Click(object sender, RoutedEventArgs e)
    {
        if (ModList.SelectedItem is LibraryRow row && mods.GetValueOrDefault(row.Key)?.ContentPath is { } path)
            Run(() => Open(Directory.Exists(path) ? path : Path.GetDirectoryName(path)!));
    }

    private void OpenConfigFolder_Click(object sender, RoutedEventArgs e)
    {
        if (library is not null)
            Run(() => Open(library.UserDirectory));
    }

    private void Apply_Click(object sender, RoutedEventArgs e) => Run(() => PrepareAndApply(false));
    private void Launch_Click(object sender, RoutedEventArgs e) => Run(() => PrepareAndApply(true));

    private void Restore_Click(object sender, RoutedEventArgs e)
    {
        if (library is null || MessageBox.Show(this, "恢复最近的 EU4 游戏配置备份？", "恢复备份",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        Run(() =>
        {
            EnsureGameIdle();
            library.RestoreLatest();
            SetStatus("已恢复上一份游戏配置");
        });
    }

    public sealed record LibraryRow(string Key, string Name, string Meta, ImageSource? Preview,
        bool Enabled, bool Available, string Badge, string Issue)
    {
        public bool HasIssue => Issue.Length > 0;
        public bool CanToggle => Available || Enabled;
        public string Initial => Name.Trim().Length > 0 ? Name.Trim()[..1].ToUpperInvariant() : "◇";
        public string ToggleLabel => $"{(Enabled ? "停用" : "启用")} {Name}";
    }

    public sealed record OrderRow(string Key, string Name, int Number);
}
