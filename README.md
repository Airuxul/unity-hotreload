# Air Hot Reload

Play 模式下改 C# 代码，保存后直接替换正在运行的方法，不触发域重载。

## 安装

1. 安装 .NET 8 SDK（`dotnet` 在 PATH 里）。服务端第一次进 Play 时自动编译到 `Library/AirHotReload/Server`。
2. `Packages/manifest.json` 加一行：`"com.air.hotreload": "file:<本目录绝对路径>"`。
3. Preferences › General › Script Changes While Playing 设为 **Recompile After Finished Playing**。
4. Code Optimization 保持 **Debug**。

## 使用

进 Play 后改代码保存即可，Console 会打印 `[AirHotReload] #n 程序集：x 个方法生效`。未生效的改动以 Warning 列出原因。
菜单 `Tools/Air Hot Reload/`：启用开关、详细日志、打开补丁目录、重新编译服务端。

支持：改方法 / 属性访问器的方法体（含 private 访问、partial、lambda、协程、async、base 调用、扩展方法），新增方法，新增实例和静态字段（带初始值）、const。
不支持的改动和原理见 [Documentation~/design.md](Documentation~/design.md)。

## 扩展

- `IHotReloadListener`（编辑器程序集里实现即可被发现）或 `HotReloadService.PatchApplied` 事件：补丁生效后回调。
- `HotReloadSettings.AssemblyFilter`：替换参与热更的程序集筛选规则。
- 服务端 `IPatchRewriter`：自定义源码改写，dll 路径加到 `HotReloadService.RewriterPlugins`。

## 自测

`TestTarget/Sample.cs` 是自测目标：进 Play，改其中方法，执行 `Air.HotReload.TestTarget.SampleProbe.Run()` 查看结果。
