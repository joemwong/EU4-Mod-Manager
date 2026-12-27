# EU4 模组管理器

Windows x64 桌面应用，用于管理 Steam 版《欧陆风云 IV》的创意工坊和本地模组。

从 [Releases](https://github.com/joemwong/EU4-Mod-Manager/releases/latest) 下载 Windows x64 压缩包。当前为测试版，可执行文件尚未签名。

## 在本机运行

解压发布包，双击 `EU4ModManager.exe`。自包含发布包面向 Windows x64，内含 .NET 运行时。

1. 首次打开时，程序扫描 Steam 库和 EU4 的用户目录，导入当前游戏配置及 Paradox Launcher 的本地播放集备份。
2. 在左边选择、新建或复制播放集。在模组库用开关启停模组，右边可以拖拽，或点击「上移」「下移」调整加载顺序。
3. 退出 EU4 和 Paradox Launcher 后，点击「应用配置」或「应用并启动 EU4」。管理器在后台检查已启用工坊模组及其工坊依赖，订阅缺失项并等待下载或更新。依赖就绪后会自动加入播放集，再应用配置或启动游戏。下载期间可点击「下载状态」查看进度或取消检查。
4. 点击「浏览创意工坊」，搜索并订阅模组。Steam 会负责下载，下载完成后模组库会刷新。
   选中模组后点击「下载缺失依赖」，可在后台订阅作者在 Steam 工坊明确列出的依赖。
   未安装的工坊模组可通过「下载缺失模组」订阅。
5. 「恢复最近的游戏配置备份」可回到上次应用前的配置。「导入」和「导出」支持播放集 JSON，可用于本机备份或分享列表。

作者标注的版本和依赖出现在「需检查」里。应用配置时会保留现有 DLC 设置和 JSON 中的其他字段。播放集数据保存在 `%LOCALAPPDATA%/EU4 Mod Manager/profiles.json`，游戏配置备份在 EU4 用户目录的 `.eu4-mod-manager/backups`。

模组描述文件中的排序依赖名称可能包含多个版本或兼容选项。自动检查和下载依赖按钮使用 Steam 工坊标注的依赖关系，这些排序名称可以在创意工坊中手动搜索。

## 从源码构建

```powershell
dotnet publish .\EU4ModManager.csproj -c Release -o .\release
```

使用 .NET 10 SDK 和 WPF，构建时通过 NuGet 还原 Steamworks.NET。

制作包含运行时的单文件发布包：

```powershell
dotnet publish .\EU4ModManager.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o .\dist\win-x64
Copy-Item .\README.md .\dist\win-x64\README.md
Copy-Item .\THIRD-PARTY-NOTICES.txt .\dist\win-x64\THIRD-PARTY-NOTICES.txt
Compress-Archive -Path .\dist\win-x64\EU4ModManager.exe, .\dist\win-x64\README.md, .\dist\win-x64\THIRD-PARTY-NOTICES.txt -DestinationPath .\dist\EU4-Mod-Manager-0.2.2-win-x64.zip
Get-FileHash .\dist\EU4-Mod-Manager-0.2.2-win-x64.zip -Algorithm SHA256
```

首次从 Steam 启动一次 EU4 以生成配置目录。当前版本从 Steam 库自动检测游戏路径，适用于 Steam 版 EU4。启动游戏前请退出 Paradox Launcher。应用配置会更新 `dlc_load.json`，并将之前的文件备份到 EU4 用户目录。加载顺序按界面顺序写入游戏配置，游戏实际处理顺序尚未验证。某些插件需要作者另行提供的安装步骤。

创意工坊功能使用 [Steamworks.NET](https://github.com/rlabrecque/Steamworks.NET)（MIT 许可），通过本机 Steam 客户端连接。
