using System.IO;
using System.Windows.Threading;
using Steamworks;

namespace Eu4ModManager;

internal sealed class BackgroundWorkshop
{
    private readonly string gameDirectory;
    private readonly ulong[] roots;
    private readonly Action<string> progress;
    private readonly Action<IReadOnlyList<WorkshopDependency>?, string?> completed;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly HashSet<ulong> ids = [];
    private readonly HashSet<ulong> rootsSet;
    private readonly Dictionary<ulong, WorkshopDependency> details = [];
    private readonly Dictionary<ulong, ulong[]> dependenciesByItem = [];
    private readonly Dictionary<ulong, CallResult<RemoteStorageSubscribePublishedFileResult_t>> subscriptions = [];
    private readonly HashSet<ulong> waiting = [];
    private DateTime requestAt;
    private SteamWorkshopApi? api;
    private CallResult<SteamUGCQueryCompleted_t>? queryResult;
    private Callback<DownloadItemResult_t>? downloadResult;
    private UGCQueryHandle_t queryHandle;
    private bool queryActive;
    private bool initialized;
    private bool pumping;
    private bool finished;
    private string? finalError;
    private bool cancellationRequested;
    private int ticks;

    public BackgroundWorkshop(string gameDirectory, IEnumerable<ulong> roots, Action<string> progress,
        Action<IReadOnlyList<WorkshopDependency>?, string?> completed)
    {
        this.gameDirectory = gameDirectory;
        this.roots = roots.Distinct().ToArray();
        rootsSet = this.roots.ToHashSet();
        this.progress = progress;
        this.completed = completed;
        timer.Tick += Tick;
    }

    public void Start()
    {
        try
        {
            if (roots.Length > 100)
                throw new InvalidOperationException("启用的工坊模组超过 100 个，请减少后重试。");
            var dll = Path.Combine(gameDirectory, "steam_api64.dll");
            if (!File.Exists(dll))
                throw new InvalidOperationException("没有找到 EU4 的 Steam 接口文件。");
            SteamWorkshopApi.Configure(dll);
            Environment.SetEnvironmentVariable("SteamAppId", "236850");
            Environment.SetEnvironmentVariable("SteamGameId", "236850");
            if (!SteamAPI.Init())
                throw new InvalidOperationException("无法连接 Steam，请先打开并登录 Steam。");
            initialized = true;
            api = new SteamWorkshopApi(dll);
            downloadResult = Callback<DownloadItemResult_t>.Create(result =>
            {
                var id = result.m_nPublishedFileId.m_PublishedFileId;
                if (result.m_unAppID.m_AppId == 236850 && waiting.Contains(id)
                    && result.m_eResult != EResult.k_EResultOK)
                    Finish($"下载 {details[id].Title} 失败（{result.m_eResult}）。");
            });
            timer.Start();
            Query(roots);
        }
        catch (Exception error) when (error is InvalidOperationException or DllNotFoundException
            or BadImageFormatException or EntryPointNotFoundException or IOException)
        {
            Finish(error.Message);
        }
    }

    public void Cancel()
    {
        cancellationRequested = true;
        progress("正在取消检查…");
        if (!pumping)
            Finish("已取消依赖检查。");
    }

    private void Query(ulong[] requested)
    {
        queryHandle = api!.CreateDetails(requested);
        if (queryHandle == UGCQueryHandle_t.Invalid)
        {
            Finish("无法创建 Steam 工坊查询。");
            return;
        }
        if (!api.SetReturnChildren(queryHandle))
        {
            api.ReleaseQuery(queryHandle);
            Finish("Steam 无法返回工坊依赖信息。");
            return;
        }
        queryActive = true;
        requestAt = DateTime.UtcNow;
        progress($"正在检查 {requested.Length} 个模组的工坊依赖…");
        queryResult = CallResult<SteamUGCQueryCompleted_t>.Create((result, failure) =>
        {
            var next = new List<ulong>();
            string? error = null;
            try
            {
                if (failure || result.m_eResult != EResult.k_EResultOK
                    || result.m_unNumResultsReturned != requested.Length)
                    error = "Steam 工坊查询不完整，请检查网络后重试。";
                else
                {
                    for (uint index = 0; index < result.m_unNumResultsReturned; index++)
                    {
                        if (!api.GetResult(queryHandle, index, out var item) || item.m_eResult != EResult.k_EResultOK
                            || item.m_nConsumerAppID.m_AppId != 236850)
                        {
                            error = "部分工坊模组无法访问，请检查模组是否仍然存在。";
                            break;
                        }
                        var id = item.m_nPublishedFileId.m_PublishedFileId;
                        if (!requested.Contains(id))
                        {
                            error = "Steam 返回了未请求的模组，请重试。";
                            break;
                        }
                        ids.Add(id);
                        details[id] = new WorkshopDependency(id, item.m_rgchTitle);
                        if (item.m_unNumChildren == 0)
                            continue;
                        if (item.m_unNumChildren > 100)
                        {
                            error = $"模组 {item.m_rgchTitle} 的直接依赖超过 100 个。";
                            break;
                        }
                        var children = new ulong[item.m_unNumChildren];
                        if (!api.GetChildren(queryHandle, index, children))
                        {
                            error = $"无法读取 {item.m_rgchTitle} 的工坊依赖。";
                            break;
                        }
                        var validChildren = children.Where(child => child != 0).Distinct().ToArray();
                        dependenciesByItem[id] = validChildren;
                        next.AddRange(validChildren);
                    }
                }
            }
            finally
            {
                api.ReleaseQuery(queryHandle);
                queryActive = false;
            }
            if (error is not null)
            {
                Finish(error);
                return;
            }
            var childrenToCheck = next.Distinct().Where(child => !ids.Contains(child)).ToArray();
            if (ids.Count + childrenToCheck.Length > 100)
            {
                Finish("工坊依赖超过 100 个，请减少启用的模组。");
                return;
            }
            if (childrenToCheck.Length > 0)
                Query(childrenToCheck);
            else
                EnsureDownloads();
        });
        var call = api.SendQuery(queryHandle);
        if (call == SteamAPICall_t.Invalid)
        {
            api.ReleaseQuery(queryHandle);
            queryActive = false;
            Finish("无法发送 Steam 工坊查询。");
            return;
        }
        queryResult.Set(call);
    }

    private void EnsureDownloads()
    {
        foreach (var id in ids)
        {
            var state = api!.GetState(id);
            if (!state.HasFlag(EItemState.k_EItemStateSubscribed))
            {
                waiting.Add(id);
                var call = CallResult<RemoteStorageSubscribePublishedFileResult_t>.Create((result, failed) =>
                {
                    subscriptions.Remove(id);
                    if (failed || result.m_eResult != EResult.k_EResultOK)
                        Finish($"订阅 {details[id].Title} 失败（{result.m_eResult}）。");
                });
                subscriptions.Add(id, call);
                var request = api.Subscribe(id);
                if (request == SteamAPICall_t.Invalid)
                {
                    subscriptions.Remove(id);
                    Finish($"无法订阅 {details[id].Title}。");
                    return;
                }
                call.Set(request);
                continue;
            }
            if (state.HasFlag(EItemState.k_EItemStateInstalled)
                && !state.HasFlag(EItemState.k_EItemStateNeedsUpdate)
                && !state.HasFlag(EItemState.k_EItemStateDownloading)
                && !state.HasFlag(EItemState.k_EItemStateDownloadPending))
                continue;
            waiting.Add(id);
            if (!state.HasFlag(EItemState.k_EItemStateDownloading)
                && !state.HasFlag(EItemState.k_EItemStateDownloadPending) && !api.Download(id))
            {
                Finish($"无法通知 Steam 下载 {details[id].Title}。");
                return;
            }
        }
        requestAt = DateTime.UtcNow;
        UpdateProgress();
    }

    private void Tick(object? sender, EventArgs e)
    {
        if (pumping || finished)
            return;
        pumping = true;
        try { SteamAPI.RunCallbacks(); }
        finally { pumping = false; }
        if (cancellationRequested && !finished)
            Finish("已取消依赖检查。");
        if (finished)
        {
            Complete();
            return;
        }
        if ((queryActive || subscriptions.Count > 0) && DateTime.UtcNow - requestAt > TimeSpan.FromSeconds(60))
        {
            Finish("Steam 工坊请求超时，请检查网络后重试。");
            Complete();
            return;
        }
        if (queryActive || subscriptions.Count > 0 || ++ticks % 4 != 0)
            return;
        foreach (var id in waiting.ToArray())
        {
            var state = api!.GetState(id);
            if (state.HasFlag(EItemState.k_EItemStateSubscribed)
                && state.HasFlag(EItemState.k_EItemStateInstalled)
                && !state.HasFlag(EItemState.k_EItemStateNeedsUpdate)
                && !state.HasFlag(EItemState.k_EItemStateDownloading)
                && !state.HasFlag(EItemState.k_EItemStateDownloadPending))
                waiting.Remove(id);
        }
        UpdateProgress();
        if (waiting.Count == 0)
        {
            Finish(null);
            Complete();
        }
    }

    private void UpdateProgress()
    {
        if (waiting.Count == 0)
        {
            progress("工坊依赖已就绪。");
            return;
        }
        var lines = waiting.Select(id =>
        {
            var state = api!.GetState(id);
            if (state.HasFlag(EItemState.k_EItemStateDownloading)
                && api.GetDownloadInfo(id, out var done, out var total) && total > 0)
                return $"{details[id].Title} · {done * 100 / total}%";
            return $"{details[id].Title} · 等待 Steam 下载";
        });
        progress($"正在准备 {waiting.Count} 个工坊模组\n{string.Join("\n", lines)}");
    }

    private void Finish(string? error)
    {
        if (finished)
            return;
        finished = true;
        finalError = error;
        if (!pumping)
            Complete();
    }

    private void Complete()
    {
        if (!finished)
            return;
        timer.Stop();
        downloadResult?.Dispose();
        queryResult?.Cancel();
        if (queryActive)
            api!.ReleaseQuery(queryHandle);
        foreach (var result in subscriptions.Values)
            result.Cancel();
        subscriptions.Clear();
        if (initialized)
        {
            SteamAPI.Shutdown();
            initialized = false;
        }
        var error = finalError;
        var dependencies = error is null ? OrderedDependencies() : null;
        finished = false;
        completed(dependencies, error);
    }

    private List<WorkshopDependency> OrderedDependencies()
    {
        var visited = new HashSet<ulong>();
        var ordered = new List<WorkshopDependency>();
        void Visit(ulong id)
        {
            if (!visited.Add(id))
                return;
            if (dependenciesByItem.TryGetValue(id, out var children))
                foreach (var child in children)
                    Visit(child);
            if (!rootsSet.Contains(id) && details.TryGetValue(id, out var item))
                ordered.Add(item);
        }
        foreach (var root in roots)
            Visit(root);
        return ordered;
    }
}

internal sealed record WorkshopDependency(ulong Id, string Title);
