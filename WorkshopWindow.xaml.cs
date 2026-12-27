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
    private readonly ulong? dependencyId;
    private readonly bool downloadMod;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly List<WorkshopItem> items = [];
    private readonly Dictionary<ulong, CallResult<RemoteStorageSubscribePublishedFileResult_t>> subscriptions = [];
    private readonly HashSet<ulong> installing = [];
    private CallResult<SteamUGCQueryCompleted_t>? queryResult;
    private UGCQueryHandle_t queryHandle;
    private bool querying;
    private bool initialized;
    private bool processingCallbacks;
    private bool closeAfterCallbacks;
    private SteamWorkshopApi? api;
    private uint page = 1;
    private uint total;
    private string search = "";
    private int ticks;
    private int dependencyExpected;

    public WorkshopWindow(string gameDirectory, Action<ulong> trackDownload, Action refreshLibrary,
        ulong? dependencyId = null, bool downloadMod = false)
    {
        InitializeComponent();
        this.refreshLibrary = refreshLibrary;
        this.trackDownload = trackDownload;
        this.dependencyId = dependencyId;
        this.downloadMod = downloadMod;
        Results.ItemsSource = items;
        Loaded += (_, _) => InitializeSteam(gameDirectory);
        Closing += OnClosing;
        timer.Tick += Tick;
    }

    private void InitializeSteam(string gameDirectory)
    {
        try
        {
            var steamLibrary = Path.Combine(gameDirectory, "steam_api64.dll");
            if (!File.Exists(steamLibrary))
                throw new InvalidOperationException("没有找到 EU4 的 Steam 接口文件。");
            SteamWorkshopApi.Configure(steamLibrary);

            Environment.SetEnvironmentVariable("SteamAppId", "236850");
            Environment.SetEnvironmentVariable("SteamGameId", "236850");
            if (!SteamAPI.Init())
                throw new InvalidOperationException("无法连接 Steam。请先打开 Steam 并登录拥有 EU4 的账号。");
            initialized = true;
            api = new SteamWorkshopApi(steamLibrary);
            timer.Start();
            if (dependencyId is { } id)
                FindDependencies(id);
            else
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
        if (sender is not Button { DataContext: WorkshopItem item })
            return;
        Subscribe(item);
    }

    private void Subscribe(WorkshopItem item)
    {
        if (item.Subscribed || item.Pending || subscriptions.ContainsKey(item.Id))
            return;
        item.Pending = true;
        item.Error = null;
        item.Notify();
        var call = CallResult<RemoteStorageSubscribePublishedFileResult_t>.Create((result, failure) =>
        {
            subscriptions.Remove(item.Id);
            item.Pending = false;
            if (failure || result.m_eResult != EResult.k_EResultOK)
            {
                item.Error = $"订阅失败（{result.m_eResult}）";
                StatusText.Text = $"订阅失败（{result.m_eResult}），请检查 Steam 登录状态。";
            }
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

    private void FindDependencies(ulong id)
    {
        queryHandle = api!.CreateDetails([id]);
        if (queryHandle == UGCQueryHandle_t.Invalid)
        {
            StatusText.Text = "无法查询该模组的工坊信息。";
            return;
        }
        if (!api.SetReturnChildren(queryHandle))
        {
            api.ReleaseQuery(queryHandle);
            StatusText.Text = "Steam 无法返回该模组的依赖信息。";
            return;
        }
        querying = true;
        UpdateButtons();
        StatusText.Text = downloadMod ? "正在查询缺失模组…" : "正在查询作者标注的工坊依赖…";
        queryResult = CallResult<SteamUGCQueryCompleted_t>.Create(DependencyParentCompleted);
        queryResult.Set(api.SendQuery(queryHandle));
    }

    private void DependencyParentCompleted(SteamUGCQueryCompleted_t result, bool failure)
    {
        ulong[] ids = [];
        string? error = null;
        try
        {
            if (failure || result.m_eResult != EResult.k_EResultOK || result.m_unNumResultsReturned != 1
                || !api!.GetResult(queryHandle, 0, out var item) || item.m_eResult != EResult.k_EResultOK
                || item.m_nConsumerAppID.m_AppId != 236850)
                error = "无法读取该 EU4 模组的工坊信息，请检查网络或工坊页面。";
            else if (downloadMod)
                ids = [dependencyId!.Value];
            else if (item.m_unNumChildren == 0)
                error = "作者没有在 Steam 工坊列出必需模组。描述文件中的排序依赖名称可在上方搜索。";
            else if (item.m_unNumChildren > 100)
                error = "该模组的工坊依赖数量超过 100，请在工坊页面查看。";
            else
            {
                ids = new ulong[item.m_unNumChildren];
                if (!api.GetChildren(queryHandle, 0, ids))
                    error = "无法读取工坊依赖列表，请重试。";
                else
                    ids = ids.Where(id => id != 0 && id != dependencyId).Distinct().ToArray();
            }
        }
        finally
        {
            api!.ReleaseQuery(queryHandle);
            querying = false;
        }
        if (error is not null)
        {
            StatusText.Text = error;
            StatusText.ToolTip = error;
            UpdateButtons();
            return;
        }
        if (ids.Length == 0)
        {
            StatusText.Text = "没有可下载的工坊依赖。";
            UpdateButtons();
            return;
        }
        queryHandle = api!.CreateDetails(ids);
        if (queryHandle == UGCQueryHandle_t.Invalid)
        {
            StatusText.Text = "无法查询依赖模组详情。";
            UpdateButtons();
            return;
        }
        dependencyExpected = ids.Length;
        querying = true;
        StatusText.Text = "正在检查订阅状态…";
        queryResult = CallResult<SteamUGCQueryCompleted_t>.Create(DependencyDetailsCompleted);
        queryResult.Set(api.SendQuery(queryHandle));
    }

    private void DependencyDetailsCompleted(SteamUGCQueryCompleted_t result, bool failure)
    {
        try
        {
            if (failure || result.m_eResult != EResult.k_EResultOK)
            {
                StatusText.Text = "无法读取依赖模组详情，请重试。";
                return;
            }
            items.Clear();
            var unavailable = Math.Max(0, dependencyExpected - (int)result.m_unNumResultsReturned);
            for (uint index = 0; index < result.m_unNumResultsReturned; index++)
            {
                if (!api!.GetResult(queryHandle, index, out var item) || item.m_eResult != EResult.k_EResultOK
                    || item.m_nConsumerAppID.m_AppId != 236850)
                {
                    unavailable++;
                    continue;
                }
                items.Add(new WorkshopItem(item.m_nPublishedFileId.m_PublishedFileId, item.m_rgchTitle));
            }
            Results.Items.Refresh();
            RefreshItems();
            var missing = items.Where(item => !item.Subscribed).ToList();
            var waiting = 0;
            foreach (var item in items.Where(item => item.Subscribed))
            {
                var state = api!.GetState(item.Id);
                if (state.HasFlag(EItemState.k_EItemStateInstalled))
                    continue;
                if (state.HasFlag(EItemState.k_EItemStateDownloading)
                    || state.HasFlag(EItemState.k_EItemStateDownloadPending)
                    || api.Download(item.Id))
                {
                    installing.Add(item.Id);
                    trackDownload(item.Id);
                    waiting++;
                }
                else
                    unavailable++;
            }
            total = 0;
            StatusText.Text = missing.Count == 0
                ? (unavailable > 0 ? $"有 {unavailable} 项无法读取或下载。"
                    : waiting > 0 ? $"已通知 Steam 下载 {waiting} 个模组。"
                    : downloadMod ? "Steam 显示该模组已安装。如仍缺失，请在 Steam 中检查模组文件。"
                    : "所列工坊模组均已订阅。")
                : $"正在订阅 {missing.Count} 个工坊模组{(unavailable > 0 ? $"，{unavailable} 项无法读取" : "")}。";
            foreach (var item in missing)
                Subscribe(item);
        }
        finally
        {
            api!.ReleaseQuery(queryHandle);
            querying = false;
            UpdateButtons();
        }
    }

    private void Tick(object? sender, EventArgs e)
    {
        if (processingCallbacks)
            return;
        processingCallbacks = true;
        try { SteamAPI.RunCallbacks(); }
        finally
        {
            processingCallbacks = false;
            if (closeAfterCallbacks)
            {
                closeAfterCallbacks = false;
                Dispatcher.BeginInvoke(Close, DispatcherPriority.Background);
            }
        }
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
            item.Status = item.Pending ? "正在订阅…" : item.Error is not null ? item.Error : !item.Subscribed ? ""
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
        if (processingCallbacks)
        {
            e.Cancel = true;
            closeAfterCallbacks = true;
            return;
        }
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
        public string? Error { get; set; }
        public bool CanSubscribe => !Subscribed && !Pending;
        public event PropertyChangedEventHandler? PropertyChanged;
        public void Notify() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }
}
