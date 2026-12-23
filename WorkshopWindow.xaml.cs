using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Steamworks;

namespace Eu4ModManager;

public partial class WorkshopWindow : Window
{
    private readonly Action refreshLibrary;
    private readonly Action<ulong> trackDownload;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly List<WorkshopItem> items = [];
    private readonly Dictionary<ulong, CallResult<RemoteStorageSubscribePublishedFileResult_t>> subscriptions = [];
    private readonly HashSet<ulong> installing = [];
    private CallResult<SteamUGCQueryCompleted_t>? queryResult;
    private UGCQueryHandle_t queryHandle;
    private bool querying;
    private bool initialized;
    private SteamWorkshopApi? api;
    private uint page = 1;
    private uint total;
    private string search = "";
    private int ticks;
    private static bool resolverInstalled;
    private static string? steamLibrary;

    public WorkshopWindow(string gameDirectory, Action<ulong> trackDownload, Action refreshLibrary)
    {
        InitializeComponent();
        this.refreshLibrary = refreshLibrary;
        this.trackDownload = trackDownload;
        Results.ItemsSource = items;
        Loaded += (_, _) => InitializeSteam(gameDirectory);
        Closing += OnClosing;
        timer.Tick += Tick;
    }

    private void InitializeSteam(string gameDirectory)
    {
        try
        {
            steamLibrary = Path.Combine(gameDirectory, "steam_api64.dll");
            if (!File.Exists(steamLibrary))
                throw new InvalidOperationException("没有找到 EU4 的 Steam 接口文件。");
            if (!resolverInstalled)
            {
                NativeLibrary.SetDllImportResolver(typeof(SteamAPI).Assembly, (name, _, _) =>
                    name == "steam_api64" || name == "steam_api64.dll"
                        ? NativeLibrary.Load(steamLibrary!) : IntPtr.Zero);
                resolverInstalled = true;
            }

            Environment.SetEnvironmentVariable("SteamAppId", "236850");
            Environment.SetEnvironmentVariable("SteamGameId", "236850");
            if (!SteamAPI.Init())
                throw new InvalidOperationException("无法连接 Steam。请先打开 Steam 并登录拥有 EU4 的账号。");
            initialized = true;
            api = new SteamWorkshopApi(steamLibrary);
            timer.Start();
            Search();
        }
        catch (Exception error) when (error is InvalidOperationException or DllNotFoundException
            or BadImageFormatException or EntryPointNotFoundException)
        {
            if (initialized)
            {
                SteamAPI.Shutdown();
                initialized = false;
            }
            StatusText.Text = $"连接 Steam 失败：{error.Message}";
            SearchButton.IsEnabled = false;
            PreviousButton.IsEnabled = false;
            NextButton.IsEnabled = false;
        }
    }

    private void Search()
    {
        if (!initialized || querying)
            return;
        queryHandle = api!.CreateQuery(
            search.Length == 0 ? EUGCQuery.k_EUGCQuery_RankedByTrend : EUGCQuery.k_EUGCQuery_RankedByTextSearch,
            page);
        if (queryHandle == UGCQueryHandle_t.Invalid)
        {
            StatusText.Text = "无法创建 Steam 创意工坊查询。";
            return;
        }
        if (search.Length > 0 && !api.SetSearchText(queryHandle, search))
        {
            api.ReleaseQuery(queryHandle);
            StatusText.Text = "Steam 无法接受该搜索词。";
            return;
        }
        api.SetLanguage(queryHandle, "schinese");
        querying = true;
        UpdateButtons();
        StatusText.Text = "正在搜索创意工坊…";
        queryResult = CallResult<SteamUGCQueryCompleted_t>.Create(QueryCompleted);
        queryResult.Set(api.SendQuery(queryHandle));
    }

    private void QueryCompleted(SteamUGCQueryCompleted_t result, bool ioFailure)
    {
        try
        {
            if (ioFailure || result.m_eResult != EResult.k_EResultOK)
            {
                StatusText.Text = $"搜索失败，请检查 Steam 网络连接（{result.m_eResult}）。";
                return;
            }
            items.Clear();
            for (uint index = 0; index < result.m_unNumResultsReturned; index++)
            {
                if (api!.GetResult(queryHandle, index, out var item))
                    items.Add(new WorkshopItem(item.m_nPublishedFileId.m_PublishedFileId, item.m_rgchTitle));
            }
            total = result.m_unTotalMatchingResults;
            Results.Items.Refresh();
            RefreshItems();
            StatusText.Text = $"第 {page} 页 · 共 {total} 个结果";
        }
        finally
        {
            api!.ReleaseQuery(queryHandle);
            querying = false;
            UpdateButtons();
        }
    }

    private void Subscribe_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: WorkshopItem item } || subscriptions.ContainsKey(item.Id))
            return;
        item.Pending = true;
        item.Notify();
        var call = CallResult<RemoteStorageSubscribePublishedFileResult_t>.Create((result, failure) =>
        {
            subscriptions.Remove(item.Id);
            item.Pending = false;
            if (failure || result.m_eResult != EResult.k_EResultOK)
                StatusText.Text = $"订阅失败（{result.m_eResult}），请检查 Steam 登录状态。";
            else
            {
                installing.Add(item.Id);
                trackDownload(item.Id);
                StatusText.Text = $"已订阅 {item.Title}，等待 Steam 下载。";
            }
            RefreshItems();
        });
        subscriptions[item.Id] = call;
        call.Set(api!.Subscribe(item.Id));
    }

    private void Tick(object? sender, EventArgs e)
    {
        SteamAPI.RunCallbacks();
        if (++ticks % 4 != 0)
            return;
        var finished = installing.Where(id =>
        {
            var state = api!.GetState(id);
            return state.HasFlag(EItemState.k_EItemStateInstalled)
                && !state.HasFlag(EItemState.k_EItemStateNeedsUpdate)
                && !state.HasFlag(EItemState.k_EItemStateDownloading)
                && !state.HasFlag(EItemState.k_EItemStateDownloadPending);
        }).ToList();
        if (finished.Count > 0)
        {
            foreach (var id in finished)
                installing.Remove(id);
            refreshLibrary();
            StatusText.Text = $"下载完成，模组库已刷新。";
        }
        RefreshItems();
    }

    private void RefreshItems()
    {
        foreach (var item in items)
        {
            var id = item.Id;
            var state = api!.GetState(id);
            item.Subscribed = state.HasFlag(EItemState.k_EItemStateSubscribed);
            item.Status = item.Pending ? "正在订阅…" : !item.Subscribed ? ""
                : state.HasFlag(EItemState.k_EItemStateDownloading)
                    && api.GetDownloadInfo(id, out var done, out var bytes) && bytes > 0
                        ? $"下载中 {done * 100 / bytes}%"
                : state.HasFlag(EItemState.k_EItemStateDownloadPending) || state.HasFlag(EItemState.k_EItemStateNeedsUpdate)
                    ? "等待下载"
                : state.HasFlag(EItemState.k_EItemStateInstalled) ? "已订阅" : "等待下载";
            item.Notify();
        }
    }

    private void UpdateButtons()
    {
        SearchButton.IsEnabled = initialized && !querying;
        PreviousButton.IsEnabled = initialized && !querying && page > 1;
        NextButton.IsEnabled = initialized && !querying && page * 50 < total;
    }

    private void Search_Click(object sender, RoutedEventArgs e)
    {
        search = SearchInput.Text.Trim();
        page = 1;
        StatusText.Text = $"正在搜索：{search}";
        Search();
    }
    private void SearchInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && SearchButton.IsEnabled)
        {
            Search_Click(sender, e);
            e.Handled = true;
        }
    }
    private void Previous_Click(object sender, RoutedEventArgs e) { page--; Search(); }
    private void Next_Click(object sender, RoutedEventArgs e) { page++; Search(); }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (!initialized)
            return;
        if (subscriptions.Count > 0)
        {
            e.Cancel = true;
            StatusText.Text = "正在等待 Steam 确认订阅，请稍候。";
            return;
        }
        timer.Stop();
        queryResult?.Cancel();
        if (querying)
            api!.ReleaseQuery(queryHandle);
        foreach (var result in subscriptions.Values)
            result.Cancel();
        SteamAPI.Shutdown();
        initialized = false;
        refreshLibrary();
    }

    public sealed class WorkshopItem(ulong id, string title) : INotifyPropertyChanged
    {
        public ulong Id { get; } = id;
        public string Title { get; } = title;
        public string IdText => $"创意工坊 ID {Id}";
        public string Status { get; set; } = "";
        public bool Subscribed { get; set; }
        public bool Pending { get; set; }
        public bool CanSubscribe => !Subscribed && !Pending;
        public event PropertyChangedEventHandler? PropertyChanged;
        public void Notify() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }
}
