# Air Hot Reload

Play 模式下改 C# 代码，保存后直接替换正在运行的方法，不触发域重载。

## 安装

1. 安装 .NET 8 SDK（`dotnet` 在 PATH 里）。服务端第一次进 Play 时自动编译到 `Library/AirHotReload/Server`。
2. `Packages/manifest.json` 加一行：`"com.air.unity-hotreload": "file:<本目录绝对路径>"`。
3. Preferences › General › Script Changes While Playing 设为 **Recompile After Finished Playing**。
4. Code Optimization 保持 **Debug**。

## 使用

进 Play 后改代码保存即可，Console 会打印 `[AirHotReload] #n 程序集：x 个方法生效`。未生效的改动以 Warning 列出原因。
菜单 `Tools/Air Hot Reload/`：启用开关、详细日志、打开补丁目录、打开设置文件、重新编译服务端。

支持：改方法 / 属性访问器的方法体（含 private 访问、partial、lambda、协程、async、base 调用、扩展方法），新增方法，新增实例和静态字段（带初始值）、const。
不支持的改动和原理见 [Documentation~/design.md](Documentation~/design.md)。

## 设置

`UserSettings/AirHotReload.json`（本机、不进版本库，菜单「打开设置文件」生成默认文件）：

```json
{
  "enabled": true,
  "verbose": false,
  "exclude": ["Assets/Game/CodeEx/Protobuf/**"],
  "excludeAssemblies": [],
  "rewriterPlugins": [],
  "unityMessages": []
}
```

- `exclude`：不参与热更的源文件（相对工程根目录的 glob）。生成的大文件（协议代码等）排除后编成元数据程序集缓存，服务内存与预热时间都会降；改到它们需要全量编译。
- `excludeAssemblies`：不参与热更的程序集名。`unityMessages`：项目里按名字反射调用的方法名，新增时提示不会被调用。

## 扩展

- `IHotReloadListener`（编辑器程序集里实现即可被发现）：补丁生效后回调，`AirHRPatchInfo` 带替换 / 恢复的方法、新增类型、改到的类型名与未生效原因。
- `HotReloadSettings.AssemblyFilter`：代码里替换参与热更的程序集筛选规则。
- 服务端 `IPatchRewriter`：自定义源码改写，dll 路径写进设置文件 `rewriterPlugins` 或加到 `HotReloadSettings.RewriterPlugins`。

## 自测

`TestTarget/Sample.cs` 是自测目标：进 Play，改其中方法，执行 `Air.HotReload.TestTarget.SampleProbe.Run()` 查看结果。
服务端回归与常驻协议测试见 [Tests~/README.md](Tests~/README.md)。
