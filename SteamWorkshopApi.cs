using System.Runtime.InteropServices;
using System.IO;
using Steamworks;

namespace Eu4ModManager;

internal sealed class SteamWorkshopApi
{
    private const string Dll = "steam_api64.dll";
    private static bool resolverInstalled;
    private static string? libraryPath;
    private static bool steamResolverInstalled;
    private readonly IntPtr ugc;

    public static void Configure(string dll)
    {
        libraryPath = dll;
        if (!steamResolverInstalled)
        {
            NativeLibrary.SetDllImportResolver(typeof(SteamAPI).Assembly, (name, _, _) =>
                name == "steam_api64" || name == Dll ? NativeLibrary.Load(libraryPath!) : IntPtr.Zero);
            steamResolverInstalled = true;
        }
    }

    public SteamWorkshopApi(string dll)
    {
        libraryPath = dll;
        if (!resolverInstalled)
        {
            NativeLibrary.SetDllImportResolver(typeof(SteamWorkshopApi).Assembly, (name, _, _) =>
                name == Dll ? NativeLibrary.Load(libraryPath!) : IntPtr.Zero);
            resolverInstalled = true;
        }
        ugc = SteamAPI_SteamUGC_v016();
        if (ugc == IntPtr.Zero)
            throw new InvalidOperationException("无法连接 Steam 创意工坊接口。");
    }

    public UGCQueryHandle_t CreateQuery(EUGCQuery type, uint page) =>
        new(CreateQueryAllUGCRequestPage(ugc, type, EUGCMatchingUGCType.k_EUGCMatchingUGCType_Items,
            new AppId_t(236850), new AppId_t(236850), page));

    public UGCQueryHandle_t CreateDetails(ulong[] ids) =>
        new(CreateQueryUGCDetailsRequest(ugc, ids, (uint)ids.Length));

    public bool SetReturnChildren(UGCQueryHandle_t query) =>
        SetReturnChildrenNative(ugc, query.m_UGCQueryHandle, true);

    public bool GetChildren(UGCQueryHandle_t query, uint index, ulong[] children) =>
        GetQueryUGCChildren(ugc, query.m_UGCQueryHandle, index, children, (uint)children.Length);

    public bool SetSearchText(UGCQueryHandle_t query, string text) =>
        SetSearchTextNative(ugc, query.m_UGCQueryHandle, text);

    public bool SetLanguage(UGCQueryHandle_t query, string language) =>
        SetLanguageNative(ugc, query.m_UGCQueryHandle, language);

    public SteamAPICall_t SendQuery(UGCQueryHandle_t query) =>
        new(SendQueryUGCRequest(ugc, query.m_UGCQueryHandle));

    public bool GetResult(UGCQueryHandle_t query, uint index, out SteamUGCDetails_t details) =>
        GetQueryUGCResult(ugc, query.m_UGCQueryHandle, index, out details);

    public bool ReleaseQuery(UGCQueryHandle_t query) => ReleaseQueryUGCRequest(ugc, query.m_UGCQueryHandle);
    public EItemState GetState(ulong id) => (EItemState)GetItemState(ugc, id);
    public bool GetDownloadInfo(ulong id, out ulong downloaded, out ulong total) =>
        GetItemDownloadInfo(ugc, id, out downloaded, out total);
    public SteamAPICall_t Subscribe(ulong id) => new(SubscribeItem(ugc, id));
    public bool Download(ulong id) => DownloadItem(ugc, id, false);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SteamAPI_SteamUGC_v016();

    [DllImport(Dll, EntryPoint = "SteamAPI_ISteamUGC_CreateQueryAllUGCRequestPage", CallingConvention = CallingConvention.Cdecl)]
    private static extern ulong CreateQueryAllUGCRequestPage(IntPtr self, EUGCQuery type, EUGCMatchingUGCType matching,
        AppId_t creator, AppId_t consumer, uint page);

    [DllImport(Dll, EntryPoint = "SteamAPI_ISteamUGC_CreateQueryUGCDetailsRequest", CallingConvention = CallingConvention.Cdecl)]
    private static extern ulong CreateQueryUGCDetailsRequest(IntPtr self, [In] ulong[] ids, uint count);

    [DllImport(Dll, EntryPoint = "SteamAPI_ISteamUGC_SetReturnChildren", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool SetReturnChildrenNative(IntPtr self, ulong query, [MarshalAs(UnmanagedType.I1)] bool value);

    [DllImport(Dll, EntryPoint = "SteamAPI_ISteamUGC_GetQueryUGCChildren", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool GetQueryUGCChildren(IntPtr self, ulong query, uint index, [Out] ulong[] children, uint count);

    [DllImport(Dll, EntryPoint = "SteamAPI_ISteamUGC_SetSearchText", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool SetSearchTextNative(IntPtr self, ulong query, [MarshalAs(UnmanagedType.LPUTF8Str)] string text);

    [DllImport(Dll, EntryPoint = "SteamAPI_ISteamUGC_SetLanguage", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool SetLanguageNative(IntPtr self, ulong query, [MarshalAs(UnmanagedType.LPUTF8Str)] string language);

    [DllImport(Dll, EntryPoint = "SteamAPI_ISteamUGC_SendQueryUGCRequest", CallingConvention = CallingConvention.Cdecl)]
    private static extern ulong SendQueryUGCRequest(IntPtr self, ulong query);

    [DllImport(Dll, EntryPoint = "SteamAPI_ISteamUGC_GetQueryUGCResult", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool GetQueryUGCResult(IntPtr self, ulong query, uint index, out SteamUGCDetails_t details);

    [DllImport(Dll, EntryPoint = "SteamAPI_ISteamUGC_ReleaseQueryUGCRequest", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool ReleaseQueryUGCRequest(IntPtr self, ulong query);

    [DllImport(Dll, EntryPoint = "SteamAPI_ISteamUGC_GetItemState", CallingConvention = CallingConvention.Cdecl)]
    private static extern uint GetItemState(IntPtr self, ulong id);

    [DllImport(Dll, EntryPoint = "SteamAPI_ISteamUGC_GetItemDownloadInfo", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool GetItemDownloadInfo(IntPtr self, ulong id, out ulong downloaded, out ulong total);

    [DllImport(Dll, EntryPoint = "SteamAPI_ISteamUGC_SubscribeItem", CallingConvention = CallingConvention.Cdecl)]
    private static extern ulong SubscribeItem(IntPtr self, ulong id);

    [DllImport(Dll, EntryPoint = "SteamAPI_ISteamUGC_DownloadItem", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool DownloadItem(IntPtr self, ulong id, [MarshalAs(UnmanagedType.I1)] bool highPriority);
}
